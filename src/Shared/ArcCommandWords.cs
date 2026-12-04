using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ARC;

/// <summary>
/// SPEC 6.4: localized command words. The English command words always work;
/// the Hungarian ones (Texts/Hungarian.xml, "arc.kw.*" keys, comma-separated
/// alternatives) work too when the language is Hungarian. Words are matched
/// case- and accent-insensitively in any mix ("sugo", "súgo", "súgó"), and
/// every word is mapped to its English command before the command switch.
/// Pure (no game types), so the offline tests and the build check use it.
/// </summary>
internal sealed class ArcCommandWords
{
    internal static readonly string[] Commands =
    {
        "help", "status", "fuel", "log", "on", "off", "auto", "manual", "fission", "turbine", "limit", "battery",
        "hp", "restart", "autorestart", "fuelwarn", "cond", "overload", "pin", "lockdown", "radio", "alarm", "light", "cls"
    };

    internal static readonly string[] Values = { "on", "off", "auto", "test" };

    internal static readonly string[] BatteryOptions = { "prio", "charge", "reserve" };

    internal static readonly string[] PinOptions = { "set", "clear" };

    internal static readonly string[] Topics = { "control", "safety", "access", "alerts", "info" };

    private readonly Scope _commands;
    private readonly Scope _values;
    private readonly Scope _batteryFirst;
    private readonly Scope _pinFirst;
    private readonly Scope _helpArg;

    /// <param name="localWords">The words of a key in the local language (null or empty if none).</param>
    internal ArcCommandWords(Func<string, string?> localWords)
    {
        _commands = new Scope("command", Problems);
        _values = new Scope("value", Problems);
        _batteryFirst = new Scope("battery option", Problems);
        _pinFirst = new Scope("pin option", Problems);
        _helpArg = new Scope("help topic or command", Problems);

        foreach (string id in Commands)
        {
            _commands.Add(id, localWords("arc.kw." + id));
            _helpArg.Add(id, localWords("arc.kw." + id));
        }

        foreach (string id in Topics)
        {
            _helpArg.Add(id, localWords("arc.help.topic." + id));
        }

        foreach (string id in Values)
        {
            _values.Add(id, localWords("arc.kw.val." + id));
            _batteryFirst.Add(id, localWords("arc.kw.val." + id));
        }

        foreach (string id in BatteryOptions)
        {
            _batteryFirst.Add(id, localWords("arc.kw.battery." + id));
        }

        foreach (string id in PinOptions)
        {
            _pinFirst.Add(id, localWords("arc.kw.pin." + id));
        }
    }

    /// <summary>Two different commands (or options) folding to one word, in the same position.</summary>
    internal List<string> Problems { get; } = new();

    /// <summary>Lower case, accents removed (á to a, ő to o, ...).</summary>
    internal static string Fold(string word)
    {
        string decomposed = (word ?? "").Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    internal static IEnumerable<string> SplitWords(string? words)
    {
        if (string.IsNullOrWhiteSpace(words))
        {
            yield break;
        }

        foreach (string word in words.Split(','))
        {
            string w = word.Trim();
            if (w.Length > 0)
            {
                yield return w;
            }
        }
    }

    /// <summary>The English command and argument for a typed command and argument.</summary>
    internal (string Cmd, string? Arg) Translate(string cmd, string? arg)
    {
        string command = _commands.Find(cmd) ?? (cmd ?? "").ToLowerInvariant();
        if (arg == null)
        {
            return (command, null);
        }

        string[] tokens = arg.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            Scope scope = command switch
            {
                "help" => i == 0 ? _helpArg : _values,
                "battery" => i == 0 ? _batteryFirst : _values,
                "pin" => i == 0 ? _pinFirst : _values,
                _ => _values,
            };
            if (command == "pin" && i > 0)
            {
                continue; // the PIN digits
            }

            tokens[i] = scope.Find(tokens[i]) ?? tokens[i];
        }

        return (command, string.Join(" ", tokens));
    }

    private sealed class Scope
    {
        private readonly string _name;
        private readonly List<string> _problems;
        private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);

        internal Scope(string name, List<string> problems)
        {
            _name = name;
            _problems = problems;
        }

        internal void Add(string id, string? localWords)
        {
            Put(id, id);
            foreach (string word in SplitWords(localWords))
            {
                Put(word, id);
            }
        }

        private void Put(string word, string id)
        {
            string key = Fold(word);
            if (key.Length == 0)
            {
                return;
            }

            if (_map.TryGetValue(key, out string? other) && other != id)
            {
                _problems.Add(_name + " word \"" + key + "\" is both " + other + " and " + id);
                return;
            }

            _map[key] = id;
        }

        internal string? Find(string word)
        {
            return _map.TryGetValue(Fold(word), out string? id) ? id : null;
        }
    }
}