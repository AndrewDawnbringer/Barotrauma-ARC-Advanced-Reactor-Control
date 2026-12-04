using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Reflection;
using System.Text;
using Barotrauma;
using Barotrauma.Items.Components;

namespace ARC;

public partial class ArcTerminal
{
    internal const float TargetTemperature = 50f;
    private const float HeatProtectReduceCelsius = 55f;
    private const float HeatProtectTripCelsius = 59f;
    private const float MeltdownProtectCelsius = 69f;
    private const float RestartMaxCelsius = 45f;
    // Grid-sense outage: warn immediately, cold-shutdown only after this delay.
    private const float OutageShutdownSeconds = 10f;
    private const float CommandsPerSecond = 5f;
    private const float DegradedFollowRate = 0.5f;
    private const float LimitedTurbinePercent = 25f;

    // Below this temperature error the proportional term is off (SPEC 7.3.1).
    // With the term on, vanilla's temperature step (up to |diff| per frame)
    // overshoots by half the error every frame, so the reactor settles into a
    // float rounding limit cycle around 50 C and the max output display flips
    // 4999 / 5000 every frame at full turbine. Inside the band the feed-forward
    // alone is exact and vanilla lands on 50 C in one step.
    private const float TemperatureDeadband = 0.5f;

    // First terminal to obtain valid wiring keeps the reactor (SPEC 7.1).
    private static readonly Dictionary<ushort, ArcTerminal> ReactorOwners = new();

    private static readonly FieldInfo? UnsentChangesField =
        typeof(ReactorBase).GetField("unsentChanges", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    // SPEC 6.2 defaults: master off, mode auto, heat protection on, autorestart on, limit off.
    internal static float GetReactorMaxOutput(Reactor reactor)
    {
        MethodInfo? method = typeof(ReactorBase).GetMethod(
            "GetMaxOutput",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (method?.Invoke(reactor, null) is float value)
        {
            return value;
        }
        return reactor.MaxPowerOutput;
    }
    private bool _masterOn;
    private bool _autoMode = true;
    private bool _heatProtectionOn = true;
    private bool _autoRestart = true;
    // True only after ARC has actually controlled a reactor in auto with power.
    // Starts false so a fresh `on` with the reactor already off is not a "power loss".
    private bool _wasPoweredWhileControlling;
    // SPEC 4.3: real power loss vs overload, with hysteresis and minimum times.
    private readonly ArcPowerMonitor _power = new();
    private readonly List<ArcPowerMonitor.PowerEvent> _powerEvents = new();
    // SPEC 7.4.4: reactors held off because they have no usable fuel rod.
    private readonly HashSet<ushort> _noFuelHeld = new();
    private float? _outputLimitKw;
    private float _manualFission;
    private float _manualTurbine;
    private bool _protectionLock;
    private bool _warnedBroken;
    private bool _warnedLimited;
    private bool _warnedDegraded;
    private readonly Dictionary<ushort, bool> _warnedTwoTerminals = new();
    private readonly Queue<double> _commandTimes = new();
    private readonly HashSet<ushort> _reduceWarnShown = new();

    private void UpdateControl(float deltaTime)
    {
        List<Reactor> wired = GetWiredReactors();
        ReleaseLostOwnership(wired);

        if (!_masterOn)
        {
            ClearControlPowerState();
            return;
        }

        if (Item.ConditionPercentage <= 0f)
        {
            ColdShutdown(wired, announceBroken: true);
            return;
        }

        // HasPower is grid sense only: it never gates control or commands.
        UpdateOutage(wired, deltaTime);

        if (_protectionLock)
        {
            HoldShutdown(wired);
            if (_autoRestart && Hottest(wired) < RestartMaxCelsius)
            {
                _protectionLock = false;
            }
            else
            {
                return;
            }
        }

        float condition = Item.ConditionPercentage;
        if (condition < 20f)
        {
            if (!_warnedLimited)
            {
                WriteLine(T("arc.cond.reduced", ("x", condition.ToString("0", CultureInfo.InvariantCulture))));
                _warnedLimited = true;
            }
            ApplyLimitedOperation(wired, deltaTime);
            return;
        }
        _warnedLimited = false;

        if (condition < 50f && !_warnedDegraded)
        {
            WriteLine(T("arc.cond.degraded", ("x", condition.ToString("0", CultureInfo.InvariantCulture))));
            _warnedDegraded = true;
        }
        if (condition >= 50f)
        {
            _warnedDegraded = false;
        }

        // Protections first (SPEC 7.2), even in manual mode (7.5).
        if (ApplyProtections(wired))
        {
            return;
        }

        var owned = new List<Reactor>();
        foreach (Reactor reactor in wired)
        {
            if (TryOwn(reactor))
            {
                owned.Add(reactor);
            }
        }

        if (owned.Count == 0)
        {
            return;
        }

        if (_autoMode)
        {
            ApplyAutomatic(owned, deltaTime, degraded: condition < 50f);
            if (SupplyPresent)
            {
                _wasPoweredWhileControlling = true;
            }
        }
        else
        {
            ApplyManual(owned, deltaTime, degraded: condition < 50f);
            _wasPoweredWhileControlling = false;
            ResetOutageTracking();
        }
    }

    private static string OutageSecondsText()
    {
        return OutageShutdownSeconds.ToString("0", CultureInfo.InvariantCulture);
    }

    private bool OwnsAny(List<Reactor> wired)
    {
        foreach (Reactor reactor in wired)
        {
            if (IsOwnedByThis(reactor))
            {
                return true;
            }
        }

        return false;
    }

    private void ResetOutageTracking()
    {
        _power.ResetLoss();
    }

    private void ClearControlPowerState()
    {
        _wasPoweredWhileControlling = false;
        ResetOutageTracking();
        _power.ResetOverload();
        _noFuelHeld.Clear();
    }

    /// <summary>
    /// SPEC 4.3: the terminal's grid has a source that delivers power. Unlike
    /// the vanilla HasPower (voltage at least 0.5) this stays true while an
    /// overload pulls the voltage down.
    /// </summary>
    internal bool SupplyPresent => powerIn?.Grid is GridInfo grid && grid.Power >= ArcPowerMonitor.NoSupplyKw;

    private void UpdateOutage(List<Reactor> wired, float deltaTime)
    {
        // Real outage only: ARC was actually controlling in auto with supply,
        // and still owns a wired reactor. A fresh cold start must not warn
        // or shut down. An overload (supply present, voltage sagging) is
        // never an outage (SPEC 4.3).
        GridInfo? grid = powerIn?.Grid;
        bool armed = _wasPoweredWhileControlling && _autoMode && OwnsAny(wired);
        _powerEvents.Clear();
        _power.UpdateLoss(deltaTime, armed, grid != null, grid?.Power ?? 0f, grid?.Voltage ?? 0f, _powerEvents);
        foreach (ArcPowerMonitor.PowerEvent ev in _powerEvents)
        {
            string seconds = OutageSecondsText();
            switch (ev)
            {
                case ArcPowerMonitor.PowerEvent.LossStarted:
                {
                    string msg = T("arc.warn.powerloss", ("s", seconds));
                    LogEvent(T("arc.log.powerloss", ("s", seconds)), "power.loss");
                    Alert(msg, "power.loss");
                    DebugLog(msg);
                    break;
                }
                case ArcPowerMonitor.PowerEvent.LossShutdown:
                {
                    float t = Hottest(wired);
                    string temp = t.ToString("0", CultureInfo.InvariantCulture);
                    string msg = T("arc.warn.powerloss.shutdown", ("s", seconds), ("t", temp));
                    LogEvent(T("arc.log.powerloss.shutdown", ("s", seconds), ("t", temp)), "power.shutdown");
                    Alert(msg, "power.shutdown");
                    DebugLog(msg);
                    ColdShutdown(wired, announceBroken: false);
                    break;
                }
                case ArcPowerMonitor.PowerEvent.LossCleared:
                {
                    string msg = T("arc.power.restored");
                    LogEvent(msg, "power.restored");
                    Alert(msg, "power.restored");
                    DebugLog(msg);
                    break;
                }
            }
        }
    }

    /// <summary>SPEC 7.4.4: at least one rod in the reactor that is not depleted.</summary>
    internal static bool HasUsableFuel(Reactor reactor)
    {
        Inventory? inventory = reactor.Item.OwnInventory;
        if (inventory == null)
        {
            return reactor.AvailableFuel > 0f;
        }

        for (int slot = 0; slot < inventory.Capacity; slot++)
        {
            Item? rod = inventory.GetItemAt(slot);
            if (rod != null && rod.Condition > 0f)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// SPEC 7.4.4: a reactor without usable fuel is shut down and kept off,
    /// whatever autorestart says, until a rod is inserted. One message when
    /// it is taken off and one when fuel is back.
    /// </summary>
    private bool HoldIfNoFuel(Reactor reactor)
    {
        ushort id = reactor.Item.ID;
        string n = DisplayIndex(reactor).ToString(CultureInfo.InvariantCulture);
        if (!HasUsableFuel(reactor))
        {
            ShutdownReactor(reactor);
            if (_noFuelHeld.Add(id))
            {
                string msg = T("arc.fuel.empty.off", ("n", n));
                LogEvent(msg, "fuel.empty." + id);
                Alert(msg, "fuel.empty." + id);
                DebugLog(msg);
            }

            return true;
        }

        if (_noFuelHeld.Remove(id))
        {
            string msg = T("arc.fuel.empty.back", ("n", n));
            LogEvent(msg, "fuel.back." + id);
            WriteLine(msg, ArcStatusFormat.Tone.Ok);
            DebugLog(msg);
        }

        return false;
    }

    /// <summary>
    /// The highest turbine setpoint automatic mode uses for a fuel amount
    /// (above it 50 C cannot be held), SPEC 7.3.1.
    /// </summary>
    internal static float TurbineCeiling(float fuel)
    {
        fuel = Math.Max(0.0001f, fuel);
        float capFission = Math.Min(100f, fuel);
        return Math.Min(100f, Math.Max(0f, capFission * fuel / TargetTemperature - TargetTemperature));
    }

    private void ReleaseLostOwnership(List<Reactor> stillWired)
    {
        var wiredItems = new HashSet<ushort>();
        foreach (Reactor reactor in stillWired)
        {
            wiredItems.Add(reactor.Item.ID);
        }

        List<ushort> drop = new();
        foreach (var pair in ReactorOwners)
        {
            if (pair.Value == this && !wiredItems.Contains(pair.Key))
            {
                drop.Add(pair.Key);
            }
        }
        foreach (ushort id in drop)
        {
            ReactorOwners.Remove(id);
            _warnedTwoTerminals.Remove(id);
        }

        // Drop stale entries left over from a previous Test Mode run or a
        // replaced component instance of the same terminal item.
        List<ushort> stale = new();
        foreach (var pair in ReactorOwners)
        {
            if (!IsLiveTerminal(pair.Value))
            {
                stale.Add(pair.Key);
            }
        }
        foreach (ushort id in stale)
        {
            ReactorOwners.Remove(id);
            _warnedTwoTerminals.Remove(id);
        }
    }

    private static bool IsLiveTerminal(ArcTerminal? terminal)
    {
        return terminal?.Item != null && !terminal.Item.Removed && Item.ItemList.Contains(terminal.Item);
    }

    /// <summary>Drops this terminal's reactor entries and every dead owner (7.1).</summary>
    private void ForgetOwnership()
    {
        var drop = new List<ushort>();
        foreach (var pair in ReactorOwners)
        {
            if (ReferenceEquals(pair.Value, this) || !IsLiveTerminal(pair.Value))
            {
                drop.Add(pair.Key);
            }
        }

        foreach (ushort id in drop)
        {
            ReactorOwners.Remove(id);
            _warnedTwoTerminals.Remove(id);
        }
    }

    private static bool IsSameTerminal(ArcTerminal? a, ArcTerminal? b)
    {
        if (a == null || b == null)
        {
            return false;
        }

        if (ReferenceEquals(a, b))
        {
            return true;
        }

        return a.Item != null && b.Item != null && a.Item.ID == b.Item.ID;
    }

    private bool TryOwn(Reactor reactor)
    {
        ushort id = reactor.Item.ID;
        if (ReactorOwners.TryGetValue(id, out ArcTerminal? owner)
            && !IsSameTerminal(owner, this)
            && IsLiveTerminal(owner)
            && owner._masterOn)
        {
            if (!_warnedTwoTerminals.ContainsKey(id))
            {
                _warnedTwoTerminals[id] = true;
                WriteLine(T("arc.warn.twoterminals", ("n", DisplayIndex(reactor).ToString(CultureInfo.InvariantCulture))));
            }
            return false;
        }
        ReactorOwners[id] = this;
        return true;
    }

    private bool ApplyProtections(List<Reactor> wired)
    {
        bool tripped = false;
        foreach (Reactor reactor in wired)
        {
            if (!TryOwn(reactor) && !IsOwnedByThis(reactor))
            {
                continue;
            }

            float t = reactor.Temperature;
            bool meltdown = t >= MeltdownProtectCelsius || reactor.TemperatureCritical;
            if (meltdown)
            {
                ShutdownReactor(reactor);
                tripped = true;
                string temp = t.ToString("0", CultureInfo.InvariantCulture);
                Alert(T("arc.mp.trip",
                    ("n", DisplayIndex(reactor).ToString(CultureInfo.InvariantCulture)),
                    ("t", temp)));
                LogEvent(T("arc.log.scram", ("t", temp)));
                continue;
            }

            bool hpForced = Item.ConditionPercentage <= 0f;
            if ((_heatProtectionOn || hpForced) && t >= HeatProtectTripCelsius)
            {
                ShutdownReactor(reactor);
                tripped = true;
                string temp = t.ToString("0", CultureInfo.InvariantCulture);
                Alert(T("arc.hp.trip",
                    ("n", DisplayIndex(reactor).ToString(CultureInfo.InvariantCulture)),
                    ("t", temp)));
                LogEvent(T("arc.log.scram", ("t", temp)));
            }
        }

        if (tripped)
        {
            _protectionLock = true;
        }
        return tripped;
    }

    private bool IsOwnedByThis(Reactor reactor)
    {
        return ReactorOwners.TryGetValue(reactor.Item.ID, out ArcTerminal? owner) && owner == this;
    }

    private void ApplyAutomatic(List<Reactor> owned, float deltaTime, bool degraded)
    {
        // Group by grid (SPEC 4.5 / 7.4).
        var groups = new List<List<Reactor>>();
        foreach (Reactor reactor in owned)
        {
            GridInfo? grid = FindConnection(reactor.Item, "power_out")?.Grid;
            List<Reactor>? list = null;
            foreach (List<Reactor> existing in groups)
            {
                GridInfo? existingGrid = FindConnection(existing[0].Item, "power_out")?.Grid;
                if (ReferenceEquals(existingGrid, grid))
                {
                    list = existing;
                    break;
                }
            }
            if (list == null)
            {
                list = new List<Reactor>();
                groups.Add(list);
            }
            list.Add(reactor);
        }

        foreach (List<Reactor> group in groups)
        {
            ApplyAutomaticGroup(group, deltaTime, degraded);
        }
    }

    private void ApplyAutomaticGroup(List<Reactor> group, float deltaTime, bool degraded)
    {
        var participants = new List<Reactor>();
        foreach (Reactor reactor in group)
        {
            if (reactor.Item.ConditionPercentage <= 0f)
            {
                ShutdownReactor(reactor);
                continue;
            }
            if (HoldIfNoFuel(reactor))
            {
                // No rod left: off until fuel is inserted; the others take the load.
                continue;
            }
            float fuel = Math.Max(0f, reactor.AvailableFuel);
            if (fuel <= 0f)
            {
                // Fuel-limited: drop out of the shared load (SPEC 7.4.4).
                SetReactor(reactor, fission: 0f, turbine: 0f, powerOn: true, deltaTime, degraded);
                continue;
            }
            participants.Add(reactor);
        }

        if (participants.Count == 0)
        {
            return;
        }

        float sumMax = 0f;
        foreach (Reactor reactor in participants)
        {
            sumMax += Math.Max(0f, GetReactorMaxOutput(reactor));
        }

        float load = GetGridLoad(participants[0]) ?? 0f;
        if (_outputLimitKw is float cap && cap >= 0f)
        {
            load = Math.Min(load, cap);
        }

        // SPEC 11.3: with battery priority, the reactors only supply the remainder
        // (or go to warm idle if the batteries can cover the whole load).
        load = EffectiveLoad(participants, load);
        bool warmIdle = load <= 0.01f && _batteryOn && _batteryPrio;

        float u = sumMax > 0f ? Math.Clamp(load / sumMax, 0f, 1f) : 0f;

        foreach (Reactor reactor in participants)
        {
            float fuel = Math.Max(0.0001f, reactor.AvailableFuel);
            float capFission = Math.Min(100f, fuel);
            float tMax = TurbineCeiling(fuel);
            float turbineSet = warmIdle ? 0f : Math.Min(100f * u, tMax);

            // Heat protection starts reducing fission at 55 C (SPEC 9.2), before the 59 C trip.
            float fission = FissionFor(reactor, fuel, capFission);
            if ((_heatProtectionOn || Item.ConditionPercentage <= 0f) && reactor.Temperature >= HeatProtectReduceCelsius)
            {
                float span = HeatProtectTripCelsius - HeatProtectReduceCelsius;
                float scale = span > 0f ? Math.Clamp((HeatProtectTripCelsius - reactor.Temperature) / span, 0f, 1f) : 0f;
                fission *= scale;
                if (_reduceWarnShown.Add(reactor.Item.ID))
                {
                    Alert(T("arc.hp.warn",
                        ("n", DisplayIndex(reactor).ToString(CultureInfo.InvariantCulture)),
                        ("t", reactor.Temperature.ToString("0", CultureInfo.InvariantCulture))));
                }
            }
            else if (reactor.Temperature < HeatProtectReduceCelsius - 2f)
            {
                // Re-arm 2 C below the warning, so a reactor at 55 C does not repeat it.
                _reduceWarnShown.Remove(reactor.Item.ID);
            }

            SetReactor(reactor, fission, turbineSet, powerOn: true, deltaTime, degraded);
        }
    }

    private static float FissionFor(Reactor reactor, float fuel, float capFission)
    {
        // From the actual turbine output, not the setpoint (SPEC 7.3.1).
        float fission = TargetTemperature * (reactor.TurbineOutput + TargetTemperature) / fuel
            + TemperatureCorrection(reactor.Temperature) / fuel;
        return Math.Clamp(fission, 0f, capFission);
    }

    /// <summary>
    /// The proportional temperature term (0.5 * 50 * error), zero inside the
    /// deadband so the temperature does not alternate around 50 C every frame.
    /// </summary>
    internal static float TemperatureCorrection(float temperature)
    {
        float error = TargetTemperature - temperature;
        return Math.Abs(error) < TemperatureDeadband ? 0f : 0.5f * TargetTemperature * error;
    }

    private void ApplyLimitedOperation(List<Reactor> wired, float deltaTime)
    {
        foreach (Reactor reactor in wired)
        {
            if (!TryOwn(reactor))
            {
                continue;
            }
            if (reactor.Item.ConditionPercentage <= 0f)
            {
                ShutdownReactor(reactor);
                continue;
            }
            if (HoldIfNoFuel(reactor))
            {
                continue;
            }
            float fuel = Math.Max(0.0001f, reactor.AvailableFuel);
            float capFission = Math.Min(100f, fuel);
            // Temporary actual turbine around the limited setpoint so fission holds ~50 C.
            float fission = TargetTemperature * (LimitedTurbinePercent + TargetTemperature) / fuel
                + TemperatureCorrection(reactor.Temperature) / fuel;
            fission = Math.Clamp(fission, 0f, capFission);
            SetReactor(reactor, fission, LimitedTurbinePercent, powerOn: true, deltaTime, degraded: false);
        }
    }

    private void ApplyManual(List<Reactor> owned, float deltaTime, bool degraded)
    {
        // SPEC 11.3.6: in manual mode ARC only holds the batteries back to the reserve.
        if (_batteryOn)
        {
            UpdateBatteryHoldback(owned);
        }
        foreach (Reactor reactor in owned)
        {
            SetReactor(reactor, _manualFission, _manualTurbine, powerOn: reactor.PowerOn, deltaTime, degraded);
        }
    }

    private void ColdShutdown(List<Reactor> wired, bool announceBroken)
    {
        _protectionLock = true;
        foreach (Reactor reactor in wired)
        {
            if (TryOwn(reactor) || IsOwnedByThis(reactor))
            {
                ShutdownReactor(reactor);
            }
        }
        if (announceBroken && SupplyPresent && !_warnedBroken)
        {
            _warnedBroken = true;
            WriteLine(T("arc.cond.broken"));
        }
    }

    private void HoldShutdown(List<Reactor> wired)
    {
        foreach (Reactor reactor in wired)
        {
            if (TryOwn(reactor) || IsOwnedByThis(reactor))
            {
                ShutdownReactor(reactor);
            }
        }
    }

    private static void ShutdownReactor(Reactor reactor)
    {
        SetReactorImmediate(reactor, 0f, 0f, powerOn: false);
    }

    private void SetReactor(Reactor reactor, float fission, float turbine, bool powerOn, float deltaTime, bool degraded)
    {
        if (degraded)
        {
            // SPEC 4.8.1 [proposal] ±5 pp tracking error is not applied; follow speed is half.
            float rate = DegradedFollowRate * 100f * Math.Max(deltaTime, 0f);
            fission = Approach(reactor.FissionRate, fission, rate);
            turbine = Approach(reactor.TurbineOutput, turbine, rate);
        }
        SetReactorImmediate(reactor, fission, turbine, powerOn);
    }

    private static float Approach(float current, float target, float maxDelta)
    {
        if (maxDelta <= 0f)
        {
            return current;
        }
        float d = target - current;
        if (Math.Abs(d) <= maxDelta)
        {
            return target;
        }
        return current + Math.Sign(d) * maxDelta;
    }

    private static void SetReactorImmediate(Reactor reactor, float fission, float turbine, bool powerOn)
    {
        fission = Math.Clamp(fission, 0f, 100f);
        turbine = Math.Clamp(turbine, 0f, 100f);
        // Direct write (SPEC 7.3.6, 4.4.5): do not send on the control pins.
        reactor.FissionRate = fission;
        reactor.TurbineOutput = turbine;
        reactor.TargetFissionRate = fission;
        reactor.TargetTurbineOutput = turbine;
        reactor.PowerOn = powerOn;
        // Only assign when needed: the AutoTemp setter always calls
        // UpdateUIElementStates, which would re-enable the sliders.
        if (reactor.AutoTemp)
        {
            reactor.AutoTemp = false;
        }
        UnsentChangesField?.SetValue(reactor, true);
    }

    private int DisplayIndex(Reactor reactor)
    {
        List<Reactor> wired = GetWiredReactors();
        int i = wired.IndexOf(reactor);
        return i >= 0 ? i + 1 : 1;
    }

    private static float Hottest(List<Reactor> wired)
    {
        float t = 0f;
        foreach (Reactor reactor in wired)
        {
            t = Math.Max(t, reactor.Temperature);
        }
        return t;
    }

    internal void HandleCommandLine(string raw, bool fromRadio, Character? user = null)
    {
        if (raw.Length > 200)
        {
            raw = raw[..200];
        }

        user ??= FindSelectedUser();
        if (IsPinPending(user))
        {
            // SPEC 5.3 / 6.3.7: the digits alone, or "pin <digits>" (radio:
            // "arc pin <digits>"), go to the same check, counter and lockout.
            string trimmed = raw.Trim();
            string? digits = trimmed.Length <= 4 && trimmed.All(char.IsDigit)
                ? trimmed
                : PinEntryDigits(raw, fromRadio, user);
            if (digits != null)
            {
                HandlePinEntry(user, digits);
            }
            else if (fromRadio)
            {
                WriteLine(T("arc.pin.prompt.radio"));
            }
            else
            {
                PromptPin();
            }

            return;
        }

        string[] parts = SplitCommand(raw);
        if (parts.Length == 0)
        {
            return;
        }

        if (!TryParseCommand(parts, fromRadio, out string cmd, out string? arg))
        {
            return;
        }

        // SPEC 6.4: Hungarian (or English) words to the English command.
        (cmd, arg) = CommandWordsFor(user).Translate(cmd, arg);

        if (cmd == "pin" && IsPinDigits(arg))
        {
            // PIN entry, not the captain's set/clear (SPEC 5.3).
            if (string.IsNullOrEmpty(_pin))
            {
                WriteLine(T("arc.pin.notset"), ArcStatusFormat.Tone.Warn);
            }
            else
            {
                HandlePinEntry(user, arg!);
            }

            return;
        }

        bool lockdownOff = cmd == "lockdown" && (arg?.StartsWith("off", StringComparison.OrdinalIgnoreCase) ?? false);
        if (_lockdown && !lockdownOff)
        {
            WriteLine(T("arc.lockdown.on"));
            return;
        }
        if (_lockdown && lockdownOff && !HasCaptainCard(user))
        {
            WriteLine(T("arc.access.captain"), ArcStatusFormat.Tone.Error);
            return;
        }
        if (!lockdownOff && !MayAccess(user, out string accessReply, fromRadio))
        {
            WriteLine(accessReply, ArcStatusFormat.Tone.Error);
            return;
        }

        double now = DateTime.UtcNow.TimeOfDay.TotalSeconds;
        while (_commandTimes.Count > 0 && now - _commandTimes.Peek() > 1.0)
        {
            _commandTimes.Dequeue();
        }
        if (_commandTimes.Count >= CommandsPerSecond)
        {
            WriteLine(T("arc.cmd.ratelimit"), ArcStatusFormat.Tone.Error);
            return;
        }
        _commandTimes.Enqueue(now);

        ExecuteCommand(cmd, arg, user, fromRadio);
    }

    /// <summary>
    /// Terminal: unprefixed only (status, on, off, ...). Radio: "arc" prefix required.
    /// </summary>
    private static bool TryParseCommand(string[] parts, bool fromRadio, out string cmd, out string? arg)
    {
        cmd = "";
        arg = null;
        if (parts.Length == 0)
        {
            return false;
        }

        string head = parts[0].ToLowerInvariant();
        if (fromRadio)
        {
            if (head != "arc")
            {
                return false;
            }

            cmd = parts.Length > 1 ? parts[1].ToLowerInvariant() : "help";
            arg = parts.Length > 2 ? string.Join(" ", parts, 2, parts.Length - 2) : null;
            return true;
        }

        // Terminal: no "arc &lt;cmd&gt;" alias. A leading "arc" is an unknown command.
        cmd = head;
        arg = parts.Length > 1 ? string.Join(" ", parts, 1, parts.Length - 1) : null;
        return true;
    }

    /// <summary>"pin 1234" (radio: "arc pin 1234") as a PIN entry: the digits, or null.</summary>
    private string? PinEntryDigits(string raw, bool fromRadio, Character? user)
    {
        string[] parts = SplitCommand(raw);
        if (!TryParseCommand(parts, fromRadio, out string cmd, out string? arg))
        {
            return null;
        }

        (cmd, arg) = CommandWordsFor(user).Translate(cmd, arg);
        return cmd == "pin" && IsPinDigits(arg) ? arg : null;
    }

    internal static bool IsPinDigits(string? arg)
    {
        return arg != null && arg.Length >= 1 && arg.Length <= 8 && arg.All(char.IsDigit);
    }

    private static string[] SplitCommand(string raw)
    {
        return raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    }

    private void ExecuteCommand(string cmd, string? arg, Character? user, bool fromRadio)
    {
        switch (cmd)
        {
            case "help":
                WriteHelp(arg, fromRadio);
                break;
            case "status":
                WriteStatus();
                break;
            case "on":
                _masterOn = true;
                WriteLine(T("arc.cmd.on"), ArcStatusFormat.Tone.Ok);
                ReportRodsAfterOn();
                break;
            case "off":
                _masterOn = false;
                _protectionLock = false;
                ClearControlPowerState();
                RestoreManagedBatteries();
                WriteLine(T("arc.cmd.off"), ArcStatusFormat.Tone.Warn);
                break;
            case "auto":
                _autoMode = true;
                WriteLine(T("arc.cmd.auto"));
                break;
            case "manual":
                _autoMode = false;
                WriteLine(T("arc.cmd.manual"));
                break;
            case "fission":
                SetManual("fission", arg, ref _manualFission);
                break;
            case "turbine":
                SetManual("turbine", arg, ref _manualTurbine);
                break;
            case "limit":
                SetLimit(arg);
                break;
            case "hp":
                SetFlag(arg, ref _heatProtectionOn, "arc.cmd.hp.on", "arc.cmd.hp.off");
                break;
            case "restart":
                DoRestart();
                break;
            case "autorestart":
                SetFlag(arg, ref _autoRestart, "arc.cmd.autorestart.on", "arc.cmd.autorestart.off");
                break;
            case "fuelwarn":
                SetThreshold(arg, ref _fuelWarnPercent, 1f, 50f, "arc.cmd.fuelwarn", "%");
                break;
            case "cond":
                SetCond(arg);
                break;
            case "overload":
                SetFlag(arg, ref _overloadOn, "arc.cmd.overload.on", "arc.cmd.overload.off");
                break;
            case "battery":
                SetBattery(arg);
                break;
            case "pin":
                SetPin(arg, user);
                break;
            case "lockdown":
                SetLockdown(arg, user);
                break;
            case "radio":
                SetFlag(arg, ref _radioOn, "arc.cmd.radio.on", "arc.cmd.radio.off");
                break;
            case "alarm":
                SetAlarm(arg);
                break;
            case "light":
                SetFlag(arg, ref _lightOn, "arc.cmd.light.on", "arc.cmd.light.off");
                break;
            case "fuel":
                WriteFuel();
                break;
            case "cls":
                if (fromRadio)
                {
                    // Terminal only: nothing to clear on the radio.
                    WriteLine(T("arc.cmd.cls.radio"), ArcStatusFormat.Tone.Warn);
                }
                else
                {
                    ClearScreen();
                }
                break;
            case "log":
                WriteLog(arg);
                break;
            default:
                WriteLine(T(fromRadio ? "arc.cmd.unknown.radio" : "arc.cmd.unknown"), ArcStatusFormat.Tone.Error);
                break;
        }
    }

    private void WriteHelp(string? name, bool fromRadio)
    {
        Layout lay = CurrentLayout();
        List<string>? lines = ArcOutput.BuildHelp(name, fromRadio, lay, T);
        if (lines == null)
        {
            WriteLine(T(fromRadio ? "arc.cmd.unknown.radio" : "arc.cmd.unknown"), ArcStatusFormat.Tone.Error);
            return;
        }

        WriteOutput(string.IsNullOrWhiteSpace(name) ? "help" : "help " + name.Trim(), lines, lay);
    }

    private void SetManual(string what, string? arg, ref float target)
    {
        if (_autoMode)
        {
            WriteLine(T("arc.cmd.needmanual"), ArcStatusFormat.Tone.Error);
            return;
        }
        if (string.IsNullOrEmpty(arg))
        {
            WriteLine(T("arc.cmd.value", ("v", target.ToString("0.##", CultureInfo.InvariantCulture) + "%")));
            return;
        }
        if (!TryParseNumber(arg, out float value) || value < 0f || value > 100f)
        {
            WriteLine(T("arc.cmd.badinput", ("hint", "Use a number from 0 to 100.")), ArcStatusFormat.Tone.Error);
            return;
        }
        target = value;
        WriteLine(T("arc.cmd.value", ("v", target.ToString("0.##", CultureInfo.InvariantCulture) + "%")));
    }

    private void SetLimit(string? arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            WriteLine(_outputLimitKw is float kw
                ? T("arc.cmd.limit.on", ("kw", kw.ToString("0.##", CultureInfo.InvariantCulture)))
                : T("arc.cmd.limit.off"));
            return;
        }
        if (arg.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            _outputLimitKw = null;
            WriteLine(T("arc.cmd.limit.off"));
            return;
        }
        if (!TryParseNumber(arg, out float value) || value < 0f)
        {
            WriteLine(T("arc.cmd.badinput", ("hint", "Use a kW value, or off.")), ArcStatusFormat.Tone.Error);
            return;
        }
        _outputLimitKw = value;
        WriteLine(T("arc.cmd.limit.on", ("kw", value.ToString("0.##", CultureInfo.InvariantCulture))));
    }

    private void SetFlag(string? arg, ref bool flag, string onKey, string offKey)
    {
        if (string.IsNullOrEmpty(arg))
        {
            WriteLine(T(flag ? onKey : offKey));
            return;
        }
        if (arg.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            flag = true;
            WriteLine(T(onKey));
            return;
        }
        if (arg.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            flag = false;
            WriteLine(T(offKey));
            return;
        }
        WriteLine(T("arc.cmd.badinput", ("hint", "Use on or off.")), ArcStatusFormat.Tone.Error);
    }

    private void DoRestart()
    {
        if (!_masterOn)
        {
            WriteLine(T("arc.cmd.needon"), ArcStatusFormat.Tone.Error);
            return;
        }
        if (!_protectionLock)
        {
            WriteLine(T("arc.cmd.restart.none"), ArcStatusFormat.Tone.Warn);
            return;
        }
        float t = Hottest(GetWiredReactors());
        if (t >= RestartMaxCelsius)
        {
            WriteLine(T("arc.cmd.restart.wait", ("t", t.ToString("0", CultureInfo.InvariantCulture))), ArcStatusFormat.Tone.Warn);
            return;
        }
        _protectionLock = false;
        _warnedBroken = false;
        LogEvent(T("arc.log.restart"));
        WriteLine(T("arc.cmd.restart.ok"), ArcStatusFormat.Tone.Ok);
    }

    private void SetThreshold(string? arg, ref float value, float min, float max, string key, string suffix)
    {
        if (string.IsNullOrEmpty(arg))
        {
            WriteLine(T("arc.cmd.value", ("v", value.ToString("0.##", CultureInfo.InvariantCulture) + suffix)));
            return;
        }
        if (!TryParseNumber(arg, out float parsed) || parsed < min || parsed > max)
        {
            WriteLine(T("arc.cmd.badinput", ("hint", "Use a number from " + min.ToString("0", CultureInfo.InvariantCulture) + " to " + max.ToString("0", CultureInfo.InvariantCulture) + ".")), ArcStatusFormat.Tone.Error);
            return;
        }
        value = parsed;
        WriteLine(T("arc.cmd.value", ("v", value.ToString("0.##", CultureInfo.InvariantCulture) + suffix)));
    }

    private void SetCond(string? arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            WriteLine(T("arc.cmd.cond", ("v", _condWarnPercent.ToString("0.##", CultureInfo.InvariantCulture))));
            return;
        }
        if (arg.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            _condWarnPercent = 0f;
            WriteLine(T("arc.cmd.cond.off"));
            return;
        }
        SetThreshold(arg, ref _condWarnPercent, 0f, 100f, "arc.cmd.cond", "%");
    }

    private void SetBattery(string? arg)
    {
        string[] parts = string.IsNullOrEmpty(arg) ? Array.Empty<string>() : SplitCommand(arg);
        if (parts.Length == 0 || parts[0] is "on" or "off")
        {
            if (parts.Length == 0)
            {
                WriteLine(T(_batteryOn ? "arc.cmd.battery.on" : "arc.cmd.battery.off"));
                return;
            }
            SetFlag(parts[0], ref _batteryOn, "arc.cmd.battery.on", "arc.cmd.battery.off");
            if (!_batteryOn)
            {
                RestoreManagedBatteries();
            }
            return;
        }
        if (parts[0] == "prio")
        {
            SetFlag(parts.Length > 1 ? parts[1] : null, ref _batteryPrio, "arc.cmd.batteryprio.on", "arc.cmd.batteryprio.off");
            return;
        }
        if (parts[0] == "charge")
        {
            string? mode = parts.Length > 1 ? parts[1] : null;
            if (string.IsNullOrEmpty(mode))
            {
                WriteLine(T("arc.cmd.batterycharge", ("v", _batteryChargeMode == 1 ? "on" : (_batteryChargeMode == 2 ? "off" : "auto"))));
                return;
            }
            if (mode.Equals("on", StringComparison.OrdinalIgnoreCase)) { _batteryChargeMode = 1; }
            else if (mode.Equals("off", StringComparison.OrdinalIgnoreCase)) { _batteryChargeMode = 2; }
            else if (mode.Equals("auto", StringComparison.OrdinalIgnoreCase)) { _batteryChargeMode = 0; }
            else
            {
                WriteLine(T("arc.cmd.badinput", ("hint", "Use on, off, or auto.")), ArcStatusFormat.Tone.Error);
                return;
            }
            WriteLine(T("arc.cmd.batterycharge", ("v", mode.ToLowerInvariant())));
            return;
        }
        if (parts[0] == "reserve")
        {
            string? value = parts.Length > 1 ? parts[1] : null;
            SetThreshold(value, ref _batteryReserve, 0f, 100f, "arc.cmd.batteryreserve", "%");
            return;
        }
        WriteLine(T("arc.cmd.unknown"), ArcStatusFormat.Tone.Error);
    }

    private void SetPin(string? arg, Character? user)
    {
        if (!HasCaptainCard(user))
        {
            WriteLine(T("arc.access.captain"), ArcStatusFormat.Tone.Error);
            return;
        }
        string[] parts = string.IsNullOrEmpty(arg) ? Array.Empty<string>() : SplitCommand(arg);
        if (parts.Length == 0)
        {
            WriteLine(string.IsNullOrEmpty(_pin) ? T("arc.cmd.pin.off") : T("arc.cmd.pin.on"));
            return;
        }
        if (parts[0].Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            _pin = "";
            _pinUnlocked.Clear();
            _pinFails = 0;
            _pinPrompted = false;
            WriteLine(T("arc.cmd.pin.off"));
            return;
        }
        if (parts[0].Equals("set", StringComparison.OrdinalIgnoreCase) && parts.Length > 1)
        {
            string digits = parts[1];
            if (digits.Length != 4 || !digits.All(char.IsDigit))
            {
                WriteLine(T("arc.cmd.badinput", ("hint", "Use four digits, for example arc pin set 1234.")), ArcStatusFormat.Tone.Error);
                return;
            }
            _pin = digits;
            _pinUnlocked.Clear();
            _pinPrompted = false;
            WriteLine(T("arc.cmd.pin.on"));
            return;
        }
        WriteLine(T("arc.cmd.badinput", ("hint", "Use arc pin set 1234 or arc pin clear.")), ArcStatusFormat.Tone.Error);
    }

    private void SetLockdown(string? arg, Character? user)
    {
        if (!HasCaptainCard(user))
        {
            WriteLine(T("arc.access.captain"), ArcStatusFormat.Tone.Error);
            return;
        }
        bool previous = _lockdown;
        SetFlag(arg, ref _lockdown, "arc.lockdown.on", "arc.cmd.lockdown.off");
        if (previous && !_lockdown)
        {
            _pinFails = 0;
            _pinLockoutTimer = 0f;
        }
        if (_lockdown)
        {
            LogEvent(T("arc.lockdown.on"));
        }
    }

    private void SetAlarm(string? arg)
    {
        if (!string.IsNullOrEmpty(arg) && arg.Equals("test", StringComparison.OrdinalIgnoreCase))
        {
            WriteLine(T("arc.cmd.alarm.test"));
            LogEvent(T("arc.cmd.alarm.test"));
            return;
        }
        SetFlag(arg, ref _alarmOn, "arc.cmd.alarm.on", "arc.cmd.alarm.off");
    }
    private static bool TryParseNumber(string raw, out float value)
    {
        string s = raw.Trim().TrimEnd('%').Replace(',', '.');
        return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
