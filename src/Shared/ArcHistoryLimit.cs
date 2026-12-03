namespace ARC;

/// <summary>
/// How many lines the terminal history of an ARC terminal keeps. Vanilla
/// Barotrauma keeps 60 (a const that the compiler inlined, so it cannot be
/// changed at run time). ARC raises it to <see cref="ArcCap"/> for its own
/// terminals with a Harmony transpiler (ArcTerminalCapPatch in
/// ArcHarmonyPatches.cs). If that patch could not be applied,
/// <see cref="EffectiveCap"/> stays at the vanilla value, so every
/// cap-based decision (F3 warnings, the cut of a too long output) is based
/// on what the game really does.
/// </summary>
internal static class ArcHistoryLimit
{
    /// <summary>Vanilla Terminal.MaxMessages.</summary>
    internal const int VanillaCap = 60;

    /// <summary>Upper bound for the cap (one chat message is at most 200 characters long).</summary>
    internal const int MaxCap = 200;

    /// <summary>The cap ARC asks for. Change only this number.</summary>
    private const int WantedCap = 150;

    /// <summary>Cap for ARC terminals, clamped between the vanilla cap and <see cref="MaxCap"/>.</summary>
    internal const int ArcCap = WantedCap < VanillaCap ? VanillaCap : (WantedCap > MaxCap ? MaxCap : WantedCap);

    /// <summary>True only after both transpilers were applied.</summary>
    internal static bool Active { get; private set; }

    /// <summary>The cap the game really applies to an ARC terminal right now.</summary>
    internal static int EffectiveCap => Active ? ArcCap : VanillaCap;

    internal static void SetActive(bool active)
    {
        Active = active;
    }
}