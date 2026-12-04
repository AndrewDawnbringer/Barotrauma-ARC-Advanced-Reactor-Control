#if CLIENT
using System;
using System.Collections.Generic;
using System.Xml.Linq;
using Barotrauma;

namespace ARC;

/// <summary>
/// SPEC 14.4.1: when the game shows its code mod warning at startup, it loads
/// no regular package until Continue is clicked, then checks the language
/// (TextManager.VerifyLanguageAvailable) before the language pack is in, and
/// falls back to English for that session. After every package is loaded,
/// ARC puts the saved language back, without saving, but only on that exact
/// mismatch: the game is in English, config_player.xml has another language,
/// and that language is available now.
/// </summary>
internal static class ArcLanguageRestore
{
    private static bool _scheduled;

    internal static void Schedule()
    {
        if (_scheduled)
        {
            return;
        }

        _scheduled = true;
        try
        {
            CoroutineManager.StartCoroutine(WaitAndCheck(), "ARC.LanguageRestore");
        }
        catch (Exception ex)
        {
            ArcTerminal.DebugLog("Language check could not be scheduled: " + ex.Message);
        }
    }

    private static IEnumerable<CoroutineStatus> WaitAndCheck()
    {
        // Deferred: the loading screen is closed and some frames have passed,
        // so the packages loaded after the warning's Continue are in as well.
        int frames = 0;
        while (GameMain.Instance == null || GameMain.Instance.LoadingScreenOpen || frames < 30)
        {
            frames++;
            yield return CoroutineStatus.Running;
        }

        Check();
        yield return CoroutineStatus.Success;
    }

    private static void Check()
    {
        try
        {
            if (!System.IO.File.Exists(GameSettings.PlayerConfigPath))
            {
                return;
            }

            string saved = XDocument.Load(GameSettings.PlayerConfigPath).Root?.Attribute("language")?.Value?.Trim() ?? "";
            string current = GameSettings.CurrentConfig.Language.Value.Value ?? "";
            if (!string.Equals(current, "English", StringComparison.OrdinalIgnoreCase)
                || saved.Length == 0
                || string.Equals(saved, "English", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            foreach (LanguageIdentifier language in TextManager.AvailableLanguages)
            {
                if (string.Equals(language.Value.Value, saved, StringComparison.OrdinalIgnoreCase))
                {
                    var config = GameSettings.CurrentConfig;
                    config.Language = language;
                    GameSettings.SetCurrentConfig(config);
                    ArcTerminal.DebugLog("Language restored to " + saved
                        + ": the game had fallen back to English while loading (code mod warning). Not saved; config_player.xml is unchanged.");
                    return;
                }
            }

            ArcTerminal.DebugLog("The saved language " + saved + " is not available; the game stays in English.");
        }
        catch (Exception ex)
        {
            ArcTerminal.DebugLog("Language check failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }
}
#endif