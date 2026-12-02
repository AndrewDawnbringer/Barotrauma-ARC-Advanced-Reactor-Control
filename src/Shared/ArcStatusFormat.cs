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
    internal const int PreferredMaxLines = 50;
    internal const int MinTableWidth = 24;
    internal const int DefaultPrefixLength = 5;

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

    internal static string AsciiTable(string? title, string[] headers, IReadOnlyList<string[]> rows, int maxWidth = MaxLineLength)
    {
        if (maxWidth < MinTableWidth)
        {
            return CompactTable(title, headers, rows, Math.Max(1, maxWidth));
        }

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

        ShrinkWidths(widths, maxWidth);
        if (TableWidth(widths) > maxWidth)
        {
            return CompactTable(title, headers, rows, maxWidth);
        }

        string rule = BuildRule(widths);
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(title))
        {
            sb.AppendLine(Fit(Header(title), maxWidth));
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

    internal static int TableWidth(int[] widths)
    {
        int total = 1;
        for (int i = 0; i < widths.Length; i++)
        {
            total += widths[i] + 3;
        }

        return total;
    }

    internal static void ShrinkWidths(int[] widths, int maxWidth)
    {
        const int minCol = 3;
        while (TableWidth(widths) > maxWidth)
        {
            int widest = 0;
            for (int i = 1; i < widths.Length; i++)
            {
                if (widths[i] > widths[widest])
                {
                    widest = i;
                }
            }

            if (widths[widest] <= minCol)
            {
                break;
            }

            widths[widest]--;
        }
    }

    internal static string CompactTable(string? title, string[] headers, IReadOnlyList<string[]> rows, int maxWidth)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(title))
        {
            sb.AppendLine(Fit(Header(title), maxWidth));
        }

        int labelWidth = 0;
        foreach (string[] row in rows)
        {
            if (row.Length > 0 && row[0].Length > labelWidth)
            {
                labelWidth = row[0].Length;
            }
        }

        if (headers.Length > 0 && headers[0].Length > labelWidth)
        {
            labelWidth = headers[0].Length;
        }

        foreach (string[] row in rows)
        {
            string label = row.Length > 0 ? row[0] : "";
            string value = row.Length > 1 ? string.Join(" ", row, 1, row.Length - 1) : "";
            sb.AppendLine(Fit(LabelLine(label, value, labelWidth), maxWidth));
        }

        return sb.ToString().TrimEnd('\r', '\n');
    }

    internal static string Fit(string line, int maxWidth)
    {
        if (maxWidth <= 0)
        {
            return "";
        }

        return line.Length <= maxWidth ? line : line.Substring(0, maxWidth);
    }

    /// <summary>
    /// Word-wrap <paramref name="text"/> so no returned line exceeds
    /// <paramref name="maxWidth"/>. Existing newlines start a new paragraph.
    /// Words longer than the width are split.
    /// </summary>
    internal static List<string> WrapParagraph(string text, int maxWidth)
    {
        var lines = new List<string>();
        if (maxWidth <= 0)
        {
            return lines;
        }

        if (string.IsNullOrEmpty(text))
        {
            lines.Add("");
            return lines;
        }

        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] paragraphs = normalized.Split('\n');

        for (int p = 0; p < paragraphs.Length; p++)
        {
            string paragraph = paragraphs[p].Trim();
            if (paragraph.Length == 0)
            {
                lines.Add("");
                continue;
            }

            string[] words = paragraph.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var line = new StringBuilder();
            foreach (string word in words)
            {
                int index = 0;
                while (index < word.Length)
                {
                    int take = Math.Min(maxWidth, word.Length - index);
                    string piece = word.Substring(index, take);
                    index += take;
                    if (line.Length == 0)
                    {
                        line.Append(piece);
                    }
                    else if (line.Length + 1 + piece.Length <= maxWidth)
                    {
                        line.Append(' ');
                        line.Append(piece);
                    }
                    else
                    {
                        lines.Add(line.ToString());
                        line.Clear();
                        line.Append(piece);
                    }
                }
            }

            if (line.Length > 0)
            {
                lines.Add(line.ToString());
            }
        }

        return lines;
    }

    /// <summary>
    /// A ruler so the in-game terminal width (wrap / clip) can be read off
    /// the screen. Lines are exactly N characters of our text; the Terminal
    /// still prefixes each displayed line with LineStartSymbol (ARC&gt; ).
    /// </summary>
    internal static string WidthRuler(int computedWidth, int hardCap, int prefixLength)
    {
        // The numbered ruler is exactly the computed max width so it does not
        // wrap. Marker lines of max and max+1 show the wrap point. Do not Fit
        // those lines: they must keep their exact lengths.
        int width = Math.Max(1, Math.Min(hardCap, computedWidth));
        var sb = new StringBuilder();
        sb.AppendLine(Fit(Header("Width test"), width));
        sb.AppendLine(Fit(
            "Computed max=" + width + " chars (prefix " + prefixLength + ", hard cap " + hardCap + ").",
            width));
        sb.AppendLine(Fit("The terminal prefixes every line.", width));
        sb.AppendLine(Fit("Columns are numbered every 10.", width));
        sb.AppendLine(BuildTensLine(width));
        sb.AppendLine(BuildOnesLine(width));
        sb.AppendLine(BuildCountedLine(width));
        sb.AppendLine(BuildCountedLine(width + 1));

        return sb.ToString().TrimEnd();
    }

    internal static string BuildTensLine(int span)
    {
        var chars = new char[span];
        for (int i = 0; i < span; i++)
        {
            chars[i] = ' ';
        }

        for (int col = 10; col <= span; col += 10)
        {
            string label = (col / 10).ToString();
            int start = col - label.Length;
            if (start < 0)
            {
                start = 0;
            }

            for (int i = 0; i < label.Length && start + i < span; i++)
            {
                chars[start + i] = label[i];
            }
        }

        return new string(chars);
    }

    internal static string BuildOnesLine(int span)
    {
        var chars = new char[span];
        for (int i = 0; i < span; i++)
        {
            chars[i] = (char)('0' + ((i + 1) % 10));
        }

        return new string(chars);
    }

    /// <summary>
    /// A line of exactly <paramref name="length"/> characters (0-9 repeating).
    /// </summary>
    internal static string BuildCountedLine(int length)
    {
        if (length <= 0)
        {
            return "";
        }

        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            chars[i] = (char)('0' + ((i + 1) % 10));
        }

        return new string(chars);
    }

    internal static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        int count = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                count++;
            }
        }

        if (text.EndsWith("\n", StringComparison.Ordinal))
        {
            count--;
        }

        return count;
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
            if (cell.Length > widths[i])
            {
                cell = cell.Substring(0, widths[i]);
            }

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
    internal static string AlignmentTest(int maxWidth = MaxLineLength)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Fit(Header(ArcTerminal.T("arc.tabletest.title")), maxWidth));
        sb.AppendLine(Fit(Separator(), maxWidth));
        foreach (string noteLine in WrapParagraph(ArcTerminal.T("arc.tabletest.note"), maxWidth))
        {
            sb.AppendLine(Fit(noteLine, maxWidth));
        }
        AppendBlank(sb);
        sb.AppendLine(Fit("11111111112222222222333333333344444444445555555555", maxWidth));
        sb.AppendLine(Fit("12345678901234567890123456789012345678901234567890", maxWidth));
        sb.AppendLine(Fit("iiiiiiiiiiIIIIIIIIII WWWWWWWWWW 0000000000", maxWidth));
        sb.AppendLine(Fit("..........---------- ========== ##########", maxWidth));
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
            },
            maxWidth));
        return sb.ToString();
    }

    internal static string OnOff(bool on) => on ? "on" : "off";
}