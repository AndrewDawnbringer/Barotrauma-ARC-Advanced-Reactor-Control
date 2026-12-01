using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
                ArcTerminal.DebugLog("PATCH FAILED  " + type.Name + ": " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    internal static void Unpatch()
    {
        _harmony?.UnpatchSelf();
        _harmony = null;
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
        if (type != ChatMessageType.Radio)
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
            foreach (string line in reply.Split('\n'))
            {
                GameMain.Server.SendDirectChatMessage(line, senderClient, ChatMessageType.Default);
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
/// and leave the power button usable as the emergency shutdown (8.3).
/// The fuel-rod inventory stays uncovered so rods can be reloaded.
/// </summary>
[HarmonyPatch(typeof(Reactor), "UpdateUIElementStates")]
internal static class ArcPatchReactorUpdateUI
{
    private static readonly FieldInfo? BoostUpField = AccessTools.Field(typeof(Reactor), "temperatureBoostUpButton");
    private static readonly FieldInfo? BoostDownField = AccessTools.Field(typeof(Reactor), "temperatureBoostDownButton");
    private static readonly Dictionary<ushort, GUICustomComponent> Overlays = new();
    private static readonly FieldInfo? AutoTempLightField = AccessTools.Field(typeof(Reactor), "autoTempLight");
    private static readonly FieldInfo? InventoryWindowField = AccessTools.Field(typeof(Reactor), "inventoryWindow");
    private static readonly Color OverlayColor = new Color(40, 40, 40, 180);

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
            LogLockVisuals(reactor);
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

    private static bool _loggedVisuals;

    private static void LogLockVisuals(Reactor reactor)
    {
        if (_loggedVisuals)
        {
            return;
        }

        _loggedVisuals = true;
        ArcTerminal.DebugLog("Console lock overlay applied (auto mode).");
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

        ushort id = reactor.Item.ID;
        if (!Overlays.TryGetValue(id, out GUICustomComponent? overlay) || overlay.RectTransform.Parent == null)
        {
            overlay = new GUICustomComponent(
                new RectTransform(Vector2.One, frame.RectTransform, Anchor.TopLeft, Pivot.TopLeft),
                onDraw: DrawLockOverlay,
                onUpdate: null)
            {
                CanBeFocused = false,
                IgnoreLayoutGroups = true,
                HoverCursor = CursorState.Default,
                UserData = reactor
            };
            Overlays[id] = overlay;
        }

        overlay.Visible = locked;
        if (!locked)
        {
            overlay.CanBeFocused = false;
            return;
        }

        GUIComponent? inventory = InventoryWindowField?.GetValue(reactor) as GUIComponent;
        Rectangle cover = ComputeCoverRect(frame, inventory);
        FitOverlayRect(overlay, frame, cover);

        Rectangle powerHole = PowerButtonHole(reactor);
        Point mouse = new Point((int)PlayerInput.MousePosition.X, (int)PlayerInput.MousePosition.Y);
        bool overPassThrough = (inventory != null && inventory.Rect.Contains(mouse))
            || (powerHole.Width > 0 && powerHole.Contains(mouse));
        overlay.CanBeFocused = !overPassThrough;
        overlay.RectTransform.SetAsLastChild();
    }

    private static Rectangle ComputeCoverRect(GUIComponent frame, GUIComponent? inventory)
    {
        Rectangle cover = frame.Rect;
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

    private static Rectangle PowerButtonHole(Reactor reactor)
    {
        GUIButton? power = reactor.PowerButton;
        if (power == null)
        {
            return Rectangle.Empty;
        }

        Rectangle hole = power.Rect;
        // Include the decorative PowerButtonFrame so the whole visible
        // control stays uncovered and receives clicks like vanilla.
        if (power.Parent != null)
        {
            hole = Rectangle.Union(hole, power.Parent.Rect);
        }

        return hole;
    }

    private static void DrawLockOverlay(SpriteBatch spriteBatch, GUICustomComponent overlay)
    {
        if (!overlay.Visible)
        {
            return;
        }

        Reactor? reactor = overlay.UserData as Reactor;
        Rectangle area = overlay.Rect;
        Rectangle hole = reactor != null ? PowerButtonHole(reactor) : Rectangle.Empty;
        DrawFilledMinus(spriteBatch, area, hole, OverlayColor);

        string text = ArcTerminal.T("arc.console.locked");
        GUIFont font = GUIStyle.LargeFont ?? GUIStyle.Font;
        Vector2 size = font.MeasureString(text);
        if (size.X < 1f)
        {
            size.X = 1f;
        }

        if (size.Y < 1f)
        {
            size.Y = 1f;
        }

        float scaleX = (area.Width * 0.85f) / size.X;
        float scaleY = (area.Height * 0.28f) / size.Y;
        float scale = Math.Min(scaleX, scaleY);
        if (scale < 1.25f)
        {
            scale = 1.25f;
        }

        if (scale > 3f)
        {
            scale = 3f;
        }

        Vector2 pos = new Vector2(
            area.X + (area.Width - size.X * scale) * 0.5f,
            area.Y + (area.Height - size.Y * scale) * 0.5f);
        font.DrawString(spriteBatch, text, pos, Color.Red, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
    }

    private static void DrawFilledMinus(SpriteBatch spriteBatch, Rectangle area, Rectangle hole, Color color)
    {
        if (hole.Width <= 0 || hole.Height <= 0 || !area.Intersects(hole))
        {
            GUI.DrawRectangle(spriteBatch, area, color, isFilled: true);
            return;
        }

        hole = Rectangle.Intersect(area, hole);
        if (hole.Top > area.Top)
        {
            GUI.DrawRectangle(spriteBatch, new Rectangle(area.X, area.Y, area.Width, hole.Top - area.Top), color, isFilled: true);
        }

        if (hole.Bottom < area.Bottom)
        {
            GUI.DrawRectangle(spriteBatch, new Rectangle(area.X, hole.Bottom, area.Width, area.Bottom - hole.Bottom), color, isFilled: true);
        }

        if (hole.Left > area.Left)
        {
            GUI.DrawRectangle(spriteBatch, new Rectangle(area.X, hole.Top, hole.Left - area.X, hole.Height), color, isFilled: true);
        }

        if (hole.Right < area.Right)
        {
            GUI.DrawRectangle(spriteBatch, new Rectangle(hole.Right, hole.Top, area.Right - hole.Right, hole.Height), color, isFilled: true);
        }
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
    private static void Postfix(Reactor __instance)
    {
        ArcPatchReactorUpdateUI.ApplyConsoleVisuals(__instance);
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
        if (messageType != ChatMessageType.Radio)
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
            foreach (string line in reply.Split('\n'))
            {
                __instance.AddSinglePlayerChatMessage(
                    ArcTerminal.T("entityname.arc_terminal"),
                    line,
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
}