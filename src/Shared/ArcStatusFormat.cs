using System;
using System.Collections.Generic;
using System.Text;

namespace ARC;

/// <summary>
/// One piece of a value: plain text plus the tone it is painted with. Text is
/// kept plain until the very last step so padding never counts colour tags.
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
/// One "label : value" line of a group. A stacked row (Row.List) has several
/// values, for example the missing wires: each value gets a line of its own
/// under the first one, so there is one datum per line.
/// </summary>
internal readonly struct Row
{
    internal Row(string label, params Cell[] value)
        : this(label, false, value)
    {
    }

    private Row(string label, bool stacked, Cell[] value)
    {
        Label = label ?? "";
        Value = value ?? Array.Empty<Cell>();
        Stacked = stacked;
    }

    internal string Label { get; }

    internal Cell[] Value { get; }

    internal bool Stacked { get; }

    internal static Row Of(string label, string value, ArcStatusFormat.Tone tone = ArcStatusFormat.Tone.Normal)
    {
        return new Row(label, new Cell(value, tone));
    }

    internal static Row List(string label, params Cell[] values)
    {
        return new Row(label, true, values);
    }
}

/// <summary>
/// How an output is laid out: the measured width, whether colour tags are
/// written, and whether the label column is padded. Radio chat uses a
/// proportional font, so its labels are not padded (compact form).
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

    internal bool Compact => ForceCompact || Width < ArcStatusFormat.MinAlignedWidth;

    internal static Layout Terminal(int width)
    {
        int clamped = Math.Max(1, Math.Min(width, ArcStatusFormat.MaxLineLength));
        return new Layout(clamped, true, false);
    }

    /// <summary>The chat box renders the same colour tags, so radio replies keep their tones.</summary>
    internal static Layout Radio => new Layout(ArcStatusFormat.RadioWidth, true, true);
}

/// <summary>
/// Terminal output layout: groups of aligned "label : value" lines with full
/// words (the pre-0.0.11 style), wrapped on words to the measured width, and
/// coloured with the game's RichString markup. Vanilla Terminal.ShowOnDisplay
/// runs RichString.Rich on every line, so ‖color:#RRGGBB‖…‖color:end‖ works.
/// UseMonospaceFont is turned on in the item XML. Terminal.TextColor is never
/// written. The table renderer of 0.0.11 / 0.0.12 was removed in 0.0.13; its
/// measurements are kept in docs/TABLE-MEASUREMENTS.md.
/// </summary>
internal static class ArcStatusFormat
{
    /// <summary>One history line / chat message: the game's chat-message limit.</summary>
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

    /// <summary>Below this width the label column is not padded (compact form).</summary>
    internal const int MinAlignedWidth = 24;

    /// <summary>Smallest value column next to a padded label column.</summary>
    private const int MinValueWidth = 10;

    internal const int DefaultPrefixLength = 5;
    internal const int RadioWidth = 80;

    // U+2016 DOUBLE VERTICAL LINE: the game's RichString tag character.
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

    private static string? HexOf(Tone tone)
    {
        return tone switch
        {
            Tone.Ok => "#33CC33",
            Tone.Warn => "#FFD800",
            Tone.Error => "#FF3333",
            Tone.Header => "#66CCFF",
            _ => null
        };
    }

    private static string PaintHex(string text, string? hex)
    {
        return string.IsNullOrEmpty(text) || hex == null ? text : TagOpen + hex + TagClose + text + TagEnd;
    }

    internal static string Colorize(string text, Tone tone)
    {
        return PaintHex(text, HexOf(tone));
    }

    internal static string Paint(string text, Tone tone, bool color)
    {
        return color ? Colorize(text, tone) : text;
    }

    /// <summary>Removes the tags so a string can be measured or sent as plain text.</summary>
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

    /// <summary>
    /// A history line may not be longer than 200 characters including the
    /// colour tags (vanilla splits longer ones on spaces in multiplayer, which
    /// would break a tag). If the tags push it over, the line is sent plain.
    /// </summary>
    internal static string FitRaw(string line)
    {
        return line.Length > MaxLineLength ? StripTags(line) : line;
    }

    // ----- words and wrapping -----

    private readonly struct Word
    {
        internal Word(string text, string? hex)
        {
            Text = text;
            Hex = hex;
        }

        internal string Text { get; }

        internal string? Hex { get; }
    }

    private static void AddWords(List<Word> words, string text, string? hex)
    {
        foreach (string word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            words.Add(new Word(word, hex));
        }
    }

    /// <summary>
    /// Greedy word wrap. A word longer than the width is split. Continuation
    /// lines start with <paramref name="indent"/> spaces. Consecutive words of
    /// the same tone share one colour tag, so a line carries few tags.
    /// </summary>
    private static List<string> WrapWords(List<Word> words, int width, bool color, int indent)
    {
        width = Math.Max(1, width);
        indent = Math.Max(0, Math.Min(indent, width - 1));
        var lines = new List<string>();
        var line = new List<Word>();
        int len = 0;
        int start = 0;

        void Flush()
        {
            lines.Add(Render(line, start, color));
            line.Clear();
            start = indent;
            len = start;
        }

        foreach (Word word in words)
        {
            string rest = word.Text;
            while (rest.Length > 0)
            {
                int lead = line.Count > 0 ? 1 : 0;
                if (len + lead + rest.Length <= width)
                {
                    line.Add(new Word(rest, word.Hex));
                    len += lead + rest.Length;
                    rest = "";
                }
                else if (line.Count > 0)
                {
                    Flush();
                }
                else
                {
                    int take = Math.Max(1, Math.Min(width - len, rest.Length));
                    line.Add(new Word(rest.Substring(0, take), word.Hex));
                    rest = rest.Substring(take);
                    Flush();
                }
            }
        }

        if (line.Count > 0 || lines.Count == 0)
        {
            lines.Add(Render(line, start, color));
        }

        return lines;
    }

    private static string Render(List<Word> line, int indent, bool color)
    {
        var sb = new StringBuilder();
        sb.Append(' ', indent);
        int i = 0;
        while (i < line.Count)
        {
            string? hex = color ? line[i].Hex : null;
            var run = new StringBuilder(line[i].Text);
            int j = i + 1;
            while (j < line.Count && (color ? line[j].Hex : null) == hex)
            {
                run.Append(' ').Append(line[j].Text);
                j++;
            }

            if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append(PaintHex(run.ToString(), hex));
            i = j;
        }

        return sb.ToString();
    }

    /// <summary>Word-wrap plain text. Existing newlines start a new paragraph.</summary>
    internal static List<string> WrapParagraph(string text, int maxWidth)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(text))
        {
            lines.Add("");
            return lines;
        }

        foreach (string paragraph in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var words = new List<Word>();
            AddWords(words, paragraph, null);
            lines.AddRange(WrapWords(words, maxWidth, false, 0));
        }

        return lines;
    }

    /// <summary>A wrapped paragraph painted in one tone, one string per line.</summary>
    internal static List<string> Wrapped(string text, Tone tone, Layout lay)
    {
        var lines = new List<string>();
        foreach (string paragraph in (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var words = new List<Word>();
            AddWords(words, paragraph, HexOf(tone));
            lines.AddRange(WrapWords(words, lay.Width, lay.Color, 0));
        }

        return lines;
    }

    /// <summary>
    /// Wraps one already coloured line (any ‖color:…‖ markup) on words so no
    /// piece is wider than <paramref name="width"/>. Lines that fit are
    /// returned unchanged. Leading spaces are kept as the continuation indent.
    /// </summary>
    internal static List<string> WrapTagged(string line, int width)
    {
        if (string.IsNullOrEmpty(line) || VisibleLength(line) <= width)
        {
            return new List<string> { line ?? "" };
        }

        var words = new List<Word>();
        string? hex = null;
        var text = new StringBuilder();
        int i = 0;
        while (i < line.Length)
        {
            if (line[i] == TagChar)
            {
                int close = line.IndexOf(TagChar, i + 1);
                if (close > i)
                {
                    AddWords(words, text.ToString(), hex);
                    text.Clear();
                    string tag = line.Substring(i + 1, close - i - 1);
                    if (tag.StartsWith("color:", StringComparison.Ordinal))
                    {
                        string value = tag.Substring("color:".Length);
                        hex = value == "end" ? null : value;
                    }

                    i = close + 1;
                    continue;
                }
            }

            text.Append(line[i]);
            i++;
        }

        AddWords(words, text.ToString(), hex);
        string plain = StripTags(line);
        int lead = plain.Length - plain.TrimStart(' ').Length;
        if (lead > width / 2)
        {
            lead = 0;
        }

        List<string> wrapped = WrapWords(words, width - lead, true, lead);
        if (lead > 0 && wrapped.Count > 0)
        {
            wrapped[0] = new string(' ', lead) + wrapped[0];
        }

        return wrapped;
    }

    // ----- titles and groups -----

    /// <summary>"== TITLE ==" in the header tone.</summary>
    internal static List<string> Title(string title, Layout lay)
    {
        return Wrapped("== " + title + " ==", Tone.Header, lay);
    }

    /// <summary>"-- Section --" in the header tone.</summary>
    internal static List<string> Section(string title, Layout lay)
    {
        return Wrapped("-- " + title + " --", Tone.Header, lay);
    }

    /// <summary>
    /// A group of "label : value" lines. On the terminal the labels are padded
    /// to one fixed column (full words, a long label wraps inside its column)
    /// and the values wrap on words in theirs. Below 24 characters, when the
    /// value column would be too narrow, and on the radio, every row is a
    /// compact "label : value" paragraph with a two-space hanging indent.
    /// </summary>
    internal static List<string> Group(string? title, IReadOnlyList<Row> rows, Layout lay)
    {
        var lines = new List<string>();
        if (!string.IsNullOrEmpty(title))
        {
            lines.AddRange(Section(title!, lay));
        }

        int width = Math.Max(1, lay.Width);
        int labelWidth = 0;
        foreach (Row row in rows)
        {
            labelWidth = Math.Max(labelWidth, row.Label.Length);
        }

        int maxLabel = Math.Max(1, (width - 3) / 2);
        labelWidth = Math.Min(labelWidth, maxLabel);
        int valueWidth = width - labelWidth - 3;
        bool compact = lay.Compact || valueWidth < MinValueWidth;

        foreach (Row row in rows)
        {
            if (row.Stacked && row.Value.Length > 1)
            {
                AddStackedRow(lines, row, compact, width, labelWidth, valueWidth, lay.Color);
                continue;
            }

            List<Word> value = ValueWords(row, compact ? width - 2 : valueWidth);
            if (compact)
            {
                var words = new List<Word>();
                AddWords(words, row.Label, null);
                words.Add(new Word(":", null));
                words.AddRange(value);
                lines.AddRange(WrapWords(words, width, lay.Color, 2));
                continue;
            }

            List<string> labelLines = WrapParagraph(row.Label, labelWidth);
            List<string> valueLines = value.Count == 0 ? new List<string> { "" } : WrapWords(value, valueWidth, lay.Color, 0);
            int count = Math.Max(labelLines.Count, valueLines.Count);
            for (int i = 0; i < count; i++)
            {
                string label = (i < labelLines.Count ? labelLines[i] : "").PadRight(labelWidth);
                string sep = i == 0 ? " : " : "   ";
                string val = i < valueLines.Count ? valueLines[i] : "";
                lines.Add((label + sep + val).TrimEnd());
            }
        }

        return lines;
    }

    /// <summary>One value per line: the first next to the label, the others below it.</summary>
    private static void AddStackedRow(List<string> lines, Row row, bool compact, int width, int labelWidth, int valueWidth, bool color)
    {
        if (compact)
        {
            var head = new List<Word>();
            AddWords(head, row.Label, null);
            head.Add(new Word(":", null));
            head.AddRange(CellWords(row.Value[0], width - 2));
            lines.AddRange(WrapWords(head, width, color, 2));
            for (int i = 1; i < row.Value.Length; i++)
            {
                foreach (string piece in WrapWords(CellWords(row.Value[i], width - 2), width - 2, color, 0))
                {
                    lines.Add("  " + piece);
                }
            }

            return;
        }

        List<string> labelLines = WrapParagraph(row.Label, labelWidth);
        var valueLines = new List<string>();
        foreach (Cell cell in row.Value)
        {
            valueLines.AddRange(WrapWords(CellWords(cell, valueWidth), valueWidth, color, 0));
        }

        int count = Math.Max(labelLines.Count, valueLines.Count);
        for (int i = 0; i < count; i++)
        {
            string label = (i < labelLines.Count ? labelLines[i] : "").PadRight(labelWidth);
            string sep = i == 0 ? " : " : "   ";
            string val = i < valueLines.Count ? valueLines[i] : "";
            lines.Add((label + sep + val).TrimEnd());
        }
    }

    private static List<Word> CellWords(Cell cell, int width)
    {
        var words = new List<Word>();
        string text = cell.Text.Trim();
        if (text.Length > 0 && text.Length <= Math.Min(KeepWholeLength, width - 1) && text.IndexOf('\n') < 0)
        {
            words.Add(new Word(text, HexOf(cell.Tone)));
        }
        else
        {
            AddWords(words, text, HexOf(cell.Tone));
        }

        return words;
    }

    /// <summary>A short piece ("Fission 33 %", "Rod 2: empty") is never split over two lines.</summary>
    private const int KeepWholeLength = 24;

    private static List<Word> ValueWords(Row row, int width)
    {
        var words = new List<Word>();
        for (int i = 0; i < row.Value.Length; i++)
        {
            int before = words.Count;
            string text = row.Value[i].Text.Trim();
            if (text.Length > 0 && text.Length <= Math.Min(KeepWholeLength, width - 1) && text.IndexOf('\n') < 0)
            {
                words.Add(new Word(text, HexOf(row.Value[i].Tone)));
            }
            else
            {
                AddWords(words, text, HexOf(row.Value[i].Tone));
            }

            if (i < row.Value.Length - 1 && words.Count > before)
            {
                // Pieces are separated by a comma glued to the last word.
                Word last = words[words.Count - 1];
                words[words.Count - 1] = new Word(last.Text + ",", last.Hex);
            }
        }

        return words;
    }

    /// <summary>
    /// Fixed columns with full-word headers and no borders, used only when a
    /// list of groups would not fit the line budget (three or more reactors).
    /// Returns null if the columns do not fit the width (the caller keeps the
    /// groups) or the layout is compact.
    /// </summary>
    internal static List<string>? Columns(IReadOnlyList<string> headers, IReadOnlyList<Cell[]> rows, Layout lay)
    {
        if (lay.Compact || headers.Count == 0)
        {
            return null;
        }

        int[] widths = new int[headers.Count];
        for (int c = 0; c < headers.Count; c++)
        {
            widths[c] = headers[c].Length;
        }

        foreach (Cell[] row in rows)
        {
            for (int c = 0; c < widths.Length && c < row.Length; c++)
            {
                widths[c] = Math.Max(widths[c], row[c].Text.Length);
            }
        }

        int total = 0;
        foreach (int w in widths)
        {
            total += w;
        }

        total += 2 * (widths.Length - 1);
        if (total > lay.Width)
        {
            return null;
        }

        var lines = new List<string>();
        var head = new StringBuilder();
        for (int c = 0; c < headers.Count; c++)
        {
            head.Append(c == headers.Count - 1 ? headers[c] : headers[c].PadRight(widths[c] + 2));
        }

        lines.Add(Paint(head.ToString().TrimEnd(), Tone.Header, lay.Color));
        foreach (Cell[] row in rows)
        {
            var sb = new StringBuilder();
            for (int c = 0; c < widths.Length; c++)
            {
                Cell cell = c < row.Length ? row[c] : new Cell("");
                sb.Append(Paint(cell.Text, cell.Tone, lay.Color));
                if (c < widths.Length - 1)
                {
                    sb.Append(' ', widths[c] - cell.Text.Length + 2);
                }
            }

            lines.Add(sb.ToString().TrimEnd());
        }

        return lines;
    }

    // ----- radio messages -----

    /// <summary>
    /// Packs reply lines into as few chat messages as possible: lines joined
    /// with a line break, each message at most <paramref name="maxLength"/>
    /// characters including the colour tags. Blank lines are dropped (radio
    /// replies are compact). If the plain text needs fewer messages than the
    /// coloured one, the plain text is sent: fewer messages to scroll beats
    /// colour. A line is never split here; WriteLine keeps each within 200.
    /// </summary>
    internal static List<string> PackMessages(IEnumerable<string> lines, int maxLength)
    {
        var kept = new List<string>();
        foreach (string raw in lines)
        {
            string line = (raw ?? "").TrimEnd();
            if (StripTags(line).Trim().Length > 0)
            {
                kept.Add(line);
            }
        }

        List<string> colored = Pack(kept, maxLength, plain: false);
        List<string> plain = Pack(kept, maxLength, plain: true);
        return plain.Count < colored.Count ? plain : colored;
    }

    private static List<string> Pack(List<string> lines, int maxLength, bool plain)
    {
        var messages = new List<string>();
        var current = new StringBuilder();
        foreach (string raw in lines)
        {
            string line = plain ? StripTags(raw) : raw;
            if (line.Length > maxLength)
            {
                line = StripTags(line);
            }

            if (line.Length > maxLength)
            {
                line = line.Substring(0, maxLength);
            }

            if (current.Length > 0 && current.Length + 1 + line.Length > maxLength)
            {
                messages.Add(current.ToString());
                current.Clear();
            }

            if (current.Length > 0)
            {
                current.Append('\n');
            }

            current.Append(line);
        }

        if (current.Length > 0)
        {
            messages.Add(current.ToString());
        }

        return messages;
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

        List<string> notice = Wrapped(cutNotice, Tone.Warn, lay);
        int keep = Math.Max(0, limit - notice.Count);
        var clamped = lines.GetRange(0, keep);
        clamped.AddRange(notice);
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
}

/// <summary>
/// Looks up a locale key and replaces {name} placeholders. ArcTerminal.T has
/// this exact shape; tests supply their own.
/// </summary>
internal delegate string Translate(string key, params (string Name, string Value)[] vars);
