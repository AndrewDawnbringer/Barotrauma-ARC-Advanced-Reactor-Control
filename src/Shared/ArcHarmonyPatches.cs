using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using HarmonyLib;
#if CLIENT
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace ARC;

/// <summary>
/// Every Harmony patch used by ARC lives in this file. The patches hook
/// game internals (reactor console, terminal display, radio chat, and bots)
/// and must be rechecked after every game update (SPEC 3, 8.4, 19.1).
/// At runtime the plugin uses the 0Harmony.dll that ships with the game
/// (HarmonyX). A copy is not included in the mod.
/// </summary>
internal static class ArcHarmony
{
    internal const string HarmonyId = "com.andrewdawnbringer.arc";

    private static Harmony? _harmony;
    internal static bool LockDisabled { get; private set; }
    internal static string FailedPatchNames { get; private set; } = "";
    private static bool _lockDisabledWarned;

    internal static void Patch()
    {
        if (_harmony != null)
        {
            return;
        }

        _harmony = new Harmony(HarmonyId);
        foreach (System.Type type in typeof(ArcHarmony).Assembly.GetExportedTypes().Concat(typeof(ArcHarmony).Assembly.GetTypes()).Distinct())
        {
            if (!type.Name.StartsWith("ArcPatch", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                _harmony.CreateClassProcessor(type).Patch();
                ArcTerminal.DebugLog("PATCH OK  " + type.Name);
            }
            catch (System.Exception ex)
            {
                LockDisabled = true;
                FailedPatchNames = string.IsNullOrEmpty(FailedPatchNames)
                    ? type.Name
                    : FailedPatchNames + ", " + type.Name;
                ArcTerminal.DebugLog("PATCH FAILED  " + type.Name + ": " + ex.GetType().Name + ": " + ex.Message);
                ArcTerminal.DebugLog("ARC compatibility: patch " + type.Name + " failed, lock disabled");
            }
        }

        // The history cap is separate from the lock: if it cannot be applied
        // the terminal simply keeps the vanilla 60 lines.
        ArcTerminalCapPatch.Install(_harmony);
    }

    internal static void WarnLockDisabled(ArcTerminal terminal)
    {
        if (!LockDisabled || _lockDisabledWarned || terminal == null)
        {
            return;
        }

        _lockDisabledWarned = true;
        string msg = ArcTerminal.T("arc.warn.patchfailed", ("patch", FailedPatchNames));
        terminal.WriteLine(msg);
        ArcTerminal.DebugLog(msg);
    }

    internal static void Unpatch()
    {
        _harmony?.UnpatchSelf();
        _harmony = null;
        ArcHistoryLimit.SetActive(false);
    }

    internal static ArcTerminal? FindArc(Item? item)
    {
        if (item == null)
        {
            return null;
        }

        foreach (ItemComponent component in item.Components)
        {
            if (component is ArcTerminal terminal)
            {
                return terminal;
            }
        }

        return null;
    }

    internal static IEnumerable<ArcTerminal> AllTerminals()
    {
        foreach (Item item in Item.ItemList)
        {
            ArcTerminal? terminal = FindArc(item);
            if (terminal != null)
            {
                yield return terminal;
            }
        }
    }
}

#if SERVER
/// <summary>
/// SPEC 8.2: save, run the original ServerEventRead (never skip it — the
/// message must be fully consumed), then restore the locked state.
/// PowerOn going from on to off is kept as the emergency shutdown (8.3).
/// </summary>
[HarmonyPatch(typeof(Reactor), nameof(Reactor.ServerEventRead))]
internal static class ArcPatchReactorServerEventRead
{
    private static readonly FieldInfo? TemperatureBoostField =
        AccessTools.Field(typeof(Reactor), "temperatureBoost");

    private static readonly FieldInfo? BlameOnBrokenField =
        AccessTools.Field(typeof(Reactor), "blameOnBroken");

    private static readonly FieldInfo? UnsentChangesField =
        AccessTools.Field(typeof(ReactorBase), "unsentChanges")
        ?? AccessTools.Field(typeof(Reactor), "unsentChanges");

    private static void Prefix(Reactor __instance, out object? __state)
    {
        if (!__instance.ShouldLockConsole())
        {
            __state = null;
            return;
        }

        __state = new object?[]
        {
            __instance.AutoTemp,
            __instance.PowerOn,
            __instance.TargetFissionRate,
            __instance.TargetTurbineOutput,
            TemperatureBoostField?.GetValue(__instance),
            __instance.LastUser,
            BlameOnBrokenField?.GetValue(__instance),
        };
    }

    private static void Postfix(Reactor __instance, object? __state)
    {
        if (__state is not object?[] saved)
        {
            return;
        }

        bool wasPowerOn = saved[1] is true;
        bool emergency = wasPowerOn && !__instance.PowerOn;

        __instance.AutoTemp = saved[0] is true;
        __instance.TargetFissionRate = saved[2] is float fission ? fission : __instance.TargetFissionRate;
        __instance.TargetTurbineOutput = saved[3] is float turbine ? turbine : __instance.TargetTurbineOutput;
        if (TemperatureBoostField != null && saved[4] != null)
        {
            TemperatureBoostField.SetValue(__instance, saved[4]);
        }

        if (saved[5] is Character lastUser)
        {
            AccessTools.PropertySetter(typeof(ReactorBase), "LastUser")
                ?.Invoke(__instance, new object[] { lastUser });
        }
        else
        {
            AccessTools.PropertySetter(typeof(ReactorBase), "LastUser")
                ?.Invoke(__instance, new object?[] { null });
        }

        if (BlameOnBrokenField != null)
        {
            BlameOnBrokenField.SetValue(__instance, saved[6]);
        }

        if (emergency)
        {
            __instance.PowerOn = false;
            ArcTerminal.NotifyEmergencyShutdown(__instance);
        }
        else
        {
            __instance.PowerOn = wasPowerOn;
        }

        UnsentChangesField?.SetValue(__instance, true);
    }
}

/// <summary>
/// SPEC 5.3 / 6.1: intercept a PIN entry on the terminal so the digits are
/// not logged or stored in the message history. The message is still read
/// from the network stream.
/// </summary>
[HarmonyPatch]
internal static class ArcPatchTerminalServerEventRead
{
    private static MethodBase? TargetMethod()
    {
        System.Type? type = AccessTools.TypeByName("Barotrauma.Items.Components.Terminal");
        return type == null ? null : AccessTools.Method(type, "ServerEventRead");
    }

    private static bool Prefix(ItemComponent __instance, IReadMessage msg, Client c)
    {
        ArcTerminal? arc = ArcHarmony.FindArc(__instance.Item);
        if (arc == null || !arc.IsPinPending(c.Character))
        {
            return true;
        }

        string text = msg.ReadString();
        arc.HandlePinEntry(c.Character, text);
        return false;
    }
}

/// <summary>
/// SPEC 6.3: intercept radio chat on the server, swallow ARC commands and
/// PIN digits, and reply only to the sender.
/// </summary>
[HarmonyPatch(typeof(GameServer), nameof(GameServer.SendChatMessage))]
internal static class ArcPatchServerRadio
{
    private static bool Prefix(
        string message,
        ChatMessageType? type,
        Client senderClient,
        Character senderCharacter)
    {
        if (type != ChatMessageType.Radio || ArcTerminal.SendingAlert)
        {
            return true;
        }

        Character? sender = senderCharacter ?? senderClient?.Character;
        if (sender == null || !ArcTerminal.TryHandleRadio(sender, message, out string reply))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(reply) && senderClient != null && GameMain.Server != null)
        {
            // One compact message (split only above the 200-character chat limit).
            foreach (string part in ArcStatusFormat.PackMessages(reply.Split('\n'), ArcStatusFormat.MaxLineLength))
            {
                GameMain.Server.SendDirectChatMessage(part, senderClient, ChatMessageType.Default);
            }
        }

        return false;
    }
}
#endif

#if CLIENT
/// <summary>
/// SPEC 8.2: draw a lock overlay on the reactor console while ARC is in
/// automatic control, show the automatic lever and lamp for appearance,
/// and cover the whole console, including the POWER button (8.3); the "off"
/// terminal command releases the lock.
/// The fuel-rod inventory stays uncovered so rods can be reloaded.
/// </summary>
[HarmonyPatch(typeof(Reactor), "UpdateUIElementStates")]
internal static class ArcPatchReactorUpdateUI
{
    private static readonly FieldInfo? BoostUpField = AccessTools.Field(typeof(Reactor), "temperatureBoostUpButton");
    private static readonly FieldInfo? BoostDownField = AccessTools.Field(typeof(Reactor), "temperatureBoostDownButton");
    // Keyed by the Reactor object, not its item ID: an editor test and the
    // return to the editor load new items with the same IDs, and an ID-keyed
    // overlay stayed on the old, no longer drawn reactor window (0.0.13 bug).
    private static readonly ConditionalWeakTable<Reactor, GUICustomComponent> Overlays = new();
    private static readonly FieldInfo? AutoTempLightField = AccessTools.Field(typeof(Reactor), "autoTempLight");
    private static readonly FieldInfo? InventoryWindowField = AccessTools.Field(typeof(Reactor), "inventoryWindow");
    private static readonly Color OverlayColor = new Color(88, 90, 96, 105);
    // Saturated but slightly softened red (#E04040) so the title reads on the dark plaque.
    private static readonly Color OverlayTitleColor = new Color(0xE0, 0x40, 0x40);
    private static readonly Color OverlayTitleOutline = new Color(0, 0, 0, 200);
    private static readonly Color OverlayStateColor = new Color(210, 186, 150, 200);
    private static readonly Color OverlayPlaqueFill = new Color(18, 14, 16, 210);
    private static readonly Color OverlayPlaqueBorder = new Color(210, 190, 160, 180);
    private static readonly PropertyInfo? InfographicVisibleProp = typeof(Reactor).GetProperty(
        "IsInfographicVisible",
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? InfographicField = typeof(Reactor).GetField(
        "infographic",
        BindingFlags.Instance | BindingFlags.NonPublic);

    internal static void ApplyConsoleVisuals(Reactor reactor)
    {
        bool locked = reactor.ShouldLockConsole();
        // Keep the vanilla controls unusable as a backstop. Do not tint them:
        // the sliders and AutoTemp lever already look grey when AutoTemp is off,
        // so greying showed nothing. The overlay is the visible lock.
        SetEnabled(reactor.FissionRateScrollBar, !locked);
        SetEnabled(reactor.TurbineOutputScrollBar, !locked);
        SetEnabled(reactor.AutoTempSwitch, !locked);
        SetEnabled(BoostUpField?.GetValue(reactor) as GUIComponent, !locked);
        SetEnabled(BoostDownField?.GetValue(reactor) as GUIComponent, !locked);
        if (locked)
        {
            TryShowAutoLever(reactor);
        }

        SetAutoTempLamp(reactor, locked);
        UpdateLockOverlay(reactor, locked);
    }

    private static void SetEnabled(GUIComponent? component, bool enabled)
    {
        if (component != null)
        {
            component.Enabled = enabled;
        }
    }

    private static void SetAutoTempLamp(Reactor reactor, bool locked)
    {
        if (AutoTempLightField?.GetValue(reactor) is not GUITickBox lamp)
        {
            return;
        }

        // Cosmetic only: the vanilla lamp is Selected = AutoTemp && PowerOn,
        // but ARC turns AutoTemp off so it can write setpoints. Light it
        // while ARC is in automatic control; otherwise leave the vanilla value
        // already set this frame by UpdateUIElementStates.
        if (locked)
        {
            lamp.Selected = true;
        }
    }

    private static void TryShowAutoLever(Reactor reactor)
    {
        GUIButton? lever = reactor.AutoTempSwitch;
        if (lever == null)
        {
            return;
        }

        try
        {
            PropertyInfo? selected = lever.GetType().GetProperty("Selected", BindingFlags.Instance | BindingFlags.Public);
            selected?.SetValue(lever, true);
        }
        catch
        {
            // Cosmetic only; the lock still holds if the lever has no Selected property.
        }
    }

    private static void UpdateLockOverlay(Reactor reactor, bool locked)
    {
        GUIComponent? frame = reactor.GuiFrame;
        if (frame == null)
        {
            return;
        }

        GUICustomComponent? overlay = Overlays.TryGetValue(reactor, out GUICustomComponent? cached) ? cached : null;
        if (overlay == null
            || overlay.RectTransform.Parent != frame.RectTransform
            || !ReferenceEquals(overlay.UserData, reactor))
        {
            string reason = overlay == null ? "new reactor" : "the reactor window was rebuilt";
            if (overlay != null)
            {
                // Detach the stale overlay so it does not keep the old window alive.
                overlay.RectTransform.Parent = null;
                Overlays.Remove(reactor);
            }

            overlay = new GUICustomComponent(
                new RectTransform(Vector2.One, frame.RectTransform, Anchor.TopLeft, Pivot.TopLeft),
                onDraw: DrawLockOverlay,
                onUpdate: null)
            {
                CanBeFocused = false,
                IgnoreLayoutGroups = true,
                HoverCursor = CursorState.Default,
                UserData = reactor,
                Visible = false
            };
            Overlays.Add(reactor, overlay);
            ArcTerminal.DebugLog("Console lock overlay built for reactor " + reactor.Item.ID + " (" + reason + ").");
        }

        // Vanilla help layer: Reactor.IsInfographicVisible / private field
        // `infographic`. Tooltips and the "Close info" button sit outside the
        // GuiFrame; unioning those children would enlarge and cover the help UI.
        bool helpOpen = IsReactorHelpOpen(reactor);
        bool show = locked && !helpOpen;
        if (show && !overlay.Visible && locked)
        {
            ArcTerminal.DebugLog("Console lock overlay shown on reactor " + reactor.Item.ID + " (auto mode).");
        }

        overlay.Visible = show;
        if (!locked || helpOpen)
        {
            overlay.CanBeFocused = false;
            return;
        }

        GUIComponent? inventory = InventoryWindowField?.GetValue(reactor) as GUIComponent;
        Rectangle cover = ComputeCoverRect(reactor, frame, inventory);
        FitOverlayRect(overlay, frame, cover);

        Point mouse = new Point((int)PlayerInput.MousePosition.X, (int)PlayerInput.MousePosition.Y);
        bool overPassThrough = (inventory != null && inventory.Rect.Contains(mouse))
            || OverlayHoles(reactor, frame).Exists(hole => hole.Contains(mouse));
        overlay.CanBeFocused = !overPassThrough;
        overlay.RectTransform.SetAsLastChild();
    }

    /// <summary>Detaches and forgets every cached overlay (the sub was unloaded).</summary>
    internal static void ClearOverlays()
    {
        foreach (KeyValuePair<Reactor, GUICustomComponent> pair in Overlays)
        {
            pair.Value.RectTransform.Parent = null;
        }

        Overlays.Clear();
    }

    internal static bool IsReactorHelpOpen(Reactor reactor)
    {
        try
        {
            if (InfographicVisibleProp?.GetValue(reactor) is bool visible)
            {
                return visible;
            }

            if (InfographicField?.GetValue(reactor) is GUIComponent layer && layer.Visible)
            {
                return true;
            }
        }
        catch
        {
            // Help detection is best-effort; a missing member must not throw.
        }

        return false;
    }

    private static GUIComponent? GetReactorInfographic(Reactor reactor)
    {
        try
        {
            return InfographicField?.GetValue(reactor) as GUIComponent;
        }
        catch
        {
            return null;
        }
    }

    private static Rectangle ComputeCoverRect(Reactor reactor, GUIComponent frame, GUIComponent? inventory)
    {
        Rectangle cover = frame.Rect;
        GUIComponent? infographic = GetReactorInfographic(reactor);
        foreach (GUIComponent child in frame.GetAllChildren())
        {
            if (child == null || !child.Visible)
            {
                continue;
            }

            if (inventory != null && (child == inventory || child.IsChildOf(inventory, recursive: true)))
            {
                continue;
            }

            if (infographic != null && (child == infographic || child.IsChildOf(infographic, recursive: true)))
            {
                continue;
            }

            cover = Rectangle.Union(cover, child.Rect);
        }

        // Never extend over the left-hand fuel-rod container.
        if (inventory != null && inventory.Visible)
        {
            Rectangle inv = inventory.Rect;
            if (cover.Intersects(inv) && inv.Right <= frame.Rect.X + (frame.Rect.Width / 3))
            {
                int newX = Math.Max(cover.X, inv.Right);
                cover.Width = Math.Max(0, cover.Right - newX);
                cover.X = newX;
            }
        }

        return cover;
    }

    private static void FitOverlayRect(GUIComponent overlay, GUIComponent frame, Rectangle cover)
    {
        if (cover.Width < 1 || cover.Height < 1)
        {
            return;
        }

        RectTransform rt = overlay.RectTransform;
        rt.Anchor = Anchor.TopLeft;
        rt.Pivot = Pivot.TopLeft;
        rt.RelativeSize = Vector2.Zero;
        rt.RelativeOffset = Vector2.Zero;
        rt.ScreenSpaceOffset = Point.Zero;
        rt.NonScaledSize = new Point(cover.Width, cover.Height);
        rt.AbsoluteOffset = new Point(cover.X - frame.Rect.X, cover.Y - frame.Rect.Y);
        rt.MinSize = new Point(cover.Width, cover.Height);
        rt.MaxSize = new Point(cover.Width, cover.Height);
    }

    private static List<Rectangle> OverlayHoles(Reactor reactor, GUIComponent? frame)
    {
        // 0.0.11: the POWER button and its led are no longer carved out. In ARC
        // auto mode the whole console, including OFF, is covered and unclickable.
        // The "off" terminal command releases the lock instead.
        var holes = new List<Rectangle>();
        GUIButton? help = FindHelpButton(frame);
        if (help != null && help.Visible)
        {
            holes.Add(PadRect(help.Rect, 2));
        }

        AddChromeHoles(frame, holes);
        return holes;
    }

    private static void AddChromeHoles(GUIComponent? root, List<Rectangle> holes)
    {
        if (root == null)
        {
            return;
        }

        foreach (GUIComponent child in Walk(root))
        {
            if (!child.Visible)
            {
                continue;
            }

            string style = child.Style?.Name ?? "";
            // Vanilla ItemUI chrome: the top-centre 6-dot drag handle and the
            // top-left settings cog. Do not punch out the full GUIDragHandle
            // (it is sized to the whole GuiFrame).
            if (style.IndexOf("GUIDragIndicator", StringComparison.OrdinalIgnoreCase) >= 0
                || style.IndexOf("GUIButtonSettings", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                holes.Add(PadRect(child.Rect, 2));
            }
        }
    }

    private static IEnumerable<GUIComponent> Walk(GUIComponent root)
    {
        foreach (GUIComponent child in root.Children)
        {
            yield return child;
            foreach (GUIComponent nested in Walk(child))
            {
                yield return nested;
            }
        }
    }

    private static GUIButton? FindHelpButton(GUIComponent? frame)
    {
        if (frame == null)
        {
            return null;
        }

        foreach (GUIComponent child in frame.Children)
        {
            if (child is not GUIButton button)
            {
                continue;
            }

            string style = button.Style?.Name ?? "";
            if (style.IndexOf("HelpIcon", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return button;
            }
        }

        float scale = GUI.Scale > 0f ? GUI.Scale : 1f;
        foreach (GUIComponent child in frame.Children)
        {
            if (child is not GUIButton button)
            {
                continue;
            }

            bool topRight = button.Rect.Center.X > frame.Rect.Center.X
                && button.Rect.Top <= frame.Rect.Y + (int)(56f * scale)
                && button.Rect.Right >= frame.Rect.Right - (int)(56f * scale)
                && button.Rect.Width <= (int)(64f * scale) + 8;
            if (topRight)
            {
                return button;
            }
        }

        return null;
    }

    private static Rectangle PadRect(Rectangle rect, int padding)
    {
        return new Rectangle(rect.X - padding, rect.Y - padding, rect.Width + padding * 2, rect.Height + padding * 2);
    }

    private static void DrawLockOverlay(SpriteBatch spriteBatch, GUICustomComponent overlay)
    {
        if (!overlay.Visible)
        {
            return;
        }

        Reactor? reactor = overlay.UserData as Reactor;
        Rectangle area = overlay.Rect;
        List<Rectangle> holes = reactor != null ? OverlayHoles(reactor, reactor.GuiFrame) : new List<Rectangle>();
        int radius = (int)Math.Max(10, Math.Round(14f * (GUI.Scale > 0f ? GUI.Scale : 1f)));
        int feather = (int)Math.Max(8, Math.Round(12f * (GUI.Scale > 0f ? GUI.Scale : 1f)));
        DrawSoftDim(spriteBatch, area, holes, OverlayColor, radius, feather);

        string title = ArcTerminal.T("arc.console.locked");
        ArcTerminal? owner = reactor != null ? ArcTerminal.FindConsoleOwner(reactor) : null;
        string state = owner != null
            ? owner.OverlayStateLine()
            : "AUTO - target " + ArcTerminal.TargetTemperature.ToString("0") + " C";

        GUIFont titleFont = GUIStyle.SubHeadingFont ?? GUIStyle.Font;
        GUIFont stateFont = GUIStyle.Font ?? titleFont;
        float scale = GUI.Scale > 0f ? GUI.Scale : 1f;
        float gap = 6f * scale;
        float padX = 32f * scale;
        float padY = 20f * scale;
        float margin = 16f * scale;
        float maxPlaqueW = Math.Max(80f, area.Width - margin * 2f);
        float maxTextW = Math.Max(40f, maxPlaqueW - padX * 2f);

        float titleScale = 1f;
        Vector2 titleSize = MeasureSafe(titleFont, title);
        if (titleSize.X > maxTextW)
        {
            titleScale = Math.Max(0.75f, maxTextW / titleSize.X);
            titleSize *= titleScale;
        }

        float stateScale = 0.85f;
        List<string> stateLines = WrapToWidth(stateFont, state, ref stateScale, maxTextW);
        // Third line: which ARC reactor this is ("Reactor 2" / "2. reaktor"), as in status.
        int reactorNumber = owner != null && reactor != null ? owner.ReactorNumberOf(reactor) : 0;
        if (reactorNumber > 0)
        {
            string reactorLine = ArcTerminal.T("arc.console.overlay.reactor", ("n", reactorNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            stateLines.AddRange(WrapToWidth(stateFont, reactorLine, ref stateScale, maxTextW));
        }
        float stateBlockW = 0f;
        float stateBlockH = 0f;
        var stateSizes = new List<Vector2>();
        foreach (string line in stateLines)
        {
            Vector2 sz = MeasureSafe(stateFont, line) * stateScale;
            stateSizes.Add(sz);
            stateBlockW = Math.Max(stateBlockW, sz.X);
            stateBlockH += sz.Y;
        }

        if (stateLines.Count > 1)
        {
            stateBlockH += gap * 0.35f * (stateLines.Count - 1);
        }

        float blockW = Math.Min(maxPlaqueW, Math.Max(titleSize.X, stateBlockW) + padX * 2f);
        float blockH = titleSize.Y + gap + stateBlockH + padY * 2f;
        float plaqueX = area.X + (area.Width - blockW) * 0.5f;
        float plaqueY = area.Y + (area.Height - blockH) * 0.5f;
        int plaqueRadius = (int)Math.Max(6, Math.Round(8f * scale));
        DrawRoundedPlaque(
            spriteBatch,
            new Rectangle(
                (int)Math.Round(plaqueX),
                (int)Math.Round(plaqueY),
                (int)Math.Ceiling(blockW),
                (int)Math.Ceiling(blockH)),
            OverlayPlaqueFill,
            OverlayPlaqueBorder,
            plaqueRadius);

        float titleX = plaqueX + (blockW - titleSize.X) * 0.5f;
        float titleY = plaqueY + padY;
        DrawOutlinedText(spriteBatch, titleFont, title, new Vector2(titleX, titleY), OverlayTitleColor, OverlayTitleOutline, titleScale);
        float stateY = titleY + titleSize.Y + gap;
        for (int i = 0; i < stateLines.Count; i++)
        {
            float stateX = plaqueX + (blockW - stateSizes[i].X) * 0.5f;
            stateFont.DrawString(spriteBatch, stateLines[i], new Vector2(stateX, stateY), OverlayStateColor, 0f, Vector2.Zero, stateScale, SpriteEffects.None, 0f);
            stateY += stateSizes[i].Y + (i < stateLines.Count - 1 ? gap * 0.35f : 0f);
        }
    }

    private static Vector2 MeasureSafe(GUIFont font, string text)
    {
        Vector2 size = font.MeasureString(text ?? "");
        if (size.X < 1f) { size.X = 1f; }
        if (size.Y < 1f) { size.Y = 1f; }
        return size;
    }

    private static List<string> WrapToWidth(GUIFont font, string text, ref float fontScale, float maxWidth)
    {
        var lines = WrapWords(font, text, fontScale, maxWidth);
        float widest = 0f;
        foreach (string line in lines)
        {
            widest = Math.Max(widest, MeasureSafe(font, line).X * fontScale);
        }

        if (widest > maxWidth && widest > 1f)
        {
            fontScale = Math.Max(0.6f, fontScale * (maxWidth / widest));
            lines = WrapWords(font, text, fontScale, maxWidth);
        }

        return lines;
    }

    private static List<string> WrapWords(GUIFont font, string text, float fontScale, float maxWidth)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(text))
        {
            lines.Add("");
            return lines;
        }

        string[] words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string current = "";
        foreach (string word in words)
        {
            string trial = current.Length == 0 ? word : current + " " + word;
            if (current.Length > 0 && MeasureSafe(font, trial).X * fontScale > maxWidth)
            {
                lines.Add(current);
                current = word;
            }
            else
            {
                current = trial;
            }
        }

        if (current.Length > 0)
        {
            lines.Add(current);
        }

        if (lines.Count == 0)
        {
            lines.Add(text);
        }

        return lines;
    }

    private static void DrawRoundedPlaque(SpriteBatch spriteBatch, Rectangle area, Color fill, Color border, int radius)
    {
        if (area.Width < 1 || area.Height < 1)
        {
            return;
        }

        for (int y = area.Top; y < area.Bottom; y++)
        {
            if (!RoundedXRange(area, radius, y, out int x0, out int x1))
            {
                continue;
            }

            GUI.DrawRectangle(
                spriteBatch,
                new Rectangle(x0, y, x1 - x0 + 1, 1),
                fill,
                isFilled: true);
        }

        int thickness = Math.Max(1, (int)Math.Round(GUI.Scale > 0f ? GUI.Scale : 1f));
        for (int y = area.Top; y < area.Bottom; y++)
        {
            if (!RoundedXRange(area, radius, y, out int x0, out int x1))
            {
                continue;
            }

            bool edgeY = y < area.Top + thickness || y >= area.Bottom - thickness;
            if (edgeY)
            {
                GUI.DrawRectangle(
                    spriteBatch,
                    new Rectangle(x0, y, x1 - x0 + 1, 1),
                    border,
                    isFilled: true);
            }
            else
            {
                GUI.DrawRectangle(spriteBatch, new Rectangle(x0, y, thickness, 1), border, isFilled: true);
                int rightW = Math.Min(thickness, x1 - x0 + 1);
                GUI.DrawRectangle(spriteBatch, new Rectangle(x1 - rightW + 1, y, rightW, 1), border, isFilled: true);
            }
        }
    }

    private static void DrawOutlinedText(SpriteBatch spriteBatch, GUIFont font, string text, Vector2 pos, Color fill, Color outline, float scale)
    {
        float o = Math.Max(1f, GUI.Scale);
        font.DrawString(spriteBatch, text, pos + new Vector2(-o, 0f), outline, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
        font.DrawString(spriteBatch, text, pos + new Vector2(o, 0f), outline, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
        font.DrawString(spriteBatch, text, pos + new Vector2(0f, -o), outline, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
        font.DrawString(spriteBatch, text, pos + new Vector2(0f, o), outline, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
        font.DrawString(spriteBatch, text, pos, fill, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
    }

    private static void DrawSoftDim(SpriteBatch spriteBatch, Rectangle area, IReadOnlyList<Rectangle> holes, Color color, int radius, int feather)
    {
        if (area.Width < 1 || area.Height < 1)
        {
            return;
        }

        int maxA = color.A;
        for (int y = area.Top; y < area.Bottom; y++)
        {
            if (!RoundedXRange(area, radius, y, out int x0, out int x1))
            {
                continue;
            }

            int runStart = x0;
            int runAlpha = -1;
            for (int x = x0; x <= x1; x++)
            {
                int alpha = (int)Math.Round(maxA * Coverage(x, y, area, radius, feather, holes));
                if (alpha < 8)
                {
                    alpha = 0;
                }
                else
                {
                    // Quantize so neighbouring pixels batch into one rectangle.
                    alpha = Math.Min(maxA, Math.Max(8, (alpha / 16) * 16));
                }

                if (alpha != runAlpha)
                {
                    if (runAlpha > 0)
                    {
                        GUI.DrawRectangle(
                            spriteBatch,
                            new Rectangle(runStart, y, x - runStart, 1),
                            new Color(color.R, color.G, color.B, (byte)runAlpha),
                            isFilled: true);
                    }

                    runStart = x;
                    runAlpha = alpha;
                }
            }

            if (runAlpha > 0)
            {
                GUI.DrawRectangle(
                    spriteBatch,
                    new Rectangle(runStart, y, x1 - runStart + 1, 1),
                    new Color(color.R, color.G, color.B, (byte)runAlpha),
                    isFilled: true);
            }
        }
    }

    private static bool RoundedXRange(Rectangle area, int radius, int y, out int x0, out int x1)
    {
        x0 = area.Left;
        x1 = area.Right - 1;
        int r = Math.Max(0, Math.Min(radius, Math.Min(area.Width, area.Height) / 2));
        if (r <= 0)
        {
            return x1 >= x0;
        }

        int cyTop = area.Top + r;
        int cyBot = area.Bottom - 1 - r;
        int dy;
        if (y < cyTop)
        {
            dy = cyTop - y;
        }
        else if (y > cyBot)
        {
            dy = y - cyBot;
        }
        else
        {
            return x1 >= x0;
        }

        if (dy > r)
        {
            return false;
        }

        int dx = (int)Math.Floor(Math.Sqrt((double)r * r - (double)dy * dy));
        x0 = area.Left + r - dx;
        x1 = area.Right - 1 - (r - dx);
        return x1 >= x0;
    }

    private static float Coverage(int x, int y, Rectangle area, int radius, int feather, IReadOnlyList<Rectangle> holes)
    {
        float edge = DistInsideRounded(area, radius, x, y);
        if (edge <= 0f)
        {
            return 0f;
        }

        float a = 1f;
        if (edge < feather)
        {
            a *= edge / feather;
        }

        for (int i = 0; i < holes.Count; i++)
        {
            Rectangle hole = holes[i];
            if (hole.Width <= 0 || hole.Height <= 0)
            {
                continue;
            }

            if (hole.Contains(x, y))
            {
                return 0f;
            }

            float d = DistOutside(hole, x, y);
            if (d < feather)
            {
                a *= d / Math.Max(1, feather);
            }
        }

        return a;
    }

    private static float DistInsideRounded(Rectangle area, int radius, int x, int y)
    {
        int r = Math.Max(0, Math.Min(radius, Math.Min(area.Width, area.Height) / 2));
        int left = area.Left + r;
        int right = area.Right - 1 - r;
        int top = area.Top + r;
        int bottom = area.Bottom - 1 - r;
        float dx;
        if (x < left)
        {
            dx = left - x;
        }
        else if (x > right)
        {
            dx = x - right;
        }
        else
        {
            dx = 0f;
        }

        float dy;
        if (y < top)
        {
            dy = top - y;
        }
        else if (y > bottom)
        {
            dy = y - bottom;
        }
        else
        {
            dy = 0f;
        }

        float inset;
        if (dx == 0f && dy == 0f)
        {
            inset = Math.Min(Math.Min(x - area.Left, area.Right - 1 - x), Math.Min(y - area.Top, area.Bottom - 1 - y));
        }
        else
        {
            inset = r - (float)Math.Sqrt(dx * dx + dy * dy);
        }

        return inset;
    }

    private static float DistOutside(Rectangle hole, int x, int y)
    {
        int cx = Math.Clamp(x, hole.Left, hole.Right - 1);
        int cy = Math.Clamp(y, hole.Top, hole.Bottom - 1);
        int dx = x - cx;
        int dy = y - cy;
        return (float)Math.Sqrt(dx * dx + dy * dy);
    }
}


/// <summary>
/// UpdateUIElementStates is not always called while the reactor HUD is open.
/// Apply the same visuals from UpdateHUDComponentSpecific, which runs every
/// frame the console is displayed (editor test mode, single player, and MP).
/// </summary>
[HarmonyPatch(typeof(Reactor), nameof(Reactor.UpdateHUDComponentSpecific))]
internal static class ArcPatchReactorUpdateHUD
{
    // SPEC 8.3: vanilla nudges the fission and turbine sliders with the
    // movement keys (WASD / arrows) whenever AutoTemp is off, and ARC keeps it
    // off to write its setpoints. That keyboard branch is the only reader of
    // AutoTemp in UpdateHUDComponentSpecific, so while the console is locked
    // the private field reads true for the duration of the call (no setter,
    // no UI side effects) and is restored right after, also on an exception.
    private static readonly AccessTools.FieldRef<ReactorBase, bool> AutoTempField =
        AccessTools.FieldRefAccess<ReactorBase, bool>("autoTemp");

    private static void Prefix(Reactor __instance, out bool? __state)
    {
        __state = null;
        if (!ArcTerminal.IsReactorConsoleLocked(__instance))
        {
            return;
        }

        __state = AutoTempField(__instance);
        AutoTempField(__instance) = true;
    }

    private static void Postfix(Reactor __instance, ref bool? __state)
    {
        // Restore before the console visuals read AutoTemp.
        if (__state is bool autoTemp)
        {
            AutoTempField(__instance) = autoTemp;
            __state = null;
        }

        ArcPatchReactorUpdateUI.ApplyConsoleVisuals(__instance);
    }

    // Only restores if the original threw (the postfix did not run).
    private static Exception? Finalizer(Reactor __instance, bool? __state, Exception? __exception)
    {
        if (__state is bool autoTemp)
        {
            AutoTempField(__instance) = autoTemp;
        }

        return __exception;
    }
}
/// <summary>
/// Reactor.Update re-enables the heat-pulse buttons every tick
/// (Enabled = AllowTemperatureBoost). Re-apply the lock afterwards.
/// AutoTemp's setter also calls UpdateUIElementStates every assignment;
/// the existing postfix covers that, and control now skips a redundant set.
/// </summary>
[HarmonyPatch(typeof(Reactor), nameof(Reactor.Update))]
internal static class ArcPatchReactorUpdate
{
    private static void Postfix(Reactor __instance)
    {
        if (__instance.GuiFrame != null)
        {
            ArcPatchReactorUpdateUI.ApplyConsoleVisuals(__instance);
        }
    }
}

/// <summary>
/// LightColor is [InGameEditable], so selecting the terminal opens a color
/// RGBA editor whenever AllowInGameEditing is still true, or when Test Mode
/// builds the editor HUD with inGame=false (which ignores that flag).
/// Force in-game rules for ARC terminals and keep lights/terminal uneditable.
/// The sub editor itself (not Test Mode) is left alone so the item can be placed.
/// </summary>
[HarmonyPatch(typeof(Item), nameof(Item.CreateEditingHUD))]
internal static class ArcPatchItemCreateEditingHUD
{
    private static void Prefix(Item __instance, ref bool inGame)
    {
        if (ArcHarmony.FindArc(__instance) == null)
        {
            return;
        }

        ArcTerminal.SuppressInGameComponentEditing(__instance);
        if (GameMain.GameSession?.GameMode?.GetType().Name == "TestGameMode")
        {
            inGame = true;
        }
    }
}

/// <summary>
/// SPEC 4.3 / 4.8.2 / 14.1: dark display when unpowered; broken message when
/// broken and powered; flicker in degraded operation; hide input when dark.
/// </summary>
[HarmonyPatch]
internal static class ArcPatchTerminalDisplay
{
    private static MethodBase? TargetMethod()
    {
        System.Type? type = AccessTools.TypeByName("Barotrauma.Items.Components.Terminal");
        return type == null ? null : AccessTools.Method(type, "AddToGUIUpdateList");
    }

    private static void Postfix(ItemComponent __instance)
    {
        ArcHarmony.FindArc(__instance.Item)?.ApplyTerminalDisplay(__instance);
    }
}

/// <summary>
/// SPEC 5.3: in single player, intercept PIN digits before they are stored
/// in the terminal history.
/// </summary>
[HarmonyPatch]
internal static class ArcPatchTerminalSendOutput
{
    private static MethodBase? TargetMethod()
    {
        System.Type? type = AccessTools.TypeByName("Barotrauma.Items.Components.Terminal");
        return type == null ? null : AccessTools.Method(type, "SendOutput", new[] { typeof(string) });
    }

    private static bool Prefix(ItemComponent __instance, string input)
    {
        ArcTerminal? arc = ArcHarmony.FindArc(__instance.Item);
        Character? user = Character.Controlled;
        if (arc == null || user == null || !arc.IsPinPending(user))
        {
            return true;
        }

        arc.HandlePinEntry(user, input);
        return false;
    }
}

/// <summary>
/// SPEC 6.3: intercept radio chat in single player.
/// </summary>
[HarmonyPatch(typeof(CrewManager), nameof(CrewManager.AddSinglePlayerChatMessage), typeof(string), typeof(string), typeof(ChatMessageType), typeof(Entity))]
internal static class ArcPatchSinglePlayerRadio
{
    private static bool Prefix(string senderName, string text, ChatMessageType messageType, Entity sender, CrewManager __instance)
    {
        if (messageType != ChatMessageType.Radio || ArcTerminal.SendingAlert)
        {
            return true;
        }

        Character? character = sender as Character ?? Character.Controlled;
        if (character == null || !ArcTerminal.TryHandleRadio(character, text, out string reply))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(reply))
        {
            // One compact message (split only above the 200-character chat limit).
            foreach (string part in ArcStatusFormat.PackMessages(reply.Split('\n'), ArcStatusFormat.MaxLineLength))
            {
                __instance.AddSinglePlayerChatMessage(
                    ArcTerminal.T("entityname.arc_terminal"),
                    part,
                    ChatMessageType.Default,
                    character);
            }
        }

        return false;
    }
}
#endif

/// <summary>
/// SPEC 8.6: while the console is locked, bots do not operate reactor
/// controls. They may still change fuel rods (NeedMoreFuel / TooMuchFuel).
/// </summary>
[HarmonyPatch(typeof(ReactorBase), nameof(ReactorBase.CrewAIOperate))]
internal static class ArcPatchCrewAIOperate
{
    private static readonly MethodInfo? NeedMoreFuelMethod =
        AccessTools.Method(typeof(ReactorBase), "NeedMoreFuel");

    private static bool Prefix(ReactorBase __instance, Character character, AIObjectiveOperateItem objective, ref bool __result)
    {
        if (__instance is not Reactor reactor || !reactor.ShouldLockConsole())
        {
            return true;
        }

        bool needFuel = NeedMoreFuelMethod?.Invoke(__instance, new object[] { 0.5f, 0f }) is true;
        if (needFuel || __instance.TooMuchFuel())
        {
            return true;
        }

        __result = true;
        return false;
    }
}/// <summary>
/// Terminal history cap (SPEC 6.2). Vanilla Terminal keeps only
/// <c>private const int MaxMessages = 60</c>. A const is inlined by the compiler,
/// so it exists as the literal <c>ldc.i4.s 60</c> in the callers and cannot be
/// changed by reflection. Two transpilers replace that literal with
/// <see cref="Cap"/>, which returns the ARC cap (150) for a terminal that sits
/// on an item with an ARC terminal component and 60 for every other terminal:
/// <list type="bullet">
/// <item><c>Terminal.ShowOnDisplay</c>: the history list trim (client and server) and the
/// GUI list box trim (client only).</item>
/// <item><c>Terminal.Load</c>: the loop that restores saved lines, so a saved history
/// longer than 60 is read back completely.</item>
/// </list>
/// The constructor (list capacity only) and the network code (one string per
/// event, at most 200 characters) are not touched. This is all or nothing:
/// the exact IL is checked first (opcode, operand and the instructions next to
/// it), and both methods are patched or neither is. If anything differs after a
/// game update the patch is not applied, a line is written to the F3 console,
/// and the terminals keep the vanilla 60 lines. A failure here does not disable
/// the lock.
/// </summary>
internal static class ArcTerminalCapPatch
{
    private const string TerminalTypeName = "Barotrauma.Items.Components.Terminal";

#if CLIENT
    // Client: the history list and the GUI list box are both trimmed.
    private const int ExpectedShowOnDisplay = 2;
#else
    // Dedicated server: only the history list is trimmed.
    private const int ExpectedShowOnDisplay = 1;
#endif
    private const int ExpectedLoad = 1;

    internal static string Status { get; private set; } = "not installed";

    /// <summary>Called by the transpiled game code instead of the literal 60.</summary>
    public static int Cap(ItemComponent terminal)
    {
        try
        {
            if (ArcHistoryLimit.Active && ArcHarmony.FindArc(terminal?.Item) != null)
            {
                return ArcHistoryLimit.ArcCap;
            }
        }
        catch (System.Exception)
        {
            // Never break the terminal: fall back to the vanilla cap.
        }

        return ArcHistoryLimit.VanillaCap;
    }

    internal static bool Install(Harmony harmony)
    {
        ArcHistoryLimit.SetActive(false);
        MethodBase? show = null;
        MethodBase? load = null;
        try
        {
            System.Type? type = AccessTools.TypeByName(TerminalTypeName);
            show = type == null ? null : AccessTools.DeclaredMethod(type, "ShowOnDisplay");
            load = type == null ? null : AccessTools.DeclaredMethod(type, "Load");
            if (show == null || load == null || show.IsStatic || load.IsStatic)
            {
                return Fail("Terminal.ShowOnDisplay or Terminal.Load not found", harmony, show, load);
            }

            int showCount = CountLiterals(PatchProcessor.GetOriginalInstructions(show), requireCountGetter: true);
            int loadCount = CountLiterals(PatchProcessor.GetOriginalInstructions(load), requireCountGetter: false);
            if (showCount != ExpectedShowOnDisplay || loadCount != ExpectedLoad)
            {
                return Fail(
                    "literal 60 count differs: ShowOnDisplay " + showCount + " (expected " + ExpectedShowOnDisplay
                    + "), Load " + loadCount + " (expected " + ExpectedLoad + ")",
                    harmony, show, load);
            }

            harmony.Patch(show, transpiler: new HarmonyMethod(AccessTools.Method(typeof(ArcTerminalCapPatch), nameof(TranspileShowOnDisplay))));
            harmony.Patch(load, transpiler: new HarmonyMethod(AccessTools.Method(typeof(ArcTerminalCapPatch), nameof(TranspileLoad))));
        }
        catch (System.Exception ex)
        {
            return Fail(ex.GetType().Name + ": " + ex.Message, harmony, show, load);
        }

        ArcHistoryLimit.SetActive(true);
        Status = "active, cap " + ArcHistoryLimit.ArcCap;
        ArcTerminal.DebugLog("PATCH OK  ArcTerminalCapPatch: terminal history cap "
            + ArcHistoryLimit.ArcCap + " lines on ARC terminals (vanilla " + ArcHistoryLimit.VanillaCap + ").");
        return true;
    }

    private static bool Fail(string reason, Harmony harmony, MethodBase? show, MethodBase? load)
    {
        // A transpiler that failed can leave its registration behind: remove
        // ARC's patches from both methods so nothing is half patched.
        foreach (MethodBase? method in new[] { show, load })
        {
            if (method == null)
            {
                continue;
            }

            try
            {
                harmony.Unpatch(method, HarmonyPatchType.All, ArcHarmony.HarmonyId);
            }
            catch (System.Exception)
            {
                // Nothing to undo.
            }
        }

        ArcHistoryLimit.SetActive(false);
        Status = "not applied: " + reason;
        ArcTerminal.DebugLog("PATCH SKIPPED  ArcTerminalCapPatch (history stays at "
            + ArcHistoryLimit.VanillaCap + " lines): " + reason);
        return false;
    }

    private static IEnumerable<CodeInstruction> TranspileShowOnDisplay(IEnumerable<CodeInstruction> instructions)
    {
        return Rewrite(instructions, ExpectedShowOnDisplay, requireCountGetter: true, "Terminal.ShowOnDisplay");
    }

    private static IEnumerable<CodeInstruction> TranspileLoad(IEnumerable<CodeInstruction> instructions)
    {
        return Rewrite(instructions, ExpectedLoad, requireCountGetter: false, "Terminal.Load");
    }

    /// <summary>
    /// The literal is exactly <c>ldc.i4.s 60</c> and a conditional branch follows it.
    /// In ShowOnDisplay the instruction before it is the <c>Count</c> /
    /// <c>CountChildren</c> getter call that is compared with the cap.
    /// </summary>
    private static bool IsCapLiteral(IList<CodeInstruction> list, int index, bool requireCountGetter)
    {
        CodeInstruction ins = list[index];
        if (ins.opcode != OpCodes.Ldc_I4_S || ins.operand == null || System.Convert.ToInt32(ins.operand) != ArcHistoryLimit.VanillaCap)
        {
            return false;
        }

        if (index + 1 >= list.Count || list[index + 1].opcode.FlowControl != FlowControl.Cond_Branch)
        {
            return false;
        }

        if (!requireCountGetter)
        {
            return true;
        }

        if (index == 0)
        {
            return false;
        }

        CodeInstruction previous = list[index - 1];
        return (previous.opcode == OpCodes.Callvirt || previous.opcode == OpCodes.Call)
            && previous.operand is MethodBase getter
            && (getter.Name == "get_Count" || getter.Name == "get_CountChildren");
    }

    private static int CountLiterals(IList<CodeInstruction> list, bool requireCountGetter)
    {
        int count = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (IsCapLiteral(list, i, requireCountGetter))
            {
                count++;
            }
        }

        return count;
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, int expected, bool requireCountGetter, string where)
    {
        var list = new List<CodeInstruction>(instructions);
        int found = CountLiterals(list, requireCountGetter);
        if (found != expected)
        {
            // Throwing aborts this patch before anything is applied.
            throw new System.InvalidOperationException(
                where + ": expected " + expected + " history cap literal(s), found " + found);
        }

        MethodInfo cap = AccessTools.Method(typeof(ArcTerminalCapPatch), nameof(Cap));
        var result = new List<CodeInstruction>(list.Count + expected);
        for (int i = 0; i < list.Count; i++)
        {
            if (!IsCapLiteral(list, i, requireCountGetter))
            {
                result.Add(list[i]);
                continue;
            }

            // Keep labels and exception blocks on the first replacing instruction.
            list[i].opcode = OpCodes.Ldarg_0;
            list[i].operand = null;
            result.Add(list[i]);
            result.Add(new CodeInstruction(OpCodes.Call, cap));
        }

        return result;
    }
}
