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
/// Builds every multi-line command output as ASCII tables (or the compact
/// "label : value" form when the width is below 24). Pure functions: the
/// ArcTerminal glue only gathers the data and writes the lines out.
/// All user-facing text comes from the locale files.
/// </summary>
internal static class ArcOutput
{
    private static readonly (string Id, string[] Commands)[] Topics =
    {
        ("control", new[] { "on", "off", "auto", "manual", "fission", "turbine", "limit", "battery" }),
        ("safety", new[] { "hp", "restart", "autorestart", "fuelwarn", "cond", "overload" }),
        ("access", new[] { "pin", "lockdown" }),
        ("alerts", new[] { "chat", "radio", "alarm", "light" }),
        ("info", new[] { "help", "status", "table", "tabletest", "log" }),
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

    internal static IEnumerable<string> TopicIds()
    {
        foreach (var topic in Topics)
        {
            yield return topic.Id;
        }
    }

    private static string N0(float value) => value.ToString("0", CultureInfo.InvariantCulture);

    private static string N2(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static ArcStatusFormat.Tone ConditionTone(float percent, float warnBelow)
    {
        return percent <= 0f
            ? ArcStatusFormat.Tone.Error
            : (percent < warnBelow ? ArcStatusFormat.Tone.Warn : ArcStatusFormat.Tone.Ok);
    }

    private static string OnOff(Translate tr, bool on) => tr(on ? "arc.val.on" : "arc.val.off");

    // ----- status -----

    internal static List<string> BuildStatus(StatusModel m, Layout lay, Translate tr)
    {
        var lines = new List<string>
        {
            ArcStatusFormat.Paint(
                ArcStatusFormat.Fit(ArcStatusFormat.Header(tr("arc.status.title")), Math.Max(1, lay.Width)),
                ArcStatusFormat.Tone.Header,
                lay.Color)
        };

        var tone = ArcStatusFormat.Tone.Normal;
        var controlHeaders = new Cell[]
        {
            tr("arc.col.master"), tr("arc.col.mode"), tr("arc.col.hp"),
            tr("arc.col.restart"), tr("arc.col.power"), tr("arc.col.term")
        };
        var controlRow = new[]
        {
            new Cell(OnOff(tr, m.MasterOn), m.MasterOn ? ArcStatusFormat.Tone.Ok : ArcStatusFormat.Tone.Warn),
            new Cell(tr(m.AutoMode ? "arc.val.auto" : "arc.val.manual"), tone),
            new Cell(OnOff(tr, m.HeatProtection), m.HeatProtection ? ArcStatusFormat.Tone.Ok : ArcStatusFormat.Tone.Warn),
            new Cell(OnOff(tr, m.AutoRestart), tone),
            m.HasPower
                ? new Cell(tr("arc.val.ok"), ArcStatusFormat.Tone.Ok)
                : new Cell(tr("arc.val.nopower"), ArcStatusFormat.Tone.Error),
            new Cell(N0(m.TerminalCondition) + "%", ConditionTone(m.TerminalCondition, 50f)),
        };
        lines.AddRange(ArcStatusFormat.Table(
            null,
            controlHeaders,
            new List<Cell[]> { controlRow },
            lay,
            "",
            new Cell[] { tr("arc.lbl.field"), tr("arc.lbl.value") }));

        if (m.ProtectionLock)
        {
            lines.AddRange(ArcStatusFormat.Wrapped(tr("arc.status.tripped"), ArcStatusFormat.Tone.Error, lay));
        }

        if (m.LimitKw is float kw)
        {
            lines.AddRange(ArcStatusFormat.Wrapped(tr("arc.status.limit", ("kw", N2(kw))), ArcStatusFormat.Tone.Normal, lay));
        }

        var wired = new List<ReactorInfo>();
        foreach (ReactorInfo reactor in m.Reactors)
        {
            if (reactor.Wired)
            {
                wired.Add(reactor);
            }
        }

        if (wired.Count > 0)
        {
            lines.AddRange(BuildReactorTable(wired, m.ConditionWarnPercent, lay, tr));
            lines.AddRange(BuildRods(wired, lay, tr));
        }
        else
        {
            lines.AddRange(ArcStatusFormat.Wrapped(tr("arc.status.noreactor"), ArcStatusFormat.Tone.Error, lay));
        }

        foreach (ReactorInfo reactor in m.Reactors)
        {
            if (!reactor.Wired)
            {
                lines.AddRange(ArcStatusFormat.Wrapped(
                    tr("arc.wiring.missing",
                        ("n", reactor.Number.ToString(CultureInfo.InvariantCulture)),
                        ("pins", string.Join(", ", reactor.Missing))),
                    ArcStatusFormat.Tone.Error,
                    lay));
            }
        }

        string charge = tr(m.ChargeMode == 1 ? "arc.val.on" : (m.ChargeMode == 2 ? "arc.val.off" : "arc.val.auto"));
        lines.AddRange(ArcStatusFormat.Wrapped(
            tr("arc.status.battery",
                ("on", OnOff(tr, m.BatteryOn)),
                ("prio", OnOff(tr, m.BatteryPrio)),
                ("charge", charge),
                ("reserve", N0(m.BatteryReserve))),
            ArcStatusFormat.Tone.Header,
            lay));

        if (m.Batteries.Count > 0)
        {
            var rows = new List<Cell[]>();
            foreach (BatteryInfo battery in m.Batteries)
            {
                rows.Add(new[]
                {
                    new Cell(battery.Name),
                    new Cell(N0(battery.Percent) + "%", battery.Percent <= m.BatteryReserve ? ArcStatusFormat.Tone.Warn : ArcStatusFormat.Tone.Ok),
                    new Cell(tr(battery.OnGrid ? "arc.val.same" : "arc.val.other"), battery.OnGrid ? ArcStatusFormat.Tone.Normal : ArcStatusFormat.Tone.Warn),
                });
            }

            lines.AddRange(ArcStatusFormat.Table(
                null,
                new Cell[] { tr("arc.col.battery"), tr("arc.col.charge"), tr("arc.col.grid") },
                rows,
                lay));
        }

        return lines;
    }

    private static List<string> BuildReactorTable(List<ReactorInfo> wired, float condWarn, Layout lay, Translate tr)
    {
        var rows = new List<Cell[]>();
        foreach (ReactorInfo r in wired)
        {
            var tempTone = r.Temperature >= 69f
                ? ArcStatusFormat.Tone.Error
                : (r.Temperature >= 50f ? ArcStatusFormat.Tone.Warn : ArcStatusFormat.Tone.Normal);
            rows.Add(new[]
            {
                new Cell(r.Number.ToString(CultureInfo.InvariantCulture)),
                new Cell(N0(r.Temperature) + tr("arc.lbl.unit.c"), tempTone),
                new Cell(N0(r.Fission) + "%"),
                new Cell(N0(r.Turbine) + "%"),
                new Cell(N0(r.Fuel)),
                new Cell(N0(r.Condition) + "%", ConditionTone(r.Condition, condWarn)),
            });
        }

        return ArcStatusFormat.Table(
            null,
            new Cell[]
            {
                tr("arc.col.reactor"), tr("arc.col.temp"), tr("arc.col.fission"),
                tr("arc.col.turbine"), tr("arc.col.fuel"), tr("arc.col.cond")
            },
            rows,
            lay,
            tr("arc.lbl.reactor") + " ");
    }

    /// <summary>The fuel rods of every wired reactor in one table (also printed after "on").</summary>
    internal static List<string> BuildRods(IReadOnlyList<ReactorInfo> wired, Layout lay, Translate tr)
    {
        var rows = new List<Cell[]>();
        foreach (ReactorInfo r in wired)
        {
            if (r.Rods == null)
            {
                continue;
            }

            var row = new Cell[5];
            row[0] = new Cell(r.Number.ToString(CultureInfo.InvariantCulture));
            for (int slot = 0; slot < 4; slot++)
            {
                RodInfo? rod = slot < r.Rods.Length ? r.Rods[slot] : null;
                if (rod == null)
                {
                    row[slot + 1] = new Cell(tr("arc.fuel.rod.empty"), ArcStatusFormat.Tone.Warn);
                }
                else if (rod.State == RodState.Empty)
                {
                    row[slot + 1] = new Cell(tr("arc.fuel.rod.empty"), ArcStatusFormat.Tone.Error);
                }
                else if (rod.State == RodState.Low)
                {
                    row[slot + 1] = new Cell(N0(rod.Percent) + "%", ArcStatusFormat.Tone.Warn);
                }
                else
                {
                    row[slot + 1] = new Cell(N0(rod.Percent) + "%", ArcStatusFormat.Tone.Ok);
                }
            }

            rows.Add(row);
        }

        if (rows.Count == 0)
        {
            return new List<string>();
        }

        var headers = new Cell[5];
        headers[0] = tr("arc.lbl.rods");
        for (int slot = 0; slot < 4; slot++)
        {
            headers[slot + 1] = tr("arc.lbl.rod", ("r", (slot + 1).ToString(CultureInfo.InvariantCulture)));
        }

        return ArcStatusFormat.Table(null, headers, rows, lay, tr("arc.lbl.rods") + " ");
    }

    // ----- help -----

    /// <summary>
    /// "help" (overview of topics), "help topic" (one table of commands) or
    /// "help command" (one table of its details). Returns null if unknown.
    /// </summary>
    internal static List<string>? BuildHelp(string? arg, bool radio, Layout lay, Translate tr)
    {
        string prefix = radio ? "arc " : "";
        string name = (arg ?? "").Trim().ToLowerInvariant();
        if (name.Length == 0)
        {
            var rows = new List<Cell[]>();
            foreach (var topic in Topics)
            {
                rows.Add(new Cell[] { tr("arc.help.topic." + topic.Id), string.Join(" ", topic.Commands) });
            }

            var lines = ArcStatusFormat.Table(
                tr("arc.help.title"),
                new Cell[] { tr("arc.col.topic"), tr("arc.col.commands") },
                rows,
                lay);
            lines.AddRange(ArcStatusFormat.Wrapped(tr(radio ? "arc.help.footer.radio" : "arc.help.footer"), ArcStatusFormat.Tone.Normal, lay));
            return lines;
        }

        foreach (var topic in Topics)
        {
            string label = tr("arc.help.topic." + topic.Id).Trim().ToLowerInvariant();
            if ((topic.Id == name || label == name) && !IsCommand(name))
            {
                var rows = new List<Cell[]>();
                foreach (string command in topic.Commands)
                {
                    rows.Add(new Cell[] { prefix + command, tr("arc.help." + command + ".brief") });
                }

                return ArcStatusFormat.Table(
                    tr("arc.help.topic." + topic.Id),
                    new Cell[] { tr("arc.col.command"), tr("arc.col.what") },
                    rows,
                    lay);
            }
        }

        if (!IsCommand(name))
        {
            return null;
        }

        var detail = new List<Cell[]>();
        if (name == "help")
        {
            detail.Add(new Cell[] { tr("arc.col.about"), tr(radio ? "arc.help.help.radio" : "arc.help.help") });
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
            detail.Add(new Cell[] { tr("arc.col.about"), desc });
            detail.Add(new Cell[] { tr("arc.col.usage"), tr("arc.help." + name + ".usage", p) });
            detail.Add(new Cell[] { tr("arc.col.example"), tr("arc.help." + name + ".example", p) });
            detail.Add(new Cell[] { tr("arc.col.values"), tr("arc.help." + name + ".values") });
        }

        return ArcStatusFormat.Table(
            prefix + name,
            new Cell[] { tr("arc.col.item"), tr("arc.col.text") },
            detail,
            lay);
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
    /// The newest events as a Time / Event table. Events wrap, so older rows
    /// are dropped (with a notice) until the output is within the line target.
    /// </summary>
    internal static List<string> BuildLog(IReadOnlyList<(string Time, string Text)> entries, Layout lay, Translate tr)
    {
        int first = 0;
        List<string> lines;
        while (true)
        {
            var rows = new List<Cell[]>();
            for (int i = first; i < entries.Count; i++)
            {
                rows.Add(new Cell[] { entries[i].Time, entries[i].Text });
            }

            lines = ArcStatusFormat.Table(
                null,
                new Cell[] { tr("arc.col.time"), tr("arc.col.event") },
                rows,
                lay);
            // Keep one line for the "showing the last n" notice and one spare.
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