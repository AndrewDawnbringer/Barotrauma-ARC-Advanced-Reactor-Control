using System;
using System.Collections.Generic;
using System.Text;

namespace ARC;

/// <summary>
/// One table cell: plain text plus the tone it is painted with. Text is kept
/// plain until the very last step so padding never counts colour tags.
/// </summary>
internal readonly struct Cell
{
    internal Cell(string? text, ArcStatusFormat.Tone tone = ArcStatusFormat.Tone.Normal)
    {
        Text = text ?? "";
        Tone = tone;
    }

    internal string Text { get; }

    internal ArcStatusFormat.Tone Tone { get; }

    public static implicit operator Cell(string text) => new Cell(text);
}

/// <summary>
/// How an output is laid out: the measured width, whether colour tags are
/// written, and whether tables are forced to the compact "label : value" form
/// (radio chat is not monospaced, so it never gets ASCII tables).
/// </summary>
internal readonly struct Layout
{
    internal Layout(int width, bool color, bool forceCompact)
    {
        Width = width;
        Color = color;
        ForceCompact = forceCompact;
    }

    internal int Width { get; }

    internal bool Color { get; }

    internal bool ForceCompact { get; }

    internal bool Compact => ForceCompact || Width < ArcStatusFormat.MinTableWidth;

    internal static Layout Terminal(int width)
    {
        int clamped = Math.Max(1, Math.Min(width, ArcStatusFormat.MaxLineLength));
        return new Layout(clamped, true, false);
    }

    internal static Layout Radio => new Layout(ArcStatusFormat.RadioWidth, false, true);
}

/// <summary>
/// Terminal table / colour layout. Vanilla Terminal.ShowOnDisplay already runs
/// RichString.Rich on every line, so the game's color markup is used for tones.
/// UseMonospaceFont is a first-class Terminal property and is turned on in the
/// item XML. Terminal.TextColor is never written.
/// </summary>
internal static class ArcStatusFormat
{
    internal const int MaxLineLength = 200;

    /// <summary>Aim: every command output is at most this many lines.</summary>
    internal const int TargetMaxLines = 40;

    /// <summary>Hard limit per output (never more than the history cap).</summary>
    internal const int HardMaxLines = 50;

    /// <summary>
    /// Lines the terminal history of an ARC terminal really keeps: 150 when the
    /// cap patch is active, otherwise the vanilla 60. Only the cap-based logic
    /// follows this; the 40 / 50 line budget above stays as it is.
    /// </summary>
    internal static int HistoryCap => ArcHistoryLimit.EffectiveCap;
    internal const int MinTableWidth = 24;
    internal const int DefaultPrefixLength = 5;
    internal const int RadioWidth = 80;

    // U+2016 DOUBLE VERTICAL LINE: the game's RichString color tag.
    private const char TagChar = '\u2016';
    private const string TagOpen = "\u2016color:";
    private const string TagClose = "\u2016";
    private const string TagEnd = "\u2016color:end\u2016";

    internal enum Tone
    {
        Normal,
        Ok,
        Warn,
        Error,
        Header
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
            Tone.Header => "#66CCFF",
            _ => ""
        };
        return TagOpen + hex + TagClose + text + TagEnd;
    }

    internal static string Paint(string text, Tone tone, bool color)
    {
        return color ? Colorize(text, tone) : text;
    }

    /// <summary>Removes the colour tags so a string can be measured or sent as plain text.</summary>
    internal static string StripTags(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf(TagChar) < 0)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == TagChar)
            {
                int close = text.IndexOf(TagChar, i + 1);
                if (close > i)
                {
                    i = close + 1;
                    continue;
                }
            }

            sb.Append(text[i]);
            i++;
        }

        return sb.ToString();
    }

    internal static int VisibleLength(string text) => StripTags(text).Length;

    internal static string Header(string title)
    {
        return "== " + title + " ==";
    }

    internal static string Fit(string line, int maxWidth)
    {
        if (maxWidth <= 0)
        {
            return "";
        }

        return line.Length <= maxWidth ? line : line.Substring(0, maxWidth);
    }

    // ----- paragraphs -----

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

    /// <summary>A wrapped paragraph painted in one tone, one string per line.</summary>
    internal static List<string> Wrapped(string text, Tone tone, Layout lay)
    {
        var lines = new List<string>();
        foreach (string piece in WrapParagraph(text, Math.Max(1, lay.Width)))
        {
            lines.Add(Paint(piece, tone, lay.Color));
        }

        return lines;
    }

    // ----- tables -----

    /// <summary>
    /// An ASCII table that fits <paramref name="lay"/>.Width. Cells wrap on
    /// words (headers never do). If it cannot fit, a single-row table can be
    /// transposed into a two-column Field / Value table
    /// (<paramref name="transposeHeaders"/>), otherwise it falls back to compact
    /// "label : value" lines. A width below 24 is always compact.
    /// <paramref name="compactLabel"/> is prepended to the first cell in compact form.
    /// </summary>
    internal static List<string> Table(
        string? title,
        IReadOnlyList<Cell> headers,
        IReadOnlyList<Cell[]> rows,
        Layout lay,
        string compactLabel = "",
        IReadOnlyList<Cell>? transposeHeaders = null)
    {
        var lines = new List<string>();
        int width = Math.Max(1, lay.Width);
        if (!string.IsNullOrEmpty(title))
        {
            lines.Add(Paint(Fit(Header(title!), width), Tone.Header, lay.Color));
        }

        int cols = headers.Count;
        if (!lay.Compact && cols > 0)
        {
            int[] widths = new int[cols];
            int[] mins = new int[cols];
            for (int c = 0; c < cols; c++)
            {
                widths[c] = headers[c].Text.Length;
                mins[c] = headers[c].Text.Length;
            }

            foreach (Cell[] row in rows)
            {
                for (int c = 0; c < cols && c < row.Length; c++)
                {
                    string text = row[c].Text;
                    if (text.Length > widths[c])
                    {
                        widths[c] = text.Length;
                    }

                    int longest = LongestWord(text);
                    if (longest > mins[c])
                    {
                        mins[c] = longest;
                    }
                }
            }

            ShrinkWidths(widths, mins, width);
            if (TableWidth(widths) <= width)
            {
                RenderTable(lines, headers, rows, widths, lay);
                return lines;
            }

            if (transposeHeaders != null && rows.Count == 1 && cols > 2)
            {
                lines.AddRange(Table(null, transposeHeaders, Transpose(headers, rows[0]), lay));
                return lines;
            }
        }

        if (transposeHeaders != null && rows.Count == 1 && cols > 2)
        {
            foreach (Cell[] pair in Transpose(headers, rows[0]))
            {
                lines.AddRange(CompactRow(pair[0].Text, null, pair, headers, lay));
            }

            return lines;
        }

        foreach (Cell[] row in rows)
        {
            string label = (cols > 2 ? compactLabel : "") + (row.Length > 0 ? row[0].Text : "");
            lines.AddRange(CompactRow(label, row, row, headers, lay));
        }

        return lines;
    }

    private static List<Cell[]> Transpose(IReadOnlyList<Cell> headers, Cell[] row)
    {
        var list = new List<Cell[]>();
        for (int c = 0; c < headers.Count; c++)
        {
            Cell value = c < row.Length ? row[c] : new Cell("");
            list.Add(new[] { new Cell(headers[c].Text), value });
        }

        return list;
    }

    /// <summary>
    /// "label : value" (two columns) or "label : header value, header value"
    /// (more columns), word-wrapped with a two-space hanging indent.
    /// </summary>
    private static List<string> CompactRow(string label, Cell[]? wide, Cell[] row, IReadOnlyList<Cell> headers, Layout lay)
    {
        var words = new List<(string Text, Tone Tone)>();
        AddWords(words, label, Tone.Normal);
        words.Add((":", Tone.Normal));
        if (wide == null)
        {
            // Transposed pair: label is column 0, value is column 1.
            AddWords(words, row.Length > 1 ? row[1].Text : "", row.Length > 1 ? row[1].Tone : Tone.Normal);
        }
        else if (row.Length == 2)
        {
            AddWords(words, row[1].Text, row[1].Tone);
        }
        else
        {
            for (int c = 1; c < row.Length && c < headers.Count; c++)
            {
                AddWords(words, headers[c].Text, Tone.Normal);
                AddWords(words, row[c].Text, row[c].Tone);
                if (c < row.Length - 1 && c < headers.Count - 1)
                {
                    int last = words.Count - 1;
                    words[last] = (words[last].Text + ",", words[last].Tone);
                }
            }
        }

        return WrapWords(words, Math.Max(1, lay.Width), lay.Color, 2);
    }

    private static void AddWords(List<(string Text, Tone Tone)> words, string text, Tone tone)
    {
        foreach (string word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            words.Add((word, tone));
        }
    }

    private static List<string> WrapWords(List<(string Text, Tone Tone)> words, int width, bool color, int indent)
    {
        var lines = new List<string>();
        var sb = new StringBuilder();
        int len = 0;
        int start = 0;
        foreach ((string text, Tone tone) in words)
        {
            string w = text;
            while (w.Length > 0)
            {
                int lead = len > start ? 1 : 0;
                int room = width - len - lead;
                if (w.Length <= room)
                {
                    if (lead == 1)
                    {
                        sb.Append(' ');
                        len++;
                    }

                    sb.Append(Paint(w, tone, color));
                    len += w.Length;
                    w = "";
                }
                else if (len > start)
                {
                    lines.Add(sb.ToString());
                    sb.Clear();
                    start = Math.Min(indent, Math.Max(0, width - 1));
                    sb.Append(' ', start);
                    len = start;
                }
                else
                {
                    int take = Math.Max(1, width - len);
                    take = Math.Min(take, w.Length);
                    sb.Append(Paint(w.Substring(0, take), tone, color));
                    lines.Add(sb.ToString());
                    sb.Clear();
                    start = Math.Min(indent, Math.Max(0, width - 1));
                    sb.Append(' ', start);
                    len = start;
                    w = w.Substring(take);
                }
            }
        }

        if (len > start || lines.Count == 0)
        {
            lines.Add(sb.ToString());
        }

        return lines;
    }

    private static int LongestWord(string text)
    {
        int longest = 0;
        foreach (string word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.Length > longest)
            {
                longest = word.Length;
            }
        }

        return longest;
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

    /// <summary>Shrinks the widest shrinkable column until the table fits (or nothing can shrink).</summary>
    internal static void ShrinkWidths(int[] widths, int[] mins, int maxWidth)
    {
        while (TableWidth(widths) > maxWidth)
        {
            int pick = -1;
            for (int i = 0; i < widths.Length; i++)
            {
                if (widths[i] > mins[i] && (pick < 0 || widths[i] > widths[pick]))
                {
                    pick = i;
                }
            }

            if (pick < 0)
            {
                break;
            }

            widths[pick]--;
        }
    }

    private static void RenderTable(List<string> lines, IReadOnlyList<Cell> headers, IReadOnlyList<Cell[]> rows, int[] widths, Layout lay)
    {
        string rule = BuildRule(widths);
        lines.Add(rule);

        var headerPieces = new string[widths.Length];
        var headerTones = new Tone[widths.Length];
        for (int c = 0; c < widths.Length; c++)
        {
            headerPieces[c] = headers[c].Text;
            headerTones[c] = Tone.Header;
        }

        lines.Add(BuildRow(headerPieces, headerTones, widths, lay.Color));
        lines.Add(rule);
        foreach (Cell[] row in rows)
        {
            var wrapped = new List<string>[widths.Length];
            int height = 1;
            for (int c = 0; c < widths.Length; c++)
            {
                string text = c < row.Length ? row[c].Text : "";
                wrapped[c] = WrapParagraph(text, widths[c]);
                if (wrapped[c].Count > height)
                {
                    height = wrapped[c].Count;
                }
            }

            for (int k = 0; k < height; k++)
            {
                var pieces = new string[widths.Length];
                var tones = new Tone[widths.Length];
                for (int c = 0; c < widths.Length; c++)
                {
                    pieces[c] = k < wrapped[c].Count ? wrapped[c][k] : "";
                    tones[c] = c < row.Length ? row[c].Tone : Tone.Normal;
                }

                lines.Add(BuildRow(pieces, tones, widths, lay.Color));
            }
        }

        lines.Add(rule);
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

    /// <summary>
    /// Pads by visible length: each piece is padded plain, then only the text
    /// (never the spaces or the borders) is painted.
    /// </summary>
    private static string BuildRow(string[] pieces, Tone[] tones, int[] widths, bool color)
    {
        var sb = new StringBuilder();
        sb.Append('|');
        for (int i = 0; i < widths.Length; i++)
        {
            string piece = i < pieces.Length ? pieces[i] : "";
            if (piece.Length > widths[i])
            {
                piece = piece.Substring(0, widths[i]);
            }

            sb.Append(' ');
            sb.Append(Paint(piece, tones[i], color));
            sb.Append(' ', widths[i] - piece.Length);
            sb.Append(' ');
            sb.Append('|');
        }

        return sb.ToString();
    }

    // ----- line budget -----

    /// <summary>
    /// The terminal history keeps <see cref="HistoryCap"/> lines (60 without the
    /// cap patch). If an output is above the hard max (or the real cap, if that
    /// is lower), cut it and end it with a warning line so the head stays.
    /// </summary>
    internal static List<string> ClampLines(List<string> lines, string cutNotice, Layout lay)
    {
        int limit = Math.Min(HardMaxLines, HistoryCap);
        if (lines.Count <= limit)
        {
            return lines;
        }

        var clamped = lines.GetRange(0, limit - 1);
        clamped.Add(Paint(Fit(cutNotice, Math.Max(1, lay.Width)), Tone.Warn, lay.Color));
        return clamped;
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

    // ----- tabletest -----

    /// <summary>
    /// A ruler so the in-game terminal width (wrap / clip) can be read off
    /// the screen. Lines are exactly N characters of our text; the Terminal
    /// still prefixes each displayed line with LineStartSymbol (ARC&gt; ).
    /// </summary>
    internal static List<string> WidthRuler(int computedWidth, int hardCap, int prefixLength)
    {
        // The numbered ruler is exactly the computed max width so it does not
        // wrap. Marker lines of max and max+1 show the wrap point. Do not Fit
        // those lines: they must keep their exact lengths.
        int width = Math.Max(1, Math.Min(hardCap, computedWidth));
        return new List<string>
        {
            Fit(Header("Width test"), width),
            Fit("Computed max=" + width + " chars (prefix " + prefixLength + ", hard cap " + hardCap + ").", width),
            Fit("The terminal prefixes every line.", width),
            Fit("Columns are numbered every 10.", width),
            BuildTensLine(width),
            BuildOnesLine(width),
            BuildCountedLine(width),
            BuildCountedLine(width + 1)
        };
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

    /// <summary>A line of exactly <paramref name="length"/> characters (0-9 repeating).</summary>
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

    /// <summary>
    /// A fixed alignment sample so the monospace font and the colours can be
    /// judged even when no reactor is wired. Includes narrow and wide glyphs
    /// and one coloured row to prove padding ignores the colour tags.
    /// </summary>
    internal static List<string> AlignmentTest(Translate tr, Layout lay)
    {
        int width = Math.Max(1, lay.Width);
        var lines = new List<string>
        {
            Paint(Fit(Header(tr("arc.tabletest.title")), width), Tone.Header, lay.Color)
        };
        foreach (string noteLine in WrapParagraph(tr("arc.tabletest.note"), width))
        {
            lines.Add(Fit(noteLine, width));
        }

        lines.Add("");
        lines.Add(Fit("11111111112222222222333333333344444444445555555555", width));
        lines.Add(Fit("12345678901234567890123456789012345678901234567890", width));
        lines.Add(Fit("iiiiiiiiiiIIIIIIIIII WWWWWWWWWW 0000000000", width));
        lines.Add(Fit("..........---------- ========== ##########", width));
        lines.Add("");
        lines.AddRange(Table(
            null,
            new Cell[] { "Col A", "Col B", "Num", "Note" },
            new[]
            {
                new Cell[] { "iiiii", "WWWWW", "1", "narrow / wide" },
                new Cell[] { "Hello", "World", "42", "latin" },
                new Cell[] { "Hasadas", "Homerseklet", "48", "no accents" },
                new Cell[] { new Cell("OK", Tone.Ok), new Cell("WARN", Tone.Warn), new Cell("ERR", Tone.Error), "tones" }
            },
            lay));
        return lines;
    }
}

/// <summary>
/// Looks up a locale key and replaces {name} placeholders. ArcTerminal.T has
/// this exact shape; tests supply their own.
/// </summary>
internal delegate string Translate(string key, params (string Name, string Value)[] vars);
