using System;
using System.Collections.Generic;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;

namespace ARC;

/// <summary>
/// SPEC 6.4: which command words a command line may use. English always;
/// Hungarian as well when the language is Hungarian (on a dedicated server:
/// when the sending player's game language is Hungarian). The Hungarian words
/// are read from the mod's own Texts/Hungarian.xml, so they work whatever
/// language the machine running the command has loaded.
/// </summary>
public partial class ArcTerminal
{
    private static ArcCommandWords? _englishWords;
    private static ArcCommandWords? _hungarianWords;

    private static ArcCommandWords CommandWordsFor(Character? user)
    {
        if (!IsHungarianFor(user))
        {
            return _englishWords ??= new ArcCommandWords(_ => null);
        }

        if (_hungarianWords == null)
        {
            Dictionary<string, string>? file = LoadModTexts("Hungarian.xml");
            _hungarianWords = new ArcCommandWords(key =>
                file != null
                    ? (file.TryGetValue(key, out string? words) ? words : null)
                    : LocalWords(key));
            foreach (string problem in _hungarianWords.Problems)
            {
                DebugLog("Command word collision: " + problem + ".");
            }
        }

        return _hungarianWords;
    }

    private static string? LocalWords(string key)
    {
        string value = T(key);
        return value == key ? null : value;
    }

    private static bool IsHungarian(LanguageIdentifier language)
    {
        return string.Equals(language.Value.Value, "Hungarian", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHungarianFor(Character? user)
    {
        if (IsHungarian(GameSettings.CurrentConfig.Language))
        {
            return true;
        }

#if SERVER
        if (user != null && GameMain.Server != null)
        {
            foreach (Client client in GameMain.Server.ConnectedClients)
            {
                if (client.Character == user && IsHungarian(client.Language))
                {
                    return true;
                }
            }
        }
#endif
        return false;
    }

    private static Dictionary<string, string>? LoadModTexts(string fileName)
    {
        try
        {
            foreach (ContentPackage package in ContentPackageManager.EnabledPackages.All)
            {
                if (!string.Equals(package.Name, "Advanced Reactor Control", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string path = System.IO.Path.Combine(package.Dir, "Texts", fileName);
                if (!System.IO.File.Exists(path))
                {
                    return null;
                }

                XElement? root = XDocument.Load(path).Root;
                if (root == null)
                {
                    return null;
                }

                var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (XElement element in root.Elements())
                {
                    texts[element.Name.LocalName] = element.Value;
                }

                return texts;
            }
        }
        catch (Exception ex)
        {
            DebugLog("Could not read " + fileName + " for the command words: " + ex.Message);
        }

        return null;
    }
}