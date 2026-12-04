using System;
using System.Collections.Generic;
using System.Globalization;

namespace ARC;

internal enum RodState
{
    Empty,
    Low,
    Ok
}

internal sealed class RodInfo
{
    internal RodState State;
    internal float Percent;
}

internal sealed class ReactorInfo
{
    internal int Number;
    internal List<string> Missing = new();
    internal float Temperature;
    internal float Fission;
    internal float Turbine;
    internal float Fuel;
    internal float Condition;

    /// <summary>Four slots, or null when the reactor has no fuel container.</summary>
    internal RodInfo?[]? Rods;

    internal bool Wired => Missing.Count == 0;
}

internal sealed class BatteryInfo
{
    internal string Name = "";
    internal float Percent;
    internal bool OnGrid;
}

/// <summary>
/// Plain data for the status output, so the layout can be built (and its line
/// count measured) without any game objects.
/// </summary>
internal sealed class StatusModel
{
    internal bool MasterOn;
    internal bool AutoMode = true;
    internal bool HeatProtection = true;
    internal bool AutoRestart = true;
    internal bool HasPower = true;
    internal bool ProtectionLock;
    internal float? LimitKw;
    internal float ConditionWarnPercent = 30f;
    internal float TerminalCondition = 100f;
    internal bool BatteryOn = true;
    internal bool BatteryPrio = true;
    internal int ChargeMode;
    internal float BatteryReserve = 10f;
    internal List<ReactorInfo> Reactors = new();
    internal List<BatteryInfo> Batteries = new();
}

/// <summary>
/// Builds every multi-line command output as groups of aligned
/// "label : value" lines with full words (the pre-0.0.11 layout, coloured).
/// Pure functions: the ArcTerminal glue only gathers the data and writes the
/// lines out. All user-facing text comes from the locale files.
/// </summary>
internal static class ArcOutput
{
    private static readonly (string Id, string[] Commands)[] Topics =
    {
        ("control", new[] { "on", "off", "auto", "manual", "fission", "turbine", "limit", "battery" }),
        ("safety", new[] { "hp", "restart", "autorestart", "fuelwarn", "cond", "overload" }),
        ("access", new[] { "pin", "lockdown" }),
        ("alerts", new[] { "radio", "alarm", "light" }),
        ("info", new[] { "help", "status", "fuel", "log", "cls" }),
    };

    internal static IEnumerable<string> AllCommands()
    {
        foreach (var topic in Topics)
        {
            foreach (string command in topic.Commands)
            {
                yield return command;
            }
        }
    }

    /// <summary>The command word shown in help: the first arc.kw.&lt;id&gt; word of the language (SPEC 6.4).</summary>
    internal static string Word(Translate tr, string id)
    {
        string key = "arc.kw." + id;
        string words = tr(key);
        if (string.IsNullOrWhiteSpace(words) || words == key)
        {
            return id;
        }

        int comma = words.IndexOf(',');
        return (comma >= 0 ? words.Substring(0, comma) : words).Trim();
    }

    internal static IEnumerable<string> TopicIds()
    {
        foreach (var topic in Topics)
        {
            yield return topic.Id;
        }
    }

    private static string N0(float value) => value.ToString("0", CultureInfo.InvariantCulture);

    private static string N2(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Pct(float value) => N0(value) + " %";

    private static ArcStatusFormat.Tone ConditionTone(float percent, float warnBelow)
    {
        return percent <= 0f
            ? ArcStatusFormat.Tone.Error
            : (percent < warnBelow ? ArcStatusFormat.Tone.Warn : ArcStatusFormat.Tone.Ok);
    }

    private static ArcStatusFormat.Tone TemperatureTone(float celsius)
    {
        return celsius >= 69f
            ? ArcStatusFormat.Tone.Error
            : (celsius >= 50f ? ArcStatusFormat.Tone.Warn : ArcStatusFormat.Tone.Normal);
    }

    private static string OnOff(Translate tr, bool on) => tr(on ? "arc.val.on" : "arc.val.off");

    private static Cell OnOffCell(Translate tr, bool on, bool warnWhenOff)
    {
        return new Cell(OnOff(tr, on), on ? ArcStatusFormat.Tone.Ok : (warnWhenOff ? ArcStatusFormat.Tone.Warn : ArcStatusFormat.Tone.Normal));
    }

    private static string ReactorName(Translate tr, int number)
    {
        return tr("arc.lbl.reactor") + " " + number.ToString(CultureInfo.InvariantCulture);
    }

    // ----- status -----

    internal static List<string> BuildStatus(StatusModel m, Layout lay, Translate tr)
    {
        var wired = new List<ReactorInfo>();
        foreach (ReactorInfo reactor in m.Reactors)
        {
            if (reactor.Wired)
            {
                wired.Add(reactor);
            }
        }

        List<string> lines = BuildStatusWith(m, wired, lay, tr, ReactorView.Groups)!;
        if (lines.Count > ArcStatusFormat.TargetMaxLines && wired.Count >= 2)
        {
            // Too long with one group per reactor (one datum per line): one
            // line per reactor in fixed columns, or one line per quantity with
            // a column per reactor (the matrix, narrower), whichever is
            // shorter and fits the width.
            foreach (ReactorView view in new[] { ReactorView.Columns, ReactorView.Matrix })
            {
                List<string>? shorter = BuildStatusWith(m, wired, lay, tr, view);
                if (shorter != null && shorter.Count < lines.Count)
                {
                    lines = shorter;
                }
            }
        }

        return lines;
    }

    private enum ReactorView
    {
        Groups,
        Columns,
        Matrix
    }

    private static List<string>? BuildStatusWith(StatusModel m, List<ReactorInfo> wired, Layout lay, Translate tr, ReactorView view)
    {
        var lines = ArcStatusFormat.Title(tr("arc.status.title"), lay);

        var control = new List<Row>
        {
            new Row(tr("arc.lbl.master"), OnOffCell(tr, m.MasterOn, true)),
            Row.Of(tr("arc.lbl.mode"), tr(m.AutoMode ? "arc.val.auto" : "arc.val.manual")),
            new Row(tr("arc.lbl.hp"), OnOffCell(tr, m.HeatProtection, true)),
            new Row(tr("arc.lbl.autorestart"), OnOffCell(tr, m.AutoRestart, false)),
            m.HasPower
                ? Row.Of(tr("arc.lbl.termpower"), tr("arc.val.ok"), ArcStatusFormat.Tone.Ok)
                : Row.Of(tr("arc.lbl.termpower"), tr("arc.val.nopower"), ArcStatusFormat.Tone.Error),
            Row.Of(tr("arc.lbl.termcond"), Pct(m.TerminalCondition), ConditionTone(m.TerminalCondition, 50f)),
        };
        if (m.ProtectionLock)
        {
            control.Add(Row.Of(tr("arc.lbl.lock"), tr("arc.status.tripped"), ArcStatusFormat.Tone.Error));
        }

        if (m.LimitKw is float kw)
        {
            control.Add(Row.Of(tr("arc.lbl.limit"), N2(kw) + " kW"));
        }

        control.Add(Row.Of(
            tr("arc.lbl.reactors"),
            wired.Count.ToString(CultureInfo.InvariantCulture),
            wired.Count > 0 ? ArcStatusFormat.Tone.Ok : ArcStatusFormat.Tone.Error));
        lines.AddRange(ArcStatusFormat.Group(tr("arc.lbl.control"), control, lay));

        if (view == ReactorView.Matrix)
        {
            List<string>? matrix = BuildReactorMatrix(wired, m.ConditionWarnPercent, lay, tr);
            if (matrix == null)
            {
                return null;
            }

            lines.Add("");
            lines.AddRange(matrix);
        }
        else if (view == ReactorView.Columns)
        {
            List<string>? reactorColumns = BuildReactorColumns(wired, m.ConditionWarnPercent, lay, tr);
            if (reactorColumns == null)
            {
                return null;
            }

            lines.Add("");
            lines.AddRange(ArcStatusFormat.Section(tr("arc.lbl.reactors"), lay));
            lines.AddRange(reactorColumns);
            List<string>? rodColumns = BuildRodColumns(wired, lay, tr);
            if (rodColumns != null && rodColumns.Count > 0)
            {
                lines.Add("");
                lines.AddRange(ArcStatusFormat.Section(tr("arc.lbl.fuelrods"), lay));
                lines.AddRange(rodColumns);
            }
        }
        else
        {
            foreach (ReactorInfo r in wired)
            {
                var rows = new List<Row>
                {
                    Row.Of(tr("arc.lbl.temperature"), N0(r.Temperature) + " " + tr("arc.lbl.unit.c"), TemperatureTone(r.Temperature)),
                    Row.Of(tr("arc.lbl.fission"), Pct(r.Fission)),
                    Row.Of(tr("arc.lbl.turbine"), Pct(r.Turbine)),
                    Row.Of(tr("arc.lbl.fuel"), N0(r.Fuel)),
                    Row.Of(tr("arc.lbl.condition"), Pct(r.Condition), ConditionTone(r.Condition, m.ConditionWarnPercent)),
                };
                rows.AddRange(RodRows(r, tr));
                lines.Add("");
                lines.AddRange(ArcStatusFormat.Group(ReactorName(tr, r.Number), rows, lay));
            }
        }

        foreach (ReactorInfo r in m.Reactors)
        {
            if (r.Wired)
            {
                continue;
            }

            var missing = new Cell[r.Missing.Count];
            for (int i = 0; i < r.Missing.Count; i++)
            {
                missing[i] = new Cell(r.Missing[i], ArcStatusFormat.Tone.Error);
            }

            lines.Add("");
            lines.AddRange(ArcStatusFormat.Group(ReactorName(tr, r.Number), new List<Row> { Row.List(tr("arc.lbl.wiring"), missing) }, lay));
        }

        if (wired.Count == 0)
        {
            lines.Add("");
            lines.AddRange(ArcStatusFormat.Wrapped(tr("arc.status.noreactor"), ArcStatusFormat.Tone.Error, lay));
        }

        string charge = tr(m.ChargeMode == 1 ? "arc.val.on" : (m.ChargeMode == 2 ? "arc.val.off" : "arc.val.auto"));
        var batteries = new List<Row>
        {
            new Row(tr("arc.lbl.battery"), OnOffCell(tr, m.BatteryOn, false)),
            new Row(tr("arc.lbl.prio"), OnOffCell(tr, m.BatteryPrio, false)),
            Row.Of(tr("arc.lbl.charge"), charge),
            Row.Of(tr("arc.lbl.reserve"), Pct(m.BatteryReserve)),
        };
        var otherGrid = new List<Row>();
        foreach (BatteryInfo battery in m.Batteries)
        {
            var row = Row.Of(
                battery.Name,
                Pct(battery.Percent),
                battery.Percent <= m.BatteryReserve ? ArcStatusFormat.Tone.Warn : ArcStatusFormat.Tone.Ok);
            (battery.OnGrid ? batteries : otherGrid).Add(row);
        }

        lines.Add("");
        lines.AddRange(ArcStatusFormat.Group(tr("arc.lbl.batteries"), batteries, lay));
        if (otherGrid.Count > 0)
        {
            lines.Add("");
            lines.AddRange(ArcStatusFormat.Group(tr("arc.lbl.othergridbatteries"), otherGrid, lay));
        }

        return lines;
    }

    /// <summary>
    /// One line per quantity, one column per reactor ("Temperature  50 C  52 C"),
    /// rods included. On the radio (no fixed columns) each quantity is a row of
    /// the reactors' values in reactor order. Null if it does not fit.
    /// </summary>
    private static List<string>? BuildReactorMatrix(List<ReactorInfo> wired, float condWarn, Layout lay, Translate tr)
    {
        var quantities = new List<(string Label, Func<ReactorInfo, Cell> Value)>
        {
            (tr("arc.lbl.temperature"), r => new Cell(N0(r.Temperature) + " " + tr("arc.lbl.unit.c"), TemperatureTone(r.Temperature))),
            (tr("arc.lbl.fission"), r => new Cell(Pct(r.Fission))),
            (tr("arc.lbl.turbine"), r => new Cell(Pct(r.Turbine))),
            (tr("arc.lbl.fuel"), r => new Cell(N0(r.Fuel))),
            (tr("arc.lbl.condition"), r => new Cell(Pct(r.Condition), ConditionTone(r.Condition, condWarn))),
        };
        bool anyRods = wired.Exists(r => r.Rods != null);
        if (anyRods)
        {
            for (int slot = 0; slot < 4; slot++)
            {
                int s = slot;
                quantities.Add((
                    tr("arc.lbl.rod", ("r", (slot + 1).ToString(CultureInfo.InvariantCulture))),
                    r => RodCells(r, tr) is Cell[] cells ? cells[s] : new Cell("-")));
            }
        }

        if (lay.Compact)
        {
            var header = new Cell[wired.Count];
            for (int i = 0; i < wired.Count; i++)
            {
                header[i] = new Cell(wired[i].Number.ToString(CultureInfo.InvariantCulture));
            }

            var rows = new List<Row> { new Row(tr("arc.lbl.reactor"), header) };
            foreach (var (label, value) in quantities)
            {
                rows.Add(new Row(label, wired.ConvertAll(r => value(r)).ToArray()));
            }

            return ArcStatusFormat.Group(tr("arc.lbl.reactors"), rows, lay);
        }

        // As many reactors per table as fit the width; the rest in the next table.
        var lines = ArcStatusFormat.Section(tr("arc.lbl.reactors"), lay);
        int start = 0;
        while (start < wired.Count)
        {
            List<string>? best = null;
            int bestCount = 0;
            for (int count = wired.Count - start; count >= 1 && best == null; count--)
            {
                best = MatrixTable(wired.GetRange(start, count), quantities, lay, tr);
                bestCount = count;
            }

            if (best == null)
            {
                return null;
            }

            if (start > 0)
            {
                lines.Add("");
            }

            lines.AddRange(best);
            start += bestCount;
        }

        return lines;
    }

    private static List<string>? MatrixTable(List<ReactorInfo> reactors, List<(string Label, Func<ReactorInfo, Cell> Value)> quantities, Layout lay, Translate tr)
    {
        var headers = new List<string> { tr("arc.lbl.reactor") };
        foreach (ReactorInfo r in reactors)
        {
            headers.Add(r.Number.ToString(CultureInfo.InvariantCulture));
        }

        var table = new List<Cell[]>();
        foreach (var (label, value) in quantities)
        {
            var row = new Cell[reactors.Count + 1];
            row[0] = new Cell(label);
            for (int i = 0; i < reactors.Count; i++)
            {
                row[i + 1] = value(reactors[i]);
            }

            table.Add(row);
        }

        return ArcStatusFormat.Columns(headers, table, lay);
    }

    private static List<string>? BuildReactorColumns(List<ReactorInfo> wired, float condWarn, Layout lay, Translate tr)
    {
        var rows = new List<Cell[]>();
        foreach (ReactorInfo r in wired)
        {
            rows.Add(new[]
            {
                new Cell(r.Number.ToString(CultureInfo.InvariantCulture)),
                new Cell(N0(r.Temperature) + " " + tr("arc.lbl.unit.c"), TemperatureTone(r.Temperature)),
                new Cell(Pct(r.Fission)),
                new Cell(Pct(r.Turbine)),
                new Cell(N0(r.Fuel)),
                new Cell(Pct(r.Condition), ConditionTone(r.Condition, condWarn)),
            });
        }

        return ArcStatusFormat.Columns(
            new[]
            {
                tr("arc.lbl.reactor"), tr("arc.lbl.temperature"), tr("arc.lbl.fission"),
                tr("arc.lbl.turbine"), tr("arc.lbl.fuel"), tr("arc.lbl.condition")
            },
            rows,
            lay);
    }

    private static List<string>? BuildRodColumns(List<ReactorInfo> wired, Layout lay, Translate tr)
    {
        var rows = new List<Cell[]>();
        foreach (ReactorInfo r in wired)
        {
            Cell[]? rods = RodCells(r, tr);
            if (rods == null)
            {
                continue;
            }

            var row = new Cell[rods.Length + 1];
            row[0] = new Cell(r.Number.ToString(CultureInfo.InvariantCulture));
            Array.Copy(rods, 0, row, 1, rods.Length);
            rows.Add(row);
        }

        if (rows.Count == 0)
        {
            return new List<string>();
        }

        var headers = new List<string> { tr("arc.lbl.reactor") };
        for (int slot = 1; slot <= 4; slot++)
        {
            headers.Add(tr("arc.lbl.rod", ("r", slot.ToString(CultureInfo.InvariantCulture))));
        }

        return ArcStatusFormat.Columns(headers, rows, lay);
    }

    /// <summary>The four fuel rod slots ("80 %", "empty"), or null without a fuel container.</summary>
    private static Cell[]? RodCells(ReactorInfo r, Translate tr)
    {
        if (r.Rods == null)
        {
            return null;
        }

        var cells = new Cell[4];
        for (int slot = 0; slot < 4; slot++)
        {
            RodInfo? rod = slot < r.Rods.Length ? r.Rods[slot] : null;
            if (rod == null)
            {
                cells[slot] = new Cell(tr("arc.fuel.rod.empty"), ArcStatusFormat.Tone.Warn);
            }
            else if (rod.State == RodState.Empty)
            {
                cells[slot] = new Cell(tr("arc.fuel.rod.empty"), ArcStatusFormat.Tone.Error);
            }
            else
            {
                cells[slot] = new Cell(Pct(rod.Percent), rod.State == RodState.Low ? ArcStatusFormat.Tone.Warn : ArcStatusFormat.Tone.Ok);
            }
        }

        return cells;
    }

    /// <summary>One "Rod n : value" row per slot (one datum per line).</summary>
    private static List<Row> RodRows(ReactorInfo r, Translate tr)
    {
        var rows = new List<Row>();
        Cell[]? cells = RodCells(r, tr);
        if (cells == null)
        {
            return rows;
        }

        for (int slot = 0; slot < cells.Length; slot++)
        {
            rows.Add(new Row(tr("arc.lbl.rod", ("r", (slot + 1).ToString(CultureInfo.InvariantCulture))), cells[slot]));
        }

        return rows;
    }

    /// <summary>The fuel rods of every wired reactor (printed after "on"), one rod per line.</summary>
    internal static List<string> BuildRods(IReadOnlyList<ReactorInfo> wired, Layout lay, Translate tr)
    {
        var lines = new List<string>();
        foreach (ReactorInfo r in wired)
        {
            List<Row> rows = RodRows(r, tr);
            if (rows.Count == 0)
            {
                continue;
            }

            if (lines.Count > 0)
            {
                lines.Add("");
            }

            string title = wired.Count == 1
                ? tr("arc.lbl.fuelrods")
                : tr("arc.lbl.reactorrods", ("n", r.Number.ToString(CultureInfo.InvariantCulture)));
            lines.AddRange(ArcStatusFormat.Group(title, rows, lay));
        }

        return lines;
    }

    // ----- help -----

    /// <summary>
    /// "help" (overview of topics), "help topic" (the commands of one topic)
    /// or "help command" (its description, usage, example and values).
    /// Returns null if unknown.
    /// </summary>
    internal static List<string>? BuildHelp(string? arg, bool radio, Layout lay, Translate tr)
    {
        string prefix = radio ? "arc " : "";
        string name = (arg ?? "").Trim().ToLowerInvariant();
        if (name.Length == 0)
        {
            var rows = new List<Row>();
            foreach (var topic in Topics)
            {
                var commands = new Cell[topic.Commands.Length];
                for (int i = 0; i < topic.Commands.Length; i++)
                {
                    commands[i] = new Cell(prefix + Word(tr, topic.Commands[i]));
                }

                // One command per line under its topic.
                rows.Add(Row.List(tr("arc.help.topic." + topic.Id), commands));
            }

            var lines = ArcStatusFormat.Title(tr("arc.help.title"), lay);
            lines.AddRange(ArcStatusFormat.Group(null, rows, lay));
            lines.AddRange(ArcStatusFormat.Wrapped(tr(radio ? "arc.help.footer.radio" : "arc.help.footer"), ArcStatusFormat.Tone.Normal, lay));
            // Localized help: one note that the English words work as well (empty in English).
            string note = tr("arc.help.englishnote", ("p", prefix));
            if (!string.IsNullOrWhiteSpace(note) && note != "arc.help.englishnote")
            {
                lines.AddRange(ArcStatusFormat.Wrapped(note, ArcStatusFormat.Tone.Normal, lay));
            }

            return lines;
        }

        foreach (var topic in Topics)
        {
            string label = ArcCommandWords.Fold(tr("arc.help.topic." + topic.Id));
            if ((topic.Id == name || label == ArcCommandWords.Fold(name)) && !IsCommand(name))
            {
                var rows = new List<Row>();
                foreach (string command in topic.Commands)
                {
                    rows.Add(Row.Of(prefix + Word(tr, command), tr("arc.help." + command + ".brief")));
                }

                return ArcStatusFormat.Group(tr("arc.help.topic." + topic.Id), rows, lay);
            }
        }

        if (!IsCommand(name))
        {
            return null;
        }

        var detail = new List<Row>();
        if (name == "help")
        {
            detail.Add(Row.Of(tr("arc.lbl.description"), tr(radio ? "arc.help.help.radio" : "arc.help.help")));
        }
        else
        {
            string descKey = "arc.help." + name + ".desc";
            string desc = tr(descKey);
            if (desc == descKey)
            {
                return null;
            }

            var p = ("p", prefix);
            detail.Add(Row.Of(tr("arc.lbl.description"), desc));
            detail.Add(Row.Of(tr("arc.lbl.usage"), tr("arc.help." + name + ".usage", p)));
            detail.Add(Row.Of(tr("arc.lbl.example"), tr("arc.help." + name + ".example", p)));
            detail.Add(Row.Of(tr("arc.lbl.values"), tr("arc.help." + name + ".values")));
        }

        return ArcStatusFormat.Group(prefix + Word(tr, name), detail, lay);
    }

    private static bool IsCommand(string name)
    {
        foreach (string command in AllCommands())
        {
            if (command == name)
            {
                return true;
            }
        }

        return false;
    }

    // ----- log -----

    /// <summary>
    /// The newest events, one "time : event" line each (long events wrap).
    /// Older events are dropped (with a notice) until the output is within
    /// the line target.
    /// </summary>
    internal static List<string> BuildLog(IReadOnlyList<(string Time, string Text)> entries, Layout lay, Translate tr)
    {
        int first = 0;
        List<string> lines;
        while (true)
        {
            var rows = new List<Row>();
            for (int i = first; i < entries.Count; i++)
            {
                rows.Add(Row.Of(entries[i].Time, entries[i].Text));
            }

            lines = ArcStatusFormat.Group(tr("arc.lbl.log"), rows, lay);
            // Keep room for the "showing the last n" notice.
            if (lines.Count <= ArcStatusFormat.TargetMaxLines - 2 || entries.Count - first <= 1)
            {
                break;
            }

            first++;
        }

        if (first > 0)
        {
            lines.AddRange(ArcStatusFormat.Wrapped(
                tr("arc.log.trimmed",
                    ("shown", (entries.Count - first).ToString(CultureInfo.InvariantCulture)),
                    ("total", entries.Count.ToString(CultureInfo.InvariantCulture))),
                ArcStatusFormat.Tone.Warn,
                lay));
        }

        return lines;
    }
}