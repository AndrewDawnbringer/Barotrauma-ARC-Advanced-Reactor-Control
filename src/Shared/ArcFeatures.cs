using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;

namespace ARC;

internal static class ArcReactorLock
{
    internal static bool ShouldLockConsole(this Reactor reactor)
    {
        return ArcTerminal.IsReactorConsoleLocked(reactor);
    }
}

public partial class ArcTerminal
{
    private const float ReserveHysteresisPoints = 5f;
    private const float OverloadSeconds = 3f;
    private const int LogCapacity = 50;
    private const int PinLockoutFails = 3;
    private const int PinLockdownFails = 5;
    private const float PinLockoutSeconds = 60f;

    private string _pin = "";
    private bool _lockdown;
    private bool _radioOn = true;
    private bool _chatOn = true;
    private bool _alarmOn = true;
    private bool _lightOn = true;
    private bool _batteryOn = true;
    private bool _batteryPrio = true;
    private int _batteryChargeMode; // 0 auto, 1 on, 2 off
    private float _batteryReserve = 10f;
    private float _fuelWarnPercent = FuelWarnPercent;
    private float _condWarnPercent = LowConditionPercent;
    private bool _overloadOn = true;
    private int _pinFails;
    private float _pinLockoutTimer;
    private readonly HashSet<ushort> _pinUnlocked = new();
    private readonly List<(string Time, string Text)> _log = new();
    private readonly Dictionary<ushort, bool> _batteryHeld = new();
    private readonly HashSet<ushort> _fuelWarnedSlots = new();
    private float _overloadTimer;
    private bool _overloadWarned;
#if CLIENT
    private float _flickerTimer;
    private bool _flickerDark;
#endif
    private bool _wasBroken;
    private bool _pinPrompted;

    internal bool RadioEnabled => _radioOn;
    // SPEC 15: saved with the submarine / campaign. Not encrypted (including the PIN).
    [Serialize(false, IsPropertySaveable.Yes)]
    public bool SavedMasterOn { get => _masterOn; set => _masterOn = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedAutoMode { get => _autoMode; set => _autoMode = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedHeatProtection { get => _heatProtectionOn; set => _heatProtectionOn = value; }

    [Serialize(false, IsPropertySaveable.Yes)]
    public bool SavedAutoRestart { get => _autoRestart; set => _autoRestart = value; }

    [Serialize(0f, IsPropertySaveable.Yes)]
    public float SavedLimitKw { get => _outputLimitKw ?? 0f; set => _outputLimitKw = value > 0f ? value : null; }

    [Serialize("", IsPropertySaveable.Yes)]
    public string SavedPin { get => _pin; set => _pin = value ?? ""; }

    [Serialize(false, IsPropertySaveable.Yes)]
    public bool SavedLockdown { get => _lockdown; set => _lockdown = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedRadio { get => _radioOn; set => _radioOn = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedChat { get => _chatOn; set => _chatOn = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedAlarm { get => _alarmOn; set => _alarmOn = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedLight { get => _lightOn; set => _lightOn = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedBattery { get => _batteryOn; set => _batteryOn = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedBatteryPrio { get => _batteryPrio; set => _batteryPrio = value; }

    [Serialize(0, IsPropertySaveable.Yes)]
    public int SavedBatteryChargeMode { get => _batteryChargeMode; set => _batteryChargeMode = value; }

    [Serialize(10f, IsPropertySaveable.Yes)]
    public float SavedBatteryReserve { get => _batteryReserve; set => _batteryReserve = value; }

    [Serialize(5f, IsPropertySaveable.Yes)]
    public float SavedFuelWarn { get => _fuelWarnPercent; set => _fuelWarnPercent = value; }

    [Serialize(30f, IsPropertySaveable.Yes)]
    public float SavedCondWarn { get => _condWarnPercent; set => _condWarnPercent = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedOverload { get => _overloadOn; set => _overloadOn = value; }


    internal static bool IsReactorConsoleLocked(Reactor reactor)
    {
        if (ReactorOwners.TryGetValue(reactor.Item.ID, out ArcTerminal? owner))
        {
            return owner.ShouldLockConsole(reactor);
        }

        foreach (Item item in Item.ItemList)
        {
            foreach (ItemComponent component in item.Components)
            {
                if (component is ArcTerminal terminal && terminal.ShouldLockConsole(reactor))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal bool ShouldLockConsole(Reactor reactor)
    {
        if (!_masterOn)
        {
            return false;
        }

        if (!IsOwnedByThis(reactor) && !IsWiredTo(reactor))
        {
            return false;
        }

        // 8.1 / 8.5 exception: broken or unpowered while in control stays locked.
        if (Item.ConditionPercentage <= 0f || !HasPower)
        {
            return IsOwnedByThis(reactor) || IsWiredTo(reactor);
        }

        return _autoMode && IsOwnedByThis(reactor);
    }

    internal static void NotifyEmergencyShutdown(Reactor reactor)
    {
        if (ReactorOwners.TryGetValue(reactor.Item.ID, out ArcTerminal? owner) && owner._masterOn)
        {
            owner._protectionLock = true;
            owner.LogEvent(T("arc.log.emergency", ("n", owner.DisplayIndex(reactor).ToString(CultureInfo.InvariantCulture))));
            owner.WriteLine(T("arc.cmd.emergency"));
        }
    }

    internal bool IsPinPending(Character? character)
    {
        if (string.IsNullOrEmpty(_pin) || character == null)
        {
            return false;
        }

        return !_pinUnlocked.Contains(character.ID);
    }

    internal void HandlePinEntry(Character? character, string raw)
    {
        string digits = new string((raw ?? "").Trim().Where(char.IsDigit).ToArray());
        ShowMaskedPin(raw ?? "");

        if (_pinLockoutTimer > 0f)
        {
            WriteLine(T("arc.pin.lockout"));
            return;
        }

        if (digits != _pin)
        {
            _pinFails++;
            WriteLine(T("arc.pin.fail", ("n", _pinFails.ToString(CultureInfo.InvariantCulture))));
            LogEvent(T("arc.log.pinfail"));
            if (_pinFails >= PinLockdownFails)
            {
                _lockdown = true;
                WriteLine(T("arc.lockdown.on"));
                LogEvent(T("arc.lockdown.on"));
            }
            else if (_pinFails >= PinLockoutFails)
            {
                _pinLockoutTimer = PinLockoutSeconds;
                WriteLine(T("arc.pin.lockout"));
            }
            else
            {
                PromptPin();
            }

            return;
        }

        if (character != null)
        {
            _pinUnlocked.Add(character.ID);
        }

        _pinFails = 0;
        WriteLine(T("arc.pin.ok"));
    }

    private void ShowMaskedPin(string raw)
    {
        _terminal ??= FindTerminalComponent(Item);
        if (_terminal == null)
        {
            return;
        }

        int n = Math.Clamp((raw ?? "").Trim().Length, 0, 4);
        SetTerminalShowMessage(_terminal, new string('*', Math.Max(n, 1)));
        IList? history = GetMessageHistory(_terminal);
        if (history != null)
        {
            _historySeen = history.Count;
        }
    }

    private static void SetTerminalShowMessage(ItemComponent terminal, string text)
    {
        terminal.GetType().GetProperty("ShowMessage")?.SetValue(terminal, text);
    }

    private void PromptPin()
    {
        if (!_pinPrompted)
        {
            _pinPrompted = true;
            WriteLine(T("arc.pin.prompt"));
        }
    }

    internal static bool TryHandleRadio(Character sender, string text, out string reply)
    {
        reply = "";
        string trimmed = (text ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (!ChatMessage.CanUseRadio(sender, out WifiComponent? radio) || radio == null)
        {
            return false;
        }

        bool looksLikeCommand = trimmed.StartsWith("arc", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("help", StringComparison.OrdinalIgnoreCase);
        bool looksLikePin = trimmed.Length <= 4 && trimmed.All(char.IsDigit);
        if (!looksLikeCommand && !looksLikePin)
        {
            return false;
        }

        ArcTerminal? target = FindRadioTarget(sender, radio, looksLikePin);
        if (target == null)
        {
            return looksLikeCommand;
        }

        if (!target._radioOn)
        {
            return looksLikeCommand;
        }

        if (!target.MayAccess(sender, out string accessReply, forRadio: true))
        {
            reply = accessReply;
            return true;
        }

        if (target.IsPinPending(sender))
        {
            if (looksLikePin)
            {
                var captured = new List<string>();
                target.WithCapturedOutput(captured, () => target.HandlePinEntry(sender, trimmed));
                reply = string.Join("\n", captured);
                return true;
            }

            if (looksLikeCommand)
            {
                reply = T("arc.pin.prompt");
                return true;
            }

            return false;
        }

        if (!looksLikeCommand)
        {
            return false;
        }

        var lines = new List<string>();
        target.WithCapturedOutput(lines, () => target.HandleCommandLine(trimmed));
        reply = string.Join("\n", lines);
        return true;
    }

    private static ArcTerminal? FindRadioTarget(Character sender, WifiComponent radio, bool pinEntry)
    {
        var candidates = new List<(float Dist, ArcTerminal Terminal)>();
        Vector2 radioPos = radio.Item.WorldPosition;
        foreach (ArcTerminal terminal in ArcHarmony.AllTerminals())
        {
            if (!terminal._radioOn)
            {
                continue;
            }

            float dist = Vector2.Distance(radioPos, terminal.Item.WorldPosition);
            if (dist > radio.Range)
            {
                continue;
            }

            if (terminal._lockdown && !HasCaptainCard(sender) && !pinEntry)
            {
                continue;
            }

            if (!terminal.HasRequiredCard(sender))
            {
                continue;
            }

            candidates.Add((dist, terminal));
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        candidates.Sort((a, b) => a.Dist.CompareTo(b.Dist));
        return candidates[0].Terminal;
    }

    private List<string>? _outputCapture;

    private void WithCapturedOutput(List<string> lines, Action action)
    {
        _outputCapture = lines;
        try
        {
            action();
        }
        finally
        {
            _outputCapture = null;
        }
    }

    internal bool MayAccess(Character? character, out string reply, bool forRadio)
    {
        reply = "";
        if (character == null)
        {
            return false;
        }

        if (!HasRequiredCard(character))
        {
            reply = T("arc.access.card");
            return false;
        }

        if (_lockdown && !HasCaptainCard(character))
        {
            reply = T("arc.lockdown.on");
            return false;
        }

        return true;
    }

    internal static bool HasCaptainCard(Character? character)
    {
        if (character?.Inventory == null)
        {
            return false;
        }

        foreach (Item item in EnumerateInventory(character))
        {
            var card = item.GetComponent<IdCard>();
            if (card?.OwnerTagSet != null && card.OwnerTagSet.Contains(new Identifier("id_captain")))
            {
                return true;
            }

            if (item.HasTag(new Identifier("id_captain")))
            {
                return true;
            }
        }

        return false;
    }

    internal bool HasRequiredCard(Character character)
    {
        MethodInfo? method = Item.GetType().GetMethod("HasAccess", BindingFlags.Instance | BindingFlags.Public)
            ?? GetType().GetMethod("HasRequiredItems", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (method != null)
        {
            try
            {
                object? result = method.GetParameters().Length switch
                {
                    1 => method.Invoke(method.DeclaringType == Item.GetType() ? Item : this, new object[] { character }),
                    2 => method.Invoke(this, new object[] { character, false }),
                    _ => true,
                };
                if (result is bool ok)
                {
                    return ok;
                }
            }
            catch
            {
                // Fall through: open by default if the access method cannot be used.
            }
        }

        return true;
    }

    private static IEnumerable<Item> EnumerateInventory(Character character)
    {
        Inventory? inventory = character.Inventory;
        if (inventory == null)
        {
            yield break;
        }

        PropertyInfo? all = inventory.GetType().GetProperty("AllItems")
            ?? inventory.GetType().GetProperty("AllItemsMod");
        if (all?.GetValue(inventory) is IEnumerable<Item> items)
        {
            foreach (Item item in items)
            {
                if (item != null)
                {
                    yield return item;
                }
            }

            yield break;
        }

        for (int i = 0; i < 20; i++)
        {
            Item? item = inventory.GetItemAt(i);
            if (item != null)
            {
                yield return item;
            }
        }
    }

    internal void ApplyTerminalDisplay(ItemComponent terminal)
    {
#if CLIENT
        bool unpowered = !HasPower;
        bool broken = Item.ConditionPercentage <= 0f;
        bool degraded = !broken && Item.ConditionPercentage < 50f;

        if (degraded)
        {
            _flickerTimer -= (float)Timing.Step;
            if (_flickerTimer <= 0f)
            {
                _flickerDark = !_flickerDark && Rand.Range(0f, 1f) < 0.35f;
                _flickerTimer = _flickerDark ? 0.08f : Rand.Range(0.6f, 1.8f);
            }
        }
        else
        {
            _flickerDark = false;
        }

        bool dark = unpowered || _flickerDark;
        SetTerminalReadonly(terminal, unpowered || broken);

        FieldInfo? historyField = AccessToolsField(terminal, "historyBox");
        FieldInfo? inputField = AccessToolsField(terminal, "inputBox");
        if (historyField?.GetValue(terminal) is GUIComponent history)
        {
            history.Visible = !dark;
        }

        if (inputField?.GetValue(terminal) is GUIComponent input)
        {
            input.Visible = !unpowered && !broken;
        }

        PropertyInfo? textColor = terminal.GetType().GetProperty("TextColor");
        if (textColor != null)
        {
            textColor.SetValue(terminal, dark ? new Color(0, 0, 0, 0) : new Color(50, 205, 50, 255));
        }
#endif
    }

#if CLIENT
    private static FieldInfo? AccessToolsField(object obj, string name)
    {
        return obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    }

    private static void SetTerminalReadonly(ItemComponent terminal, bool value)
    {
        terminal.GetType().GetProperty("Readonly")?.SetValue(terminal, value);
    }
#endif

    private void UpdateFeatures(float deltaTime)
    {
        if (_pinLockoutTimer > 0f)
        {
            _pinLockoutTimer = Math.Max(0f, _pinLockoutTimer - deltaTime);
        }

        bool broken = Item.ConditionPercentage <= 0f;
        if (_wasBroken && !broken && HasPower)
        {
            // SPEC 4.8.2: a screwdriver repair restores control; no extra restart.
            _protectionLock = false;
            _warnedBroken = false;
            WriteLine(T("arc.cond.repaired"));
        }

        if (broken && HasPower && !_warnedBroken)
        {
            // Announced from ColdShutdown; keep the flag consistent.
        }

        _wasBroken = broken;

        if (!string.IsNullOrEmpty(_pin) && !_pinPrompted && HasPower && !broken)
        {
            Character? user = FindSelectedUser();
            if (user != null && IsPinPending(user))
            {
                PromptPin();
            }
        }

        if (!_masterOn)
        {
            RestoreManagedBatteries();
            return;
        }

        UpdateFuelAndConditionWarnings();
        UpdateOverload(deltaTime);
    }

    private Character? FindSelectedUser()
    {
        foreach (Character character in Character.CharacterList)
        {
            if (character.SelectedItem == Item)
            {
                return character;
            }
        }
#if CLIENT
        if (Character.Controlled?.SelectedItem == Item)
        {
            return Character.Controlled;
        }
#endif
        return null;
    }

    private void UpdateFuelAndConditionWarnings()
    {
        int n = 0;
        foreach (var (reactor, missing) in GetWiringReport())
        {
            n++;
            if (missing.Count > 0)
            {
                continue;
            }

            if (reactor.Item.ConditionPercentage < _condWarnPercent)
            {
                WriteOnce("cond" + reactor.Item.ID, T("arc.warn.reactorcond",
                    ("n", n.ToString(CultureInfo.InvariantCulture)),
                    ("x", reactor.Item.ConditionPercentage.ToString("0", CultureInfo.InvariantCulture))));
            }

            var container = reactor.Item.GetComponent<ItemContainer>();
            if (container?.Inventory == null)
            {
                continue;
            }

            for (int slot = 0; slot < 4; slot++)
            {
                Item? rod = container.Inventory.GetItemAt(slot);
                ushort key = (ushort)(reactor.Item.ID * 10 + slot);
                if (rod == null)
                {
                    if (_fuelWarnedSlots.Add(key))
                    {
                        WriteLine(T("arc.fuel.empty",
                            ("n", n.ToString(CultureInfo.InvariantCulture)),
                            ("r", (slot + 1).ToString(CultureInfo.InvariantCulture))));
                    }

                    continue;
                }

                float percent = rod.ConditionPercentage;
                if (percent <= _fuelWarnPercent)
                {
                    if (_fuelWarnedSlots.Add(key))
                    {
                        WriteLine(percent <= 0f
                            ? T("arc.fuel.empty", ("n", n.ToString(CultureInfo.InvariantCulture)), ("r", (slot + 1).ToString(CultureInfo.InvariantCulture)))
                            : T("arc.fuel.rod",
                                ("n", n.ToString(CultureInfo.InvariantCulture)),
                                ("r", (slot + 1).ToString(CultureInfo.InvariantCulture)),
                                ("x", percent.ToString("0", CultureInfo.InvariantCulture))));
                    }
                }
                else if (percent >= _fuelWarnPercent + 2f)
                {
                    _fuelWarnedSlots.Remove(key);
                }
            }
        }
    }

    private readonly HashSet<string> _onceKeys = new();

    private void WriteOnce(string key, string text)
    {
        if (_onceKeys.Add(key))
        {
            WriteLine(text);
        }
    }

    private void UpdateOverload(float deltaTime)
    {
        if (!_overloadOn)
        {
            _overloadTimer = 0f;
            return;
        }

        var wired = GetWiredReactors();
        if (wired.Count == 0)
        {
            return;
        }

        float load = GetGridLoad(wired[0]) ?? 0f;
        float supply = 0f;
        foreach (Reactor reactor in wired)
        {
            supply += Math.Max(0f, GetReactorMaxOutput(reactor));
        }

        if (_batteryOn)
        {
            foreach (var (battery, onGrid) in GetBatteries(wired))
            {
                if (onGrid && !battery.OutputDisabled)
                {
                    supply += Math.Max(0f, battery.MaxOutPut);
                }
            }
        }

        if (load > supply + 1f)
        {
            _overloadTimer += deltaTime;
            if (_overloadTimer >= OverloadSeconds && !_overloadWarned)
            {
                _overloadWarned = true;
                WriteLine(T("arc.warn.overload"));
                LogEvent(T("arc.warn.overload"));
            }
        }
        else
        {
            _overloadTimer = 0f;
            _overloadWarned = false;
        }
    }

    private void LogEvent(string text)
    {
        string time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        _log.Add((time, text));
        while (_log.Count > LogCapacity)
        {
            _log.RemoveAt(0);
        }
    }

    internal float EffectiveLoad(List<Reactor> group, float load)
    {
        if (!_batteryOn)
        {
            RestoreManagedBatteries();
            return load;
        }

        UpdateBatteryHoldback(group);

        if (_batteryChargeMode == 1)
        {
            ChargeManaged(group, full: true);
        }
        else if (_batteryChargeMode == 2)
        {
            SetManagedCharge(group, 0f);
        }
        else
        {
            // auto: do not charge except from surplus (docking is not in this pass).
            MaybeSurplusCharge(group, load);
        }

        if (!_batteryPrio || !_autoMode)
        {
            return load;
        }

        float batteryOut = 0f;
        float chargePctSum = 0f;
        int count = 0;
        foreach (var (battery, onGrid) in GetBatteries(group))
        {
            if (!onGrid)
            {
                continue;
            }

            count++;
            chargePctSum += battery.ChargePercentage;
            if (!IsHeldBack(battery))
            {
                batteryOut += Math.Max(0f, battery.MaxOutPut);
            }
        }

        if (count == 0)
        {
            return load;
        }

        if (batteryOut + 1f >= load && chargePctSum / count > _batteryReserve)
        {
            return 0f; // warm idle: batteries cover the load
        }

        return Math.Max(0f, load - batteryOut);
    }

    internal bool BatteriesCoverLoad => false; // used only as a marker; EffectiveLoad returns 0

    private void UpdateBatteryHoldback(List<Reactor> group)
    {
        foreach (var (battery, onGrid) in GetBatteries(group))
        {
            if (!onGrid)
            {
                continue;
            }

            ushort id = battery.Item.ID;
            bool held = _batteryHeld.TryGetValue(id, out bool was) && was;
            if (!held && battery.ChargePercentage < _batteryReserve)
            {
                held = true;
            }
            else if (held && battery.ChargePercentage >= _batteryReserve + ReserveHysteresisPoints)
            {
                held = false;
            }

            _batteryHeld[id] = held;
            SetOutputDisabled(battery, held);
        }
    }

    private bool IsHeldBack(PowerContainer battery)
    {
        return _batteryHeld.TryGetValue(battery.Item.ID, out bool held) && held;
    }

    private void MaybeSurplusCharge(List<Reactor> group, float load)
    {
        float canReach = 0f;
        bool blocked = false;
        foreach (Reactor reactor in group)
        {
            canReach += GetReactorMaxOutput(reactor) * 0.5f;
            if (reactor.Temperature >= HeatProtectReduceCelsius || reactor.AvailableFuel <= 0f)
            {
                blocked = true;
            }
        }

        if (blocked || load > canReach)
        {
            SetManagedCharge(group, 0f);
            return;
        }

        // Charge the least-charged battery first, in 10% steps, if there is surplus headroom.
        PowerContainer? target = null;
        float lowest = 101f;
        foreach (var (battery, onGrid) in GetBatteries(group))
        {
            if (!onGrid || battery.ChargePercentage >= 99f)
            {
                continue;
            }

            if (battery.Efficiency < 0.5f)
            {
                // Supercapacitors: only when charge is forced on, or while docked (not in this pass).
                continue;
            }

            if (battery.ChargePercentage < lowest)
            {
                lowest = battery.ChargePercentage;
                target = battery;
            }
        }

        foreach (var (battery, onGrid) in GetBatteries(group))
        {
            if (!onGrid)
            {
                continue;
            }

            if (battery == target)
            {
                float step = battery.MaxRechargeSpeed * 0.1f;
                battery.RechargeSpeed = Math.Min(battery.MaxRechargeSpeed, Math.Max(step, battery.RechargeSpeed));
            }
            else
            {
                battery.RechargeSpeed = 0f;
            }
        }
    }

    private void ChargeManaged(List<Reactor> group, bool full)
    {
        foreach (var (battery, onGrid) in GetBatteries(group))
        {
            if (onGrid)
            {
                battery.RechargeSpeed = full ? battery.MaxRechargeSpeed : 0f;
            }
        }
    }

    private void SetManagedCharge(List<Reactor> group, float speed)
    {
        foreach (var (battery, onGrid) in GetBatteries(group))
        {
            if (onGrid)
            {
                battery.RechargeSpeed = speed;
            }
        }
    }

    private void RestoreManagedBatteries()
    {
        foreach (var (battery, _) in GetBatteries(null))
        {
            if (_batteryHeld.ContainsKey(battery.Item.ID))
            {
                SetOutputDisabled(battery, false);
            }
        }

        _batteryHeld.Clear();
    }

    private static readonly PropertyInfo? OutputDisabledProperty =
        typeof(PowerContainer).GetProperty("OutputDisabled", BindingFlags.Instance | BindingFlags.Public);

    private static void SetOutputDisabled(PowerContainer battery, bool value)
    {
        OutputDisabledProperty?.GetSetMethod(nonPublic: true)?.Invoke(battery, new object[] { value });
    }

    private List<(PowerContainer Battery, bool OnGrid)> GetBatteries(List<Reactor>? group)
    {
        GridInfo? grid = null;
        if (group != null && group.Count > 0)
        {
            grid = FindConnection(group[0].Item, "power_out")?.Grid
                ?? FindConnection(group[0].Item, "power_in")?.Grid;
        }

        var list = new List<(PowerContainer, bool)>();
        foreach (Item item in Item.ItemList)
        {
            var battery = item.GetComponent<PowerContainer>();
            if (battery == null)
            {
                continue;
            }

            GridInfo? batteryGrid = FindConnection(item, "power_out")?.Grid
                ?? FindConnection(item, "power_in")?.Grid;
            bool onGrid = grid != null && ReferenceEquals(grid, batteryGrid);
            list.Add((battery, onGrid));
        }

        return list;
    }

    private void WriteLog(string? arg)
    {
        int n = 10;
        if (!string.IsNullOrEmpty(arg) && (!int.TryParse(arg, out n) || n < 1))
        {
            WriteLine(T("arc.cmd.badinput", ("hint", "Use a number, for example arc log 10.")));
            return;
        }

        n = Math.Min(n, _log.Count);
        if (n == 0)
        {
            WriteLine(T("arc.log.empty"));
            return;
        }

        var sb = new StringBuilder();
        foreach (var (time, text) in _log.GetRange(_log.Count - n, n))
        {
            sb.Append(time).Append(' ').AppendLine(text);
        }

        WriteLine(sb.ToString().TrimEnd());
    }
}