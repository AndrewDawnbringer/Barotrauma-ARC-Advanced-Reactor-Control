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
    private const int LogCapacity = 50;
    private const int PinLockoutFails = 3;
    private const int PinLockdownFails = 5;
    private const float PinLockoutSeconds = 60f;

    private string _pin = "";
    private bool _lockdown;
    private bool _radioOn = true;
    // 0.0.14 "chat off" (removed in 0.0.15): migrated to "radio off" on load.
    private bool _legacyChatOff;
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
    private readonly HashSet<(ushort Reactor, int Slot)> _fuelWarnedSlots = new();
    private readonly ArcAlertLimiter _alertLimiter = new();
#if CLIENT
    private float _flickerTimer;
    private bool _flickerDark;
#endif
    private bool _wasBroken;
    private bool _pinPrompted;
#if CLIENT
    private bool _textColorRestored;
#endif

    internal bool RadioEnabled => _radioOn;
    // SPEC 15: saved with the submarine / campaign. Not encrypted (including the PIN).
    [Serialize(false, IsPropertySaveable.Yes)]
    public bool SavedMasterOn { get => _masterOn; set => _masterOn = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedAutoMode { get => _autoMode; set => _autoMode = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedHeatProtection { get => _heatProtectionOn; set => _heatProtectionOn = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedAutoRestart { get => _autoRestart; set => _autoRestart = value; }

    [Serialize(0f, IsPropertySaveable.Yes)]
    public float SavedLimitKw { get => _outputLimitKw ?? 0f; set => _outputLimitKw = value > 0f ? value : null; }

    [Serialize("", IsPropertySaveable.Yes)]
    public string SavedPin { get => _pin; set => _pin = value ?? ""; }

    [Serialize(false, IsPropertySaveable.Yes)]
    public bool SavedLockdown { get => _lockdown; set => _lockdown = value; }

    [Serialize(true, IsPropertySaveable.Yes)]
    public bool SavedRadio { get => _radioOn; set => _radioOn = value; }

    // Read from 0.0.14 saves only (never saved again); see OnItemLoaded.
    [Serialize(true, IsPropertySaveable.No)]
    public bool SavedChat { get => !_legacyChatOff; set => _legacyChatOff = !value; }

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


    internal static ArcTerminal? FindConsoleOwner(Reactor reactor)
    {
        if (ReactorOwners.TryGetValue(reactor.Item.ID, out ArcTerminal? owner) && IsLiveTerminal(owner))
        {
            return owner;
        }

        foreach (Item item in Item.ItemList)
        {
            foreach (ItemComponent component in item.Components)
            {
                if (component is ArcTerminal terminal && (terminal.IsOwnedByThis(reactor) || terminal.IsWiredTo(reactor)))
                {
                    return terminal;
                }
            }
        }

        return null;
    }

    internal string OverlayStateLine()
    {
        string temp = TargetTemperature.ToString("0", CultureInfo.InvariantCulture);
        return T("arc.console.overlay.state", ("temp", temp));
    }

    internal static bool IsReactorConsoleLocked(Reactor reactor)
    {
        if (ReactorOwners.TryGetValue(reactor.Item.ID, out ArcTerminal? owner))
        {
            if (IsLiveTerminal(owner))
            {
                return owner.ShouldLockConsole(reactor);
            }

            // A dead owner (an item from an earlier editor test or round):
            // drop it and fall back to the scan below.
            ReactorOwners.Remove(reactor.Item.ID);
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
        // Lock exists only in ARC auto mode while the master switch is on.
        // off always releases it. Manual never locks, even if the terminal
        // is unpowered or broken. Protections still apply in manual (7.5).
        if (ArcHarmony.LockDisabled)
        {
            return false;
        }

        if (!_masterOn || !_autoMode)
        {
            return false;
        }

        if (IsOwnedByThis(reactor))
        {
            return true;
        }

#if CLIENT
        if (GameMain.Client != null && _syncedOwnedReactorIds.Contains(reactor.Item.ID))
        {
            return true;
        }
#endif
        return false;
    }

    internal static void NotifyEmergencyShutdown(Reactor reactor)
    {
        if (ReactorOwners.TryGetValue(reactor.Item.ID, out ArcTerminal? owner) && owner._masterOn)
        {
            owner._protectionLock = true;
            owner.LogEvent(T("arc.log.emergency", ("n", owner.DisplayIndex(reactor).ToString(CultureInfo.InvariantCulture))));
            owner.Alert(T("arc.cmd.emergency"));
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

        if (_outputCapture != null)
        {
            // A radio entry: nothing on the terminal screen (SPEC 6.3.7).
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

        // Radio: the "arc" prefix is mandatory so ordinary chat is not a command.
        bool looksLikeCommand = trimmed.StartsWith("arc", StringComparison.OrdinalIgnoreCase)
            && (trimmed.Length == 3 || char.IsWhiteSpace(trimmed[3]));
        bool looksLikePin = trimmed.Length <= 4 && trimmed.All(char.IsDigit);
        if (!looksLikeCommand && !looksLikePin)
        {
            return false;
        }

        // "arc pin 1234" is a PIN entry too (SPEC 6.3.7): it may reach a
        // terminal in lockdown, the same as the digits alone.
        string[] words = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool pinCommand = looksLikeCommand && words.Length == 3
            && ArcCommandWords.Fold(words[1]) == "pin" && IsPinDigits(words[2]);

        ArcTerminal? target = FindRadioTarget(sender, radio, looksLikePin || pinCommand);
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
                // "arc pin <digits>" is checked; any other command gets the prompt.
                var pending = new List<string>();
                target.WithCapturedOutput(pending, () => target.HandleCommandLine(trimmed, fromRadio: true, sender));
                reply = string.Join("\n", pending);
                return true;
            }

            return false;
        }

        if (!looksLikeCommand)
        {
            return false;
        }

        var lines = new List<string>();
        target.WithCapturedOutput(lines, () => target.HandleCommandLine(trimmed, fromRadio: true, sender));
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
        if (character == null)
        {
            DebugLog("Captain check failed: no character (selection was not found).");
            return false;
        }

        bool jobCaptain = IsCaptainJob(character);
        bool cardCaptain = HoldsCaptainCard(character, out string cardDetail);
        if (jobCaptain || cardCaptain)
        {
            DebugLog("Captain check passed for " + character.Name + " job=" + JobIdOf(character) + " card=" + cardDetail + ".");
            return true;
        }

        // Editor test mode often has no job and an untagged ID card. If the
        // controlled character is holding any ID card, treat them as captain.
        if (IsEditorTestMode() && IsLocallyControlled(character) && HoldsAnyIdCard(character))
        {
            DebugLog("Captain check passed in editor test mode for " + character.Name + " (controlled, holding an ID card).");
            return true;
        }

        DebugLog("Captain check failed for " + character.Name + " job=" + JobIdOf(character) + " card=" + cardDetail + " test=" + IsEditorTestMode() + ".");
        return false;
    }

    private static bool IsCaptainJob(Character character)
    {
        try
        {
            if (character.JobIdentifier == new Identifier("captain"))
            {
                return true;
            }

            if (character.HasJob(new Identifier("captain")))
            {
                return true;
            }
        }
        catch
        {
            // Job APIs may be empty in editor test mode.
        }

        return string.Equals(JobIdOf(character), "captain", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HoldsCaptainCard(Character character, out string detail)
    {
        detail = "none";
        foreach (Item item in EnumerateInventory(character))
        {
            var card = item.GetComponent<IdCard>();
            if (card != null)
            {
                string ownerJob = OwnerJobIdOf(card);
                detail = "idcard job=" + ownerJob + " tags=" + ItemTagsOf(item);
                if (string.Equals(ownerJob, "captain", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (SetContainsCaptain(card.OwnerTagSet) || TagsContainCaptain(card.OwnerTags))
                {
                    return true;
                }
            }

            if (item.HasTag(new Identifier("id_captain")) || item.HasTag(new Identifier("jobid:captain")))
            {
                detail = "tags=" + ItemTagsOf(item);
                return true;
            }

            if (TagsContainCaptain(ItemTagsOf(item)))
            {
                detail = "tags=" + ItemTagsOf(item);
                return true;
            }
        }

        return false;
    }

    private static bool HoldsAnyIdCard(Character character)
    {
        foreach (Item item in EnumerateInventory(character))
        {
            if (item.GetComponent<IdCard>() != null || item.HasTag(new Identifier("identitycard")))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsEditorTestMode()
    {
        return GameMain.GameSession?.GameMode?.GetType().Name == "TestGameMode";
    }

    private static bool IsLocallyControlled(Character character)
    {
#if CLIENT
        return Character.Controlled == character;
#else
        return false;
#endif
    }

    private static string JobIdOf(Character character)
    {
        try
        {
            return character.JobIdentifier.ToString();
        }
        catch
        {
            return "";
        }
    }

    private static string OwnerJobIdOf(IdCard card)
    {
        try
        {
            object? id = card.OwnerJobId;
            if (id != null && !string.IsNullOrWhiteSpace(id.ToString()))
            {
                return id.ToString()!;
            }
        }
        catch
        {
        }

        try
        {
            if (card.OwnerJob != null)
            {
                return card.OwnerJob.Identifier.ToString();
            }
        }
        catch
        {
        }

        return "";
    }

    private static string ItemTagsOf(Item item)
    {
        try
        {
            return item.Tags?.ToString() ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static bool SetContainsCaptain(System.Collections.IEnumerable? tags)
    {
        if (tags == null)
        {
            return false;
        }

        foreach (object tag in tags)
        {
            if (TagsContainCaptain(tag?.ToString() ?? ""))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TagsContainCaptain(string? tags)
    {
        if (string.IsNullOrEmpty(tags))
        {
            return false;
        }

        string t = tags.ToLowerInvariant();
        return t.Contains("id_captain", StringComparison.Ordinal)
            || t.Contains("jobid:captain", StringComparison.Ordinal);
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

        // Vanilla Terminal is not Powered and has no HasPower/voltage gate
        // on input or display. Do not write into serialized Terminal.TextColor
        // (0.0.7 unpowered olive and transparent flicker dirtied it). Flicker
        // and a broken terminal only hide the history/input.
        bool dark = broken || _flickerDark;
        SetTerminalReadonly(terminal, broken);

        FieldInfo? historyField = AccessToolsField(terminal, "historyBox");
        FieldInfo? inputField = AccessToolsField(terminal, "inputBox");
        if (historyField?.GetValue(terminal) is GUIComponent history)
        {
            history.Visible = !dark;
        }

        if (inputField?.GetValue(terminal) is GUIComponent input)
        {
            input.Visible = !broken;
        }

        RestoreDirtiedTextColor(terminal);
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

    private void RestoreDirtiedTextColor(ItemComponent terminal)
    {
        if (_textColorRestored)
        {
            return;
        }

        _textColorRestored = true;
        PropertyInfo? textColor = terminal.GetType().GetProperty("TextColor");
        if (textColor?.GetValue(terminal) is not Color current)
        {
            return;
        }

        // Values ApplyTerminalDisplay used to write (0.0.7 / 0.0.8).
        bool dirtied = current.A == 0
            || (current.R == 160 && current.G == 180 && current.B == 120);
        if (dirtied)
        {
            textColor.SetValue(terminal, ArcTerminal.TerminalLime);
        }
    }
#endif

    private void UpdateFeatures(float deltaTime)
    {
        if (_pinLockoutTimer > 0f)
        {
            _pinLockoutTimer = Math.Max(0f, _pinLockoutTimer - deltaTime);
        }

        bool broken = Item.ConditionPercentage <= 0f;
        if (_wasBroken && !broken && SupplyPresent)
        {
            // SPEC 4.8.2: a screwdriver repair restores control; no extra restart.
            _protectionLock = false;
            _warnedBroken = false;
            WriteLine(T("arc.cond.repaired"));
        }

        if (broken && SupplyPresent && !_warnedBroken)
        {
            // Announced from ColdShutdown; keep the flag consistent.
        }

        _wasBroken = broken;

        if (!string.IsNullOrEmpty(_pin) && !_pinPrompted && !broken)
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
            if (IsSelectingThis(character))
            {
                return character;
            }
        }
#if CLIENT
        if (Character.Controlled != null && IsSelectingThis(Character.Controlled))
        {
            return Character.Controlled;
        }

        // Fallback in editor test mode / single player: the typist is the controlled character.
        if (Character.Controlled != null)
        {
            return Character.Controlled;
        }
#endif
        return null;
    }

    private bool IsSelectingThis(Character character)
    {
        if (character.SelectedItem == Item || character.SelectedSecondaryItem == Item)
        {
            return true;
        }

        try
        {
            MethodInfo? method = character.GetType().GetMethod("IsAnySelectedItem", BindingFlags.Instance | BindingFlags.Public);
            if (method != null && method.Invoke(character, new object[] { Item }) is true)
            {
                return true;
            }
        }
        catch
        {
        }

        return false;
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

            if (reactor.Item.ConditionPercentage >= _condWarnPercent + 2f)
            {
                // Re-arm after a repair (2 points of hysteresis).
                _onceKeys.Remove("cond" + reactor.Item.ID);
            }
            else if (reactor.Item.ConditionPercentage < _condWarnPercent)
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
                var key = (reactor.Item.ID, slot);
                if (rod == null)
                {
                    // An empty slot is a layout, not an event: terminal only, no radio alert.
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
                        Alert(percent <= 0f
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

    /// <summary>
    /// True while ARC sends one of its own radio alerts, so ARC's radio
    /// command handlers let it through untouched.
    /// </summary>
    internal static bool SendingAlert { get; private set; }

    /// <summary>
    /// An important event (SPEC 14.2): written to the terminal, and sent once
    /// on the radio when "radio" is on (since 0.0.15 the only switch).
    /// Every call site raises it once per event and re-arms when it clears.
    /// </summary>
    private void Alert(string text, string? key = null)
    {
        // SPEC 14.2: at most one per key every 30 s on the terminal and every
        // 60 s on the radio, on top of each call site's own once-per-event latch.
        string k = key ?? text;
        double now = Timing.TotalTime;
        if (_alertLimiter.Allow("terminal", k, now, ArcAlertLimiter.TerminalSeconds))
        {
            WriteLine(text);
        }

        if (_radioOn && _outputCapture == null && _alertLimiter.Allow("radio", k, now, ArcAlertLimiter.RadioSeconds))
        {
            SendRadioAlert(text);
        }
    }

    /// <summary>
    /// Sends the alert as a radio message from the ARC terminal to everyone
    /// whose character carries a working radio within its range of the
    /// terminal. Vanilla radio chat needs a sending character with a radio,
    /// so each listener gets it as a direct message of the radio type.
    /// </summary>
    private void SendRadioAlert(string text)
    {
        string message = ArcStatusFormat.FitRaw(AutoTone(text.Replace("\n", " ", StringComparison.Ordinal)));
        string sender = T("entityname.arc_terminal");
        SendingAlert = true;
        try
        {
#if SERVER
            if (GameMain.Server != null)
            {
                foreach (Client client in GameMain.Server.ConnectedClients)
                {
                    if (CanHearAlert(client.Character))
                    {
                        GameMain.Server.SendDirectChatMessage(
                            ChatMessage.Create(sender, message, ChatMessageType.Radio, null),
                            client);
                    }
                }
            }
#else
            if (GameMain.Client == null && GameMain.GameSession?.CrewManager != null && CanHearAlert(Character.Controlled))
            {
                GameMain.GameSession.CrewManager.AddSinglePlayerChatMessage(sender, message, ChatMessageType.Radio, null);
            }
#endif
        }
        catch (Exception ex)
        {
            DebugLog("Radio alert failed: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            SendingAlert = false;
        }
    }

    private bool CanHearAlert(Character? character)
    {
        if (character == null || character.IsDead || character.Removed)
        {
            return false;
        }

        if (!ChatMessage.CanUseRadio(character, out WifiComponent? radio) || radio == null)
        {
            return false;
        }

        return Vector2.Distance(radio.Item.WorldPosition, Item.WorldPosition) <= radio.Range;
    }

    private readonly HashSet<string> _onceKeys = new();

    private void WriteOnce(string key, string text)
    {
        if (_onceKeys.Add(key))
        {
            Alert(text);
        }
    }

    private void UpdateOverload(float deltaTime)
    {
        var wired = GetWiredReactors();
        if (wired.Count == 0)
        {
            _power.ResetOverload();
            return;
        }

        // SPEC 9.7: against what is actually delivered, not rated outputs.
        GridInfo? grid = FindConnection(wired[0].Item, "power_out")?.Grid;
        float load = grid?.Load ?? (GetGridLoad(wired[0]) ?? 0f);
        float delivered = grid?.Power ?? 0f;
        float reactors = 0f;
        foreach (Reactor reactor in wired)
        {
            if (!reactor.PowerOn || reactor.Item.ConditionPercentage <= 0f || !HasUsableFuel(reactor))
            {
                continue;
            }

            float max = Math.Max(0f, GetReactorMaxOutput(reactor));
            reactors += _autoMode ? max * TurbineCeiling(reactor.AvailableFuel) / 100f : max;
        }

        if (_autoMode && _outputLimitKw is float cap && cap >= 0f)
        {
            reactors = Math.Min(reactors, cap);
        }

        float capacity = reactors;
        foreach (var (battery, onGrid) in GetBatteries(wired))
        {
            if (onGrid && !battery.OutputDisabled)
            {
                capacity += Math.Max(0f, battery.CurrPowerOutput);
            }
        }

        _powerEvents.Clear();
        _power.UpdateOverload(deltaTime, _overloadOn, load, delivered, capacity, _powerEvents);
        foreach (ArcPowerMonitor.PowerEvent ev in _powerEvents)
        {
            if (ev == ArcPowerMonitor.PowerEvent.OverloadStarted)
            {
                string msg = T("arc.warn.overload");
                Alert(msg, "overload");
                LogEvent(msg, "overload");
                DebugLog(msg + " load " + load.ToString("0", CultureInfo.InvariantCulture)
                    + " kW, delivered " + delivered.ToString("0", CultureInfo.InvariantCulture)
                    + " kW, capacity " + capacity.ToString("0", CultureInfo.InvariantCulture) + " kW");
            }
            else if (ev == ArcPowerMonitor.PowerEvent.OverloadCleared)
            {
                string msg = T("arc.warn.overload.over");
                Alert(msg, "overload.over");
                LogEvent(msg, "overload.over");
                DebugLog(msg);
            }
        }
    }

    private static string GameTimeStamp()
    {
        double seconds = Timing.TotalTime;
        if (GameMain.GameSession != null)
        {
            seconds = GameMain.GameSession.RoundDuration;
        }

        int t = Math.Max(0, (int)Math.Floor(seconds));
        int h = t / 3600;
        int m = (t % 3600) / 60;
        int s = t % 60;
        return h > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", h, m, s)
            : string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", m, s);
    }

    private void LogEvent(string text, string? rateKey = null)
    {
        // Event-driven entries carry a key and are limited to one per 30 s
        // (SPEC 14.3); command and PIN entries are always logged.
        if (rateKey != null && !_alertLimiter.Allow("log", rateKey, Timing.TotalTime, ArcAlertLimiter.LogSeconds))
        {
            return;
        }

        string time = GameTimeStamp();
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
            WriteLine(T("arc.cmd.badinput", ("hint", "Use a number, for example log 10.")), ArcStatusFormat.Tone.Error);
            return;
        }

        n = Math.Min(n, _log.Count);
        n = Math.Min(n, LogCapacity);
        if (n == 0)
        {
            WriteLine(T("arc.log.empty"));
            return;
        }

        Layout lay = CurrentLayout();
        WriteOutput("log", ArcOutput.BuildLog(_log.GetRange(_log.Count - n, n), lay, T), lay);
    }
}