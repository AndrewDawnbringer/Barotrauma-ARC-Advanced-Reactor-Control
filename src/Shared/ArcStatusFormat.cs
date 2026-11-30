using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ARC;

/// <summary>
/// Terminal status / help / table layout. Vanilla Terminal.ShowOnDisplay
/// already runs RichString.Rich on every line, so the game's
/// ‖color:#RRGGBB‖…‖color:end‖ markup is used for tones. UseMonospaceFont
/// is a first-class Terminal property and is turned on in the item XML.
/// </summary>
internal static class ArcStatusFormat
{
    internal const int MaxLineLength = 200;

    // U+2016 DOUBLE VERTICAL LINE — the game's RichString color tag.
    private const string TagOpen = "\u2016color:";
    private const string TagClose = "\u2016";
    private const string TagEnd = "\u2016color:end\u2016";

    internal enum Tone
    {
        Normal,
        Ok,
        Warn,
        Error
    }

    internal static string Colorize(string text, Tone tone)
    {
        if (string.IsNullOrEmpty(text) || tone == Tone.Normal)
        {
            return text;
        }

        string hex = tone switch
        {
            Tone.Ok => "#33CC33",
            Tone.Warn => "#FFD800",
            Tone.Error => "#FF3333",
            _ => ""
        };
        return TagOpen + hex + TagClose + text + TagEnd;
    }

    internal static string Header(string title)
    {
        return "== " + title + " ==";
    }

    internal static string Separator()
    {
        return "----------------";
    }

    internal static string LabelLine(string label, string value, int labelWidth, Tone tone = Tone.Normal)
    {
        string padded = label.PadRight(Math.Max(labelWidth, label.Length));
        return padded + " : " + Colorize(value, tone);
    }

    internal static int LabelWidth(IEnumerable<string> labels)
    {
        int w = 0;
        foreach (string label in labels)
        {
            if (label.Length > w)
            {
                w = label.Length;
            }
        }
        return w;
    }

    internal static void AppendBlank(StringBuilder sb)
    {
        sb.Append('\n');
    }

    internal static void AppendGroup(StringBuilder sb, string? title, IReadOnlyList<(string Label, string Value, Tone Tone)> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        if (sb.Length > 0 && sb[^1] != '\n')
        {
            sb.Append('\n');
        }
        else if (sb.Length > 0)
        {
            sb.Append('\n');
        }

        if (!string.IsNullOrEmpty(title))
        {
            sb.AppendLine("-- " + title + " --");
        }

        int width = LabelWidth(Labels(rows));
        foreach (var row in rows)
        {
            sb.AppendLine(LabelLine(row.Label, row.Value, width, row.Tone));
        }
    }

    private static IEnumerable<string> Labels(IReadOnlyList<(string Label, string Value, Tone Tone)> rows)
    {
        foreach (var row in rows)
        {
            yield return row.Label;
        }
    }

    internal static string AsciiTable(string? title, string[] headers, IReadOnlyList<string[]> rows)
    {
        int cols = headers.Length;
        int[] widths = new int[cols];
        for (int c = 0; c < cols; c++)
        {
            widths[c] = headers[c].Length;
        }

        foreach (string[] row in rows)
        {
            for (int c = 0; c < cols && c < row.Length; c++)
            {
                if (row[c].Length > widths[c])
                {
                    widths[c] = row[c].Length;
                }
            }
        }

        string rule = BuildRule(widths);
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(title))
        {
            sb.AppendLine(Header(title));
        }

        sb.AppendLine(rule);
        sb.AppendLine(BuildRow(headers, widths));
        sb.AppendLine(rule);
        foreach (string[] row in rows)
        {
            sb.AppendLine(BuildRow(row, widths));
        }

        sb.Append(rule);
        return sb.ToString();
    }

    private static string BuildRule(int[] widths)
    {
        var sb = new StringBuilder();
        sb.Append('+');
        for (int i = 0; i < widths.Length; i++)
        {
            sb.Append('-', widths[i] + 2);
            sb.Append('+');
        }

        return sb.ToString();
    }

    private static string BuildRow(string[] cells, int[] widths)
    {
        var sb = new StringBuilder();
        sb.Append('|');
        for (int i = 0; i < widths.Length; i++)
        {
            string cell = i < cells.Length ? cells[i] : "";
            sb.Append(' ');
            sb.Append(cell.PadRight(widths[i]));
            sb.Append(' ');
            sb.Append('|');
        }

        return sb.ToString();
    }

    /// <summary>
    /// A fixed alignment sample so the monospace font can be judged even
    /// when no reactor is wired. Includes narrow and wide glyphs.
    /// </summary>
    internal static string AlignmentTest()
    {
        var sb = new StringBuilder();
        sb.AppendLine(Header(ArcTerminal.T("arc.tabletest.title")));
        sb.AppendLine(Separator());
        sb.AppendLine(ArcTerminal.T("arc.tabletest.note"));
        AppendBlank(sb);
        sb.AppendLine("11111111112222222222333333333344444444445555555555");
        sb.AppendLine("12345678901234567890123456789012345678901234567890");
        sb.AppendLine("iiiiiiiiiiIIIIIIIIII WWWWWWWWWW 0000000000");
        sb.AppendLine("..........---------- ========== ##########");
        AppendBlank(sb);
        sb.Append(AsciiTable(
            null,
            new[] { "Col A", "Col B", "Num", "Note" },
            new[]
            {
                new[] { "iiiii", "WWWWW", "1", "narrow / wide" },
                new[] { "Hello", "World", "42", "latin" },
                new[] { "Hasadas", "Homerseklet", "48", "no accents" },
                new[] { "R1 OK", "100%", "0", "rod sample" }
            }));
        return sb.ToString();
    }

    internal static string OnOff(bool on) => on ? "on" : "off";
}