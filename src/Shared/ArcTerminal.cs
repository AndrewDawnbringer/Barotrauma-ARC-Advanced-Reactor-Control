using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Plugins;
using Barotrauma.Items.Components;
using HarmonyLib;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace ARC;

/// <summary>
/// ARC terminal: SPEC 4.4 wiring, 14.2.1 lamps, 7.3 automatic control, and arc commands.
/// </summary>
public partial class ArcTerminal : Powered, IServerSerializable
{
    // SPEC 9.2: warning / light at 55 C (heat protection starts reducing fission).
    private const float OverheatWarningCelsius = 55f;

    // SPEC 9.6: default low-condition warning.
    private const float LowConditionPercent = 30f;

    // SPEC 10: default per-rod fuel warning, with 2 percentage points of hysteresis.
    private const float FuelWarnPercent = 5f;
    private const float FuelWarnClearPercent = 7f;

    // SPEC 4.4.2: an input is live if a signal from that reactor arrived in the last second.
    private const double InputSignalFreshSeconds = 1.0;

    private static readonly (string TerminalInput, string ReactorOutput)[] SignalWires =
    {
        ("temperature_in", "temperature_out"),
        ("meltdown_warning_in", "meltdown_warning"),
        ("power_value_in", "power_value_out"),
        ("load_value_in", "load_value_out"),
        ("fuel_in", "fuel_out"),
        ("condition_in", "condition_out"),
        ("fuel_percentage_in", "fuel_percentage_left"),
    };

    private static readonly string[] ControlOutputs =
    {
        "shutdown",
        "set_fissionrate",
        "set_turbineoutput",
    };

    private static readonly string[] BrokenReactorRequiredInputs =
    {
        "temperature_in",
        "meltdown_warning_in",
    };

    private readonly Dictionary<Item, Dictionary<int, bool>> _fuelWarnLatched = new();

    // SPEC 4.4: per input pin and per source, when a signal last arrived.
    private readonly ArcSignalRecord _signalRecord = new();
    private float _signalPruneTimer;

    // The official reference assemblies mark Terminal as internal, so the
    // component is reached through Item.Components and reflection (SPEC 6).
    private ItemComponent? _terminal;
    private readonly ArcHistoryCursor _historyCursor = new();
    private int _historySeen;
    // SPEC 6.2 cls: bumped on every clear; clients clear their own view when it changes.
    private int _clsGeneration;
#if CLIENT
    private int _clsSeen = -1;
#endif
    private int _cachedLineWidth;
    private bool _loggedLineWidth;

#if CLIENT
    private readonly HashSet<ushort> _syncedOwnedReactorIds = new();
#endif
#if SERVER
    private bool _syncDirty = true;
    private float _syncTimer;
    private int _lastSyncHash;
#endif

    // Prefab default for vanilla Terminal.TextColor. WriteLine and welcome
    // use this instead of the live property, which ApplyTerminalDisplay
    // used to overwrite.
    internal static readonly Color TerminalLime = new Color(50, 205, 50, 255);

    public ArcTerminal(Item item, ContentXElement element)
        : base(item, element)
    {
        IsActive = true;
    }

    public override void OnItemLoaded()
    {
        base.OnItemLoaded();
        if (_legacyChatOff)
        {
            // 0.0.14 "chat off" kept ARC silent on the radio; since 0.0.15 "radio off" does that.
            _legacyChatOff = false;
            if (_radioOn)
            {
                _radioOn = false;
                DebugLog("Saved \"chat off\" from 0.0.14 migrated to \"radio off\".");
            }
        }
        _terminal = FindTerminalComponent(Item);
        SuppressInGameComponentEditing(Item);
        if (_terminal != null)
        {
            ForceMonospace(_terminal);
            if (string.IsNullOrEmpty(GetTerminalWelcome(_terminal)))
            {
                SetTerminalWelcome(_terminal, "arc.welcome");
            }
        }
        EnsureWelcome();
    }

    /// <summary>
    /// SPEC 4.4: remember which source sent on which input, per pin and per
    /// source, so several reactors can share one input. A logic item in
    /// between sends its own signal (source = that item), so it still breaks
    /// the link.
    /// </summary>
    public override void ReceiveSignal(Signal signal, Connection connection)
    {
        base.ReceiveSignal(signal, connection);
        if (connection != null && !connection.IsOutput && signal.source != null)
        {
            _signalRecord.Record(connection.Name, signal.source, Timing.TotalTime);
        }
    }

    /// <summary>
    /// The terminal item is removed (the sub is unloaded at the end of a round
    /// or of an editor test, or the item is deleted): drop this terminal's
    /// reactor ownership and every dead owner, the signal record, and the
    /// cached console lock overlays, so nothing points at the old items.
    /// </summary>
    protected override void RemoveComponentSpecific()
    {
        base.RemoveComponentSpecific();
        ForgetOwnership();
        _signalRecord.Clear();
#if CLIENT
        ArcPatchReactorUpdateUI.ClearOverlays();
#endif
    }

    public override void Update(float deltaTime, Camera cam)
    {
        base.Update(deltaTime, cam);
        _signalPruneTimer += deltaTime;
        if (_signalPruneTimer >= 5f)
        {
            _signalPruneTimer = 0f;
            _signalRecord.Prune(source => source is Item item && item.Removed, Timing.TotalTime, 10.0);
        }

        if (!IsNetworkClient)
        {
            EnsureWelcome();
            PollTerminalCommands();
            UpdateFeatures(deltaTime);
            UpdateControl(deltaTime);
        }

        ArcHarmony.WarnLockDisabled(this);
        UpdateNetworkSync(deltaTime);
        LogLineWidthIfNeeded();
        UpdateStatusLamps();
    }

    /// <summary>
    /// The client assembly runs the simulation in single player (GameMain.Client is null).
    /// Dedicated-server and listen-server simulation runs in the server assembly.
    /// </summary>
    private static bool IsNetworkClient
    {
        get
        {
#if CLIENT
            return GameMain.Client != null;
#else
            return false;
#endif
        }
    }

    internal static string T(string key, params (string Name, string Value)[] vars)
    {
        LocalizedString text = TextManager.Get(key);
        string value = text.ToString();
        if (string.IsNullOrEmpty(value) || value == key)
        {
            // If the key is missing, ToString may still return the key or empty.
            value = string.IsNullOrEmpty(value) ? key : value;
        }
        foreach ((string name, string replacement) in vars)
        {
            value = value.Replace("{" + name + "}", replacement, StringComparison.Ordinal);
        }
        return value.Replace("\\n", "\n", StringComparison.Ordinal);
    }

    private void PollTerminalCommands()
    {
        try
        {
            PollTerminalCommandsCore();
        }
        catch (System.Exception ex)
        {
            DebugLog("PollTerminalCommands failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private void PollTerminalCommandsCore()
    {
        _terminal ??= FindTerminalComponent(Item);
        if (_terminal == null)
        {
            return;
        }

        IList? history = GetMessageHistory(_terminal);
        if (history == null)
        {
            return;
        }

        // The poll runs every frame. With the history cap raised to 150 the
        // full fingerprint is not free, so skip it while nothing was added:
        // same count and the same first and last line object as at the last
        // RememberHistory (see HistoryUnchanged).
        if (HistoryUnchanged(history))
        {
            return;
        }

        // The Terminal trims messageHistory from the front at its cap (60 in
        // vanilla, 150 for ARC terminals with the cap patch). A raw index of
        // history.Count misses the next command once the cap is reached,
        // because Count stays at the cap and the new line is the last one.
        List<string> current = FingerprintHistory(history);
        int start = _historyCursor.FindNewStart(current);
        int removed = current.Count >= start ? (_historyCursor.SnapshotCount - start) : 0;
        if (removed > 0)
        {
            DebugLog("Terminal history trimmed by " + removed + " line(s); poll cursor adjusted.");
        }

        // Collect the new command lines first. A reply of up to 50 lines can
        // trim the history from the front while we run, which would
        // shift the indexes of any later line if we kept reading live.
        int end = Math.Min(current.Count, history.Count);
        var pending = new List<string>();
        for (int i = start; i < end; i++)
        {
            object? message = history[i];
            if (message == null || IsWelcomeMessage(message))
            {
                continue;
            }

            string text = GetMessageText(message)?.Trim().Trim('\r') ?? "";
            if (text.Length > 0)
            {
                pending.Add(text);
            }
        }

        foreach (string line in pending)
        {
            try
            {
                HandleCommandLine(line, fromRadio: false);
            }
            catch (System.Exception ex)
            {
                DebugLog("HandleCommandLine failed (" + line + "): " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        RememberHistory();
    }

    private void RememberHistory()
    {
        IList? history = _terminal == null ? null : GetMessageHistory(_terminal);
        if (history == null)
        {
            return;
        }

        List<string> current = FingerprintHistory(history);
        _historyCursor.Sync(current);
        _historySeen = current.Count;
        StoreHistoryMarker(history);
    }

    // Cheap change marker for the per-frame poll: the number of lines and the
    // text objects of the first and last line. Every new line changes the
    // last one, and a trim at the cap changes the first one.
    private int _markCount = -1;
    private object? _markFirst;
    private object? _markLast;

    private bool HistoryUnchanged(IList history)
    {
        int count = history.Count;
        if (count != _markCount)
        {
            return false;
        }

        if (count == 0)
        {
            return true;
        }

        return ReferenceEquals(TextOf(history[0]), _markFirst)
            && ReferenceEquals(TextOf(history[count - 1]), _markLast);
    }

    private static string? TextOf(object? message)
    {
        return message == null ? null : GetMessageText(message);
    }

    private void StoreHistoryMarker(IList history)
    {
        int count = history.Count;
        _markCount = count;
        _markFirst = count > 0 ? TextOf(history[0]) : null;
        _markLast = count > 0 ? TextOf(history[count - 1]) : null;
    }

    private static List<string> FingerprintHistory(IList history)
    {
        var list = new List<string>(history.Count);
        for (int i = 0; i < history.Count; i++)
        {
            object? message = history[i];
            if (message == null)
            {
                list.Add("N:");
                continue;
            }

            string flag = IsWelcomeMessage(message) ? "W:" : "M:";
            list.Add(flag + (GetMessageText(message) ?? ""));
        }

        return list;
    }

    private static ItemComponent? FindTerminalComponent(Item item)
    {
        foreach (ItemComponent component in item.Components)
        {
            if (component.GetType().Name == "Terminal")
            {
                return component;
            }
        }
        return null;
    }

    private static readonly FieldInfo? MessageHistoryField = Type.GetType("Barotrauma.Items.Components.Terminal, Barotrauma")
        ?.GetField("messageHistory", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        ?? Type.GetType("Barotrauma.Items.Components.Terminal, DedicatedServer")
            ?.GetField("messageHistory", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    private static IList? GetMessageHistory(ItemComponent terminal)
    {
        return (MessageHistoryField ?? FindHistoryField(terminal))?.GetValue(terminal) as IList;
    }

    private static FieldInfo? FindHistoryField(ItemComponent terminal)
    {
        return terminal.GetType().GetField("messageHistory", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    }

    // The two TerminalMessage fields are looked up once per type, not once
    // per line and frame (the history can hold 150 lines now).
    private static Type? _messageType;
    private static FieldInfo? _textField;
    private static FieldInfo? _welcomeField;

    private static void ResolveMessageFields(Type type)
    {
        if (ReferenceEquals(_messageType, type))
        {
            return;
        }

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        _textField = type.GetField("Text", flags);
        _welcomeField = type.GetField("IsWelcomeMessage", flags);
        _messageType = type;
    }

    private static bool IsWelcomeMessage(object message)
    {
        ResolveMessageFields(message.GetType());
        return _welcomeField != null && _welcomeField.GetValue(message) is true;
    }

    private static string? GetMessageText(object message)
    {
        ResolveMessageFields(message.GetType());
        return _textField?.GetValue(message) as string;
    }

    private static string? GetTerminalWelcome(ItemComponent terminal)
    {
        return terminal.GetType().GetProperty("WelcomeMessage")?.GetValue(terminal) as string;
    }

    private static void SetTerminalWelcome(ItemComponent terminal, string text)
    {
        terminal.GetType().GetProperty("WelcomeMessage")?.SetValue(terminal, text);
    }

    internal static void DebugLog(string message)
    {
        try
        {
            PluginServiceProvider.GetService<IDebugConsole>()
                .NewMessage("[ARC] " + message, Color.Cyan);
        }
        catch
        {
            // Debug output must never break control or plugin load.
        }
    }

    private bool _welcomeEnsured;

    private void EnsureWelcome()
    {
        if (_welcomeEnsured)
        {
            return;
        }

        _terminal ??= FindTerminalComponent(Item);
        if (_terminal == null)
        {
            return;
        }

        ForceMonospace(_terminal);
        string welcome = OneLine(T("arc.welcome"));
        IList? history = GetMessageHistory(_terminal);
        bool inHistory = HistoryHasWelcome(history);
        bool onScreen = WelcomeVisibleOnDisplay(_terminal, welcome);

        if (inHistory)
        {
            // Test Mode can already have drawn a second, non-history copy.
            DedupeWelcomeDisplay(_terminal, welcome);
            RememberHistory();
            _welcomeEnsured = true;
            return;
        }

        if (onScreen)
        {
            // Vanilla TestGameMode called ShowOnDisplay(addToHistory: false),
            // so the line is on the display but not in history. Record it
            // without drawing a second copy.
            AddWelcomeToHistoryOnly(_terminal, welcome);
            DedupeWelcomeDisplay(_terminal, welcome);
            RememberHistory();
            _welcomeEnsured = true;
            DebugLog("Welcome already on display; recorded in history only.");
            return;
        }

        MethodInfo? show = _terminal.GetType().GetMethod(
            "ShowOnDisplay",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (show != null)
        {
            show.Invoke(_terminal, new object[] { welcome, true, TerminalLime, true });
        }
        else
        {
            _terminal.GetType().GetProperty("ShowMessage")?.SetValue(_terminal, welcome);
        }

        DedupeWelcomeDisplay(_terminal, welcome);
        RememberHistory();
        _welcomeEnsured = true;
        DebugLog("Welcome written to terminal history (" + (_historySeen) + " lines). HasPower=" + HasPower + ".");
    }

    private static string OneLine(string text)
    {
        return text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Trim();
    }

    private static bool HistoryHasWelcome(IList? history)
    {
        if (history == null)
        {
            return false;
        }

        foreach (object? message in history)
        {
            if (message != null && IsWelcomeMessage(message))
            {
                return true;
            }
        }

        return false;
    }

    private static bool WelcomeVisibleOnDisplay(ItemComponent terminal, string welcome)
    {
#if CLIENT
        return CountWelcomeGui(terminal, welcome) > 0;
#else
        return false;
#endif
    }

#if CLIENT
    private static int CountWelcomeGui(ItemComponent terminal, string welcome)
    {
        int count = 0;
        string prefix = terminal.GetType().GetProperty("LineStartSymbol")?.GetValue(terminal) as string ?? "";
        object? historyBox = AccessTools.Field(terminal.GetType(), "historyBox")?.GetValue(terminal);
        object? content = historyBox?.GetType().GetProperty("Content")?.GetValue(historyBox);
        if (content is not GUIComponent box)
        {
            return 0;
        }

        foreach (GUIComponent child in box.Children)
        {
            string displayed = child is GUITextBlock block ? (block.Text?.ToString() ?? "") : "";
            if (IsWelcomeText(displayed, welcome, prefix))
            {
                count++;
            }
        }

        return count;
    }
#endif

    private static bool IsWelcomeText(string displayed, string welcome, string prefix)
    {
        string text = displayed.Trim();
        if (text.StartsWith(prefix, StringComparison.Ordinal))
        {
            text = text[prefix.Length..].Trim();
        }

        return text.Equals(welcome, StringComparison.Ordinal);
    }

    private static void DedupeWelcomeDisplay(ItemComponent terminal, string welcome)
    {
#if CLIENT
        string prefix = terminal.GetType().GetProperty("LineStartSymbol")?.GetValue(terminal) as string ?? "";
        object? historyBox = AccessTools.Field(terminal.GetType(), "historyBox")?.GetValue(terminal);
        object? content = historyBox?.GetType().GetProperty("Content")?.GetValue(historyBox);
        if (content is GUIComponent box)
        {
            var extras = new List<GUIComponent>();
            int seen = 0;
            foreach (GUIComponent child in box.Children)
            {
                string displayed = child is GUITextBlock block ? (block.Text?.ToString() ?? "") : "";
                if (IsWelcomeText(displayed, welcome, prefix))
                {
                    seen++;
                    if (seen > 1)
                    {
                        extras.Add(child);
                    }
                }
            }

            foreach (GUIComponent extra in extras)
            {
                box.RemoveChild(extra);
            }
        }
#endif

        IList? history = GetMessageHistory(terminal);
        if (history == null)
        {
            return;
        }

        int kept = 0;
        for (int i = 0; i < history.Count; )
        {
            object? message = history[i];
            if (message != null && IsWelcomeMessage(message))
            {
                kept++;
                if (kept > 1)
                {
                    history.RemoveAt(i);
                    continue;
                }
            }

            i++;
        }
    }

    private static void AddWelcomeToHistoryOnly(ItemComponent terminal, string welcome)
    {
        IList? history = GetMessageHistory(terminal);
        if (history == null)
        {
            return;
        }

        System.Type? msgType = AccessTools.TypeByName("Barotrauma.Items.Components.TerminalMessage")
            ?? terminal.GetType().GetNestedType("TerminalMessage", BindingFlags.Public | BindingFlags.NonPublic);
        // TerminalMessage is a top-level readonly struct in the same namespace.
        if (msgType == null)
        {
            foreach (System.Type type in terminal.GetType().Assembly.GetTypes())
            {
                if (type.Name == "TerminalMessage")
                {
                    msgType = type;
                    break;
                }
            }
        }

        if (msgType == null)
        {
            return;
        }

        object message = Activator.CreateInstance(msgType, welcome, TerminalLime, true)!;
        history.Add(message);
    }

    internal static void SuppressInGameComponentEditing(Item item)
    {
        foreach (ItemComponent component in item.Components)
        {
            string name = component.GetType().Name;
            if (name is "LightComponent" or "Terminal")
            {
                component.AllowInGameEditing = false;
            }
        }

        AccessTools.Field(typeof(Item), "hasInGameEditableProperties")?.SetValue(item, null);
    }

    private static void ForceMonospace(ItemComponent terminal)
    {
        try
        {
            PropertyInfo? prop = terminal.GetType().GetProperty("UseMonospaceFont");
            prop?.SetValue(terminal, true);
        }
        catch
        {
            // Cosmetic only.
        }
    }

    internal const string DefaultLineStartSymbol = "ARC> ";

    private const int ServerLineWidth = 62;

    internal int GetLineStartSymbolLength()
    {
        _terminal ??= FindTerminalComponent(Item);
        if (_terminal != null)
        {
            if (_terminal.GetType().GetProperty("LineStartSymbol")?.GetValue(_terminal) is string prefix && prefix.Length > 0)
            {
                return prefix.Length;
            }
        }

        return DefaultLineStartSymbol.Length;
    }

    internal int GetLineWidth()
    {
        int width = MeasureLineWidth(out string detail);
        if (!_loggedLineWidth || width != _cachedLineWidth)
        {
            DebugLog("Terminal line width: " + width + " characters. " + detail);
            _loggedLineWidth = true;
            _cachedLineWidth = width;
        }

        return width;
    }

    private void LogLineWidthIfNeeded()
    {
#if CLIENT
        if (_loggedLineWidth)
        {
            return;
        }

        _terminal ??= FindTerminalComponent(Item);
        if (_terminal == null)
        {
            return;
        }

        // Measure once the terminal GUI exists so F3 has the value
        // even before the first multi-line output.
        object? historyBox = AccessTools.Field(_terminal.GetType(), "historyBox")?.GetValue(_terminal);
        if (historyBox == null)
        {
            return;
        }

        GetLineWidth();
#endif
    }

    private int MeasureLineWidth(out string detail)
    {
        int prefix = GetLineStartSymbolLength();
        int fallback = Math.Max(1, ArcStatusFormat.MaxLineLength - prefix);
#if CLIENT
        if (TryMeasureTerminalTextArea(out float areaPx, out float glyphPx, out string source))
        {
            int columns = glyphPx > 0.1f ? (int)Math.Floor(areaPx / glyphPx) : 0;
            int width = columns - prefix;
            if (width > ArcStatusFormat.MaxLineLength)
            {
                width = ArcStatusFormat.MaxLineLength;
            }

            if (width < 1)
            {
                width = 1;
            }

            detail = "text area " + areaPx.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                + " px, glyph " + glyphPx.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                + " px, columns " + columns.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " (" + source + "), prefix " + prefix.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " chars, hard cap " + ArcStatusFormat.MaxLineLength.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ".";
            return width;
        }

        detail = "GUI measure unavailable, fallback " + fallback.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " (hard cap " + ArcStatusFormat.MaxLineLength.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " minus prefix " + prefix.ToString(System.Globalization.CultureInfo.InvariantCulture) + ").";
        return fallback;
#else
        // The server has no GUI to measure. A full 195-column line would wrap on
        // every client, so assume the common measured width instead.
        int serverWidth = Math.Min(fallback, ServerLineWidth);
        detail = "server default " + serverWidth.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " (no GUI to measure; hard cap " + ArcStatusFormat.MaxLineLength.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " minus prefix " + prefix.ToString(System.Globalization.CultureInfo.InvariantCulture) + ").";
        return serverWidth;
#endif
    }

#if CLIENT
    private bool TryMeasureTerminalTextArea(out float areaPx, out float glyphPx, out string source)
    {
        areaPx = 0f;
        glyphPx = 0f;
        source = "";
        _terminal ??= FindTerminalComponent(Item);
        if (_terminal == null)
        {
            return false;
        }

        GUIFont font = GUIStyle.MonospacedFont ?? GUIStyle.Font;
        if (font == null)
        {
            return false;
        }

        const string Sample = "0123456789";
        Vector2 measured = font.MeasureString(Sample);
        if (measured.X <= 0.1f)
        {
            return false;
        }

        glyphPx = measured.X / Sample.Length;

        object? historyBox = AccessTools.Field(_terminal.GetType(), "historyBox")?.GetValue(_terminal);
        object? content = historyBox?.GetType().GetProperty("Content")?.GetValue(historyBox);
        if (content is GUIComponent box && box.Rect.Width > 1)
        {
            float width = box.Rect.Width;
            foreach (GUIComponent child in box.Children)
            {
                if (child is GUITextBlock block && block.Rect.Width > 1)
                {
                    float pad = block.Padding.X + block.Padding.Z;
                    width = block.Rect.Width - pad;
                    source = "history line rect";
                    areaPx = width;
                    return areaPx > 1f;
                }
            }

            areaPx = width;
            source = "historyBox.Content";
            return true;
        }

        if (_terminal.GuiFrame != null && _terminal.GuiFrame.Rect.Width > 1)
        {
            areaPx = _terminal.GuiFrame.Rect.Width * 0.9f;
            source = "GuiFrame fallback";
            return true;
        }

        return false;
    }
#endif

    /// <summary>Writes a reply in a tone (warnings yellow, errors red) using the tag mechanism.</summary>
    internal void WriteLine(string text, ArcStatusFormat.Tone tone)
    {
        if (text == null)
        {
            return;
        }

        if (tone == ArcStatusFormat.Tone.Normal)
        {
            WriteLine(text);
            return;
        }

        // One tag pair per line: a tag must not span a line break.
        var lines = new List<string>();
        foreach (string line in SplitReplyLines(text))
        {
            lines.Add(ArcStatusFormat.Colorize(line, tone));
        }

        WriteLine(string.Join("\n", lines));
    }

    /// <summary>
    /// The "[WARNING]" and "[ALERT]" lines (any language) get the warn and
    /// error tone even when the call site did not ask for one.
    /// </summary>
    private static string AutoTone(string line)
    {
        if (line.Length == 0 || line[0] != '[')
        {
            return line;
        }

        if (line.StartsWith(T("arc.tag.warning"), StringComparison.Ordinal))
        {
            return ArcStatusFormat.Colorize(line, ArcStatusFormat.Tone.Warn);
        }

        if (line.StartsWith(T("arc.tag.alert"), StringComparison.Ordinal))
        {
            return ArcStatusFormat.Colorize(line, ArcStatusFormat.Tone.Error);
        }

        return line;
    }

    internal void WriteLine(string text)
    {
        if (text == null)
        {
            return;
        }

        if (_outputCapture != null)
        {
            // Radio replies are chat messages: the chat box renders the same
            // colour tags (RichString), and it wraps long lines itself. Each
            // line must stay within the 200-character message limit.
            foreach (string raw in SplitReplyLines(text))
            {
                foreach (string line in ArcStatusFormat.WrapTagged(AutoTone(raw), MaxReplyLineLength))
                {
                    _outputCapture.Add(ArcStatusFormat.FitRaw(line));
                }
            }
            return;
        }

        // Unpowered replies are required for on/off/help/PIN (4.3). Vanilla
        // Terminal is not Powered and will still ShowOnDisplay without voltage.
        _terminal ??= FindTerminalComponent(Item);
        if (_terminal == null)
        {
            return;
        }

        // Prefer ShowMessage / ShowOnDisplay: SendOutput also emits signal_out
        // and is missing on the dedicated server.
        MethodInfo? show = _terminal.GetType().GetMethod(
            "ShowOnDisplay",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        PropertyInfo? showMessage = _terminal.GetType().GetProperty("ShowMessage");
        // No line may be wider than the measured terminal (it would wrap and
        // break the alignment) or longer than 200 characters with its tags.
        int width = GetLineWidth();
        foreach (string raw in SplitReplyLines(text))
        {
            foreach (string piece in ArcStatusFormat.WrapTagged(AutoTone(raw), width))
            {
                string line = ArcStatusFormat.FitRaw(piece);
                if (show != null)
                {
                    show.Invoke(_terminal, new object[] { line, true, TerminalLime, false });
                }
                else
                {
                    showMessage?.SetValue(_terminal, line);
                }
            }
        }
        RememberHistory();
    }

    private const int MaxReplyLineLength = 200;

    private static IEnumerable<string> SplitReplyLines(string text)
    {
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        foreach (string raw in normalized.Split('\n'))
        {
            string line = raw.TrimEnd();
            if (line.Length == 0)
            {
                // Keep group separators (a blank line) in formatted status / help.
                yield return "";
                continue;
            }

            // Long lines are wrapped on words by the caller (WrapTagged), which
            // keeps the colour tags whole.
            yield return line;
        }
    }
    private void UpdateStatusLamps()
    {
        var wired = GetWiredReactors();

        bool green = false;
        bool red = false;
        bool blue = false;

        if (wired.Count > 0)
        {
            float? gridLoad = null;
            float maxOutputSum = 0f;

            foreach (var reactor in wired)
            {
                bool overheat = reactor.Temperature >= OverheatWarningCelsius;
                bool lowCondition = reactor.Item.ConditionPercentage < LowConditionPercent;
                bool lowFuel = IsLowFuel(reactor);

                if (overheat)
                {
                    red = true;
                }

                if (lowCondition || lowFuel)
                {
                    blue = true;
                }

                if (reactor.PowerOn && !overheat)
                {
                    green = true;
                }

                maxOutputSum += GetReactorMaxOutput(reactor);
                gridLoad ??= GetGridLoad(reactor);
            }

            if (gridLoad is float load && maxOutputSum > 0f && load > maxOutputSum)
            {
                red = true;
            }
        }
        else
        {
            _fuelWarnLatched.Clear();
        }

        SetLamp("lamp_green", green);
        SetLamp("lamp_red", red);
        SetLamp("lamp_blue", blue);
    }

    private List<(Reactor Reactor, List<string> Missing)> GetWiringReport()
    {
        var result = new List<(Reactor, List<string>)>();
        foreach (Item other in Item.ItemList)
        {
            var reactor = other.GetComponent<Reactor>();
            if (reactor == null)
            {
                continue;
            }
            List<string> missing = GetMissingWires(reactor);
            // Only mention reactors that have at least one wire to this terminal,
            // or that are fully wired.
            if (missing.Count == 0 || HasAnyWireTo(reactor))
            {
                result.Add((reactor, missing));
            }
        }
        return result;
    }

    internal List<Reactor> GetWiredReactors()
    {
        var result = new List<Reactor>();
        foreach (Item other in Item.ItemList)
        {
            var reactor = other.GetComponent<Reactor>();
            if (reactor != null && IsWiredTo(reactor))
            {
                result.Add(reactor);
            }
        }
        return result;
    }

    internal bool IsWiredTo(Reactor reactor) => GetMissingWires(reactor).Count == 0;

    private List<string> GetMissingWires(Reactor reactor)
    {
        var missing = new List<string>();
        Item reactorItem = reactor.Item;
        bool broken = reactorItem.ConditionPercentage <= 0f;

        IEnumerable<string> requiredInputs = broken
            ? BrokenReactorRequiredInputs
            : SignalWires.Select(w => w.TerminalInput);

        foreach (string inputName in requiredInputs)
        {
            var input = FindConnection(Item, inputName);
            if (input == null || !IsFreshSignalFrom(input, reactorItem))
            {
                missing.Add(inputName);
            }
        }

        foreach (string outputName in ControlOutputs)
        {
            var output = FindConnection(Item, outputName);
            if (output == null || !OutputReachesReactorInput(output, reactorItem, outputName))
            {
                missing.Add(outputName);
            }
        }

        return missing;
    }

    private bool HasAnyWireTo(Reactor reactor)
    {
        Item reactorItem = reactor.Item;
        foreach (var (inputName, _) in SignalWires)
        {
            var input = FindConnection(Item, inputName);
            if (input != null && IsFreshSignalFrom(input, reactorItem))
            {
                return true;
            }
        }
        foreach (string outputName in ControlOutputs)
        {
            var output = FindConnection(Item, outputName);
            if (output != null && OutputReachesReactorInput(output, reactorItem, outputName))
            {
                return true;
            }
        }
        return false;
    }

    private bool IsFreshSignalFrom(Connection input, Item reactorItem)
    {
        // Per pin and per source (ReceiveSignal), not Connection.LastReceivedSignal:
        // that keeps one signal per pin, so with two reactors on a shared input
        // only the reactor that sent last in the frame was ever seen.
        return _signalRecord.IsFresh(input.Name, reactorItem, Timing.TotalTime, InputSignalFreshSeconds);
    }

    private static bool OutputReachesReactorInput(Connection start, Item reactorItem, string inputName)
    {
        var seen = new HashSet<Connection>();
        var stack = new Stack<Connection>();
        stack.Push(start);

        while (stack.Count > 0)
        {
            Connection current = stack.Pop();
            if (!seen.Add(current))
            {
                continue;
            }

            if (!current.IsOutput && current.Item == reactorItem && current.Name == inputName)
            {
                return true;
            }

            foreach (Wire? wire in current.Wires)
            {
                Connection? other = wire?.OtherConnection(current);
                if (other != null)
                {
                    stack.Push(other);
                }
            }

            if (current.Recipients != null)
            {
                foreach (Connection recipient in current.Recipients)
                {
                    if (recipient != null)
                    {
                        stack.Push(recipient);
                    }
                }
            }
        }

        return false;
    }

    private bool IsLowFuel(Reactor reactor)
    {
        Inventory? inventory = reactor.Item.OwnInventory;
        if (inventory == null)
        {
            return false;
        }

        if (!_fuelWarnLatched.TryGetValue(reactor.Item, out Dictionary<int, bool>? latched))
        {
            latched = new Dictionary<int, bool>();
            _fuelWarnLatched[reactor.Item] = latched;
        }

        bool anyLow = false;
        var seenSlots = new HashSet<int>();

        for (int slot = 0; slot < inventory.Capacity; slot++)
        {
            seenSlots.Add(slot);
            Item? rod = inventory.GetItemAt(slot);
            if (rod == null)
            {
                latched[slot] = false;
                continue;
            }

            float percent = rod.ConditionPercentage;
            latched.TryGetValue(slot, out bool wasLow);
            bool isLow = wasLow
                ? percent < FuelWarnClearPercent
                : percent < FuelWarnPercent;
            latched[slot] = isLow;
            if (isLow)
            {
                anyLow = true;
            }
        }

        foreach (int slot in latched.Keys.ToList())
        {
            if (!seenSlots.Contains(slot))
            {
                latched.Remove(slot);
            }
        }

        return anyLow;
    }

    internal static float? GetGridLoad(Reactor reactor)
    {
        Connection? powerOut = FindConnection(reactor.Item, "power_out");
        if (powerOut?.Grid != null)
        {
            return powerOut.Grid.Load;
        }

        return reactor.Load;
    }

    private void SetLamp(string identifier, bool on)
    {
        foreach (LightComponent light in Item.GetComponents<LightComponent>())
        {
            if (light.Identifier == identifier && light.IsOn != on)
            {
                light.IsOn = on;
            }
        }
    }

    private static Connection? FindConnection(Item item, string name)
    {
        List<Connection>? connections = item.Connections;
        if (connections == null)
        {
            return null;
        }

        foreach (Connection connection in connections)
        {
            if (connection.Name == name)
            {
                return connection;
            }
        }

        return null;
    }

    internal IEnumerable<ushort> OwnedReactorIds()
    {
        foreach (var pair in ReactorOwners)
        {
            if (pair.Value == this)
            {
                yield return pair.Key;
            }
        }
    }

    /// <summary>
    /// SPEC 6.2 cls: clears the visible terminal messages, the same way the
    /// vanilla clear_text input does. On a server the clients follow through
    /// the ARC sync event.
    /// </summary>
    private void ClearScreen()
    {
        _terminal ??= FindTerminalComponent(Item);
        if (_terminal == null)
        {
            return;
        }

        ClearTerminalLocal(_terminal);
        _clsGeneration = (_clsGeneration + 1) & 0xFF;
        DebugLog("Terminal cleared (cls).");
    }

    private void ClearTerminalLocal(ItemComponent terminal)
    {
        GetMessageHistory(terminal)?.Clear();
#if CLIENT
        object? historyBox = AccessTools.Field(terminal.GetType(), "historyBox")?.GetValue(terminal);
        if (historyBox?.GetType().GetProperty("Content")?.GetValue(historyBox) is GUIComponent content)
        {
            content.ClearChildren();
            terminal.GetType()
                .GetMethod("CreateFillerBlock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, System.Type.EmptyTypes, null)
                ?.Invoke(terminal, null);
        }
#endif
        RememberHistory();
    }

    private int CurrentSyncHash()
    {
        int hash = 17;
        hash = hash * 31 + _clsGeneration;
        hash = hash * 31 + (_masterOn ? 1 : 0);
        hash = hash * 31 + (_autoMode ? 1 : 0);
        hash = hash * 31 + (_autoRestart ? 1 : 0);
        hash = hash * 31 + (_protectionLock ? 1 : 0);
        foreach (ushort id in OwnedReactorIds())
        {
            hash = hash * 31 + id;
        }

        return hash;
    }

    private void UpdateNetworkSync(float deltaTime)
    {
#if SERVER
        if (GameMain.Server == null || Item.Removed)
        {
            return;
        }

        int hash = CurrentSyncHash();
        if (hash != _lastSyncHash)
        {
            _lastSyncHash = hash;
            _syncDirty = true;
        }

        _syncTimer += deltaTime;
        if (!_syncDirty && _syncTimer < 2f)
        {
            return;
        }

        _syncDirty = false;
        _syncTimer = 0f;
        try
        {
            Item.CreateServerEvent(this);
        }
        catch (System.Exception ex)
        {
            DebugLog("CreateServerEvent failed: " + ex.GetType().Name + ": " + ex.Message);
        }
#endif
    }

#if SERVER
    public void ServerEventWrite(IWriteMessage msg, Client c, NetEntityEvent.IData? extraData = null)
    {
        msg.WriteBoolean(_masterOn);
        msg.WriteBoolean(_autoMode);
        msg.WriteBoolean(_autoRestart);
        msg.WriteBoolean(_protectionLock);
        ushort[] ids = OwnedReactorIds().Take(16).ToArray();
        msg.WriteByte((byte)ids.Length);
        foreach (ushort id in ids)
        {
            msg.WriteUInt16(id);
        }

        msg.WriteByte((byte)_clsGeneration);
    }
#endif

#if CLIENT
    public void ClientEventRead(IReadMessage msg, float sendingTime)
    {
        _masterOn = msg.ReadBoolean();
        _autoMode = msg.ReadBoolean();
        _autoRestart = msg.ReadBoolean();
        _protectionLock = msg.ReadBoolean();
        _syncedOwnedReactorIds.Clear();
        int n = msg.ReadByte();
        for (int i = 0; i < n; i++)
        {
            _syncedOwnedReactorIds.Add(msg.ReadUInt16());
        }

        int cls = msg.ReadByte();
        if (_clsSeen >= 0 && cls != _clsSeen)
        {
            _terminal ??= FindTerminalComponent(Item);
            if (_terminal != null)
            {
                ClearTerminalLocal(_terminal);
            }
        }

        _clsSeen = cls;
    }
#endif

}
