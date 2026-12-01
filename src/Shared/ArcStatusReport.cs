using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Barotrauma;
using Barotrauma.Items.Components;

namespace ARC;

public partial class ArcTerminal
{
    private void WriteStatus()
    {
        WriteFormatted("status", BuildStatusText(asTable: false, GetTableLineWidth()).TrimEnd());
    }

    private void WriteStatusTable()
    {
        WriteFormatted("table", BuildStatusText(asTable: true, GetTableLineWidth()).TrimEnd());
    }

    private void WriteTableTest()
    {
        int width = GetTableLineWidth();
        int prefix = GetLineStartSymbolLength();
        var sb = new StringBuilder();
        sb.AppendLine(ArcStatusFormat.WidthRuler(width, ArcStatusFormat.MaxLineLength, prefix));
        sb.AppendLine();
        sb.AppendLine(ArcStatusFormat.AlignmentTest(width).TrimEnd());
        sb.AppendLine();
        sb.Append(BuildStatusText(asTable: true, width).TrimEnd());
        string body = sb.ToString().TrimEnd();
        int lines = ArcStatusFormat.CountLines(body);
        body += "\n" + "tabletest: " + lines.ToString(CultureInfo.InvariantCulture)
            + " lines before this marker (preferred "
            + ArcStatusFormat.PreferredMaxLines.ToString(CultureInfo.InvariantCulture)
            + ", history cap 60).";
        WriteFormatted("tabletest", body);
    }

    private void WriteFormatted(string kind, string text)
    {
        int lines = ArcStatusFormat.CountLines(text);
        if (lines > ArcStatusFormat.PreferredMaxLines)
        {
            DebugLog(kind + " output is " + lines.ToString(CultureInfo.InvariantCulture)
                + " lines (preferred max " + ArcStatusFormat.PreferredMaxLines.ToString(CultureInfo.InvariantCulture)
                + ", history cap 60).");
        }

        WriteLine(text);
    }

    internal void ReportRodsAfterOn()
    {
        var blocks = new List<string>();
        int n = 0;
        foreach (var (reactor, missing) in GetWiringReport())
        {
            n++;
            if (missing.Count > 0)
            {
                continue;
            }

            var rows = BuildRodRows(reactor, n);
            if (rows.Count == 0)
            {
                continue;
            }

            var sb = new StringBuilder();
            ArcStatusFormat.AppendGroup(sb, T("arc.lbl.rods") + " " + n.ToString(CultureInfo.InvariantCulture), rows);
            blocks.Add(sb.ToString().TrimEnd());
        }

        if (blocks.Count == 0)
        {
            return;
        }

        WriteLine(string.Join("\n\n", blocks));
    }

    private string BuildStatusText(bool asTable, int maxWidth)
    {
        var report = GetWiringReport();
        var wired = new List<Reactor>();
        var sb = new StringBuilder();
        sb.AppendLine(ArcStatusFormat.Header(T("arc.status.title")));
        sb.AppendLine(ArcStatusFormat.Separator());

        var controlRows = new List<(string, string, ArcStatusFormat.Tone)>
        {
            (T("arc.lbl.master"), ArcStatusFormat.OnOff(_masterOn), _masterOn ? ArcStatusFormat.Tone.Ok : ArcStatusFormat.Tone.Warn),
            (T("arc.lbl.mode"), _autoMode ? "auto" : "manual", ArcStatusFormat.Tone.Normal),
            (T("arc.lbl.hp"), ArcStatusFormat.OnOff(_heatProtectionOn), _heatProtectionOn ? ArcStatusFormat.Tone.Ok : ArcStatusFormat.Tone.Warn),
            (T("arc.lbl.autorestart"), ArcStatusFormat.OnOff(_autoRestart), ArcStatusFormat.Tone.Normal)
        };
        if (!HasPower)
        {
            controlRows.Add((T("arc.lbl.power"), T("arc.status.nopower"), ArcStatusFormat.Tone.Error));
        }
        if (_protectionLock)
        {
            controlRows.Add((T("arc.lbl.lock"), T("arc.status.tripped"), ArcStatusFormat.Tone.Error));
        }
        if (_outputLimitKw is float kw)
        {
            controlRows.Add((T("arc.lbl.limit"), kw.ToString("0.##", CultureInfo.InvariantCulture) + " kW", ArcStatusFormat.Tone.Normal));
        }

        int wiredCount = 0;
        foreach (var (reactor, missing) in report)
        {
            if (missing.Count == 0)
            {
                wiredCount++;
            }
        }
        controlRows.Add((T("arc.lbl.reactors"), wiredCount.ToString(CultureInfo.InvariantCulture), wiredCount > 0 ? ArcStatusFormat.Tone.Ok : ArcStatusFormat.Tone.Error));

        if (asTable)
        {
            sb.AppendLine(ArcStatusFormat.AsciiTable(
                T("arc.lbl.control"),
                new[] { T("arc.lbl.field"), T("arc.lbl.value") },
                RowsToCells(controlRows),
                maxWidth));
        }
        else
        {
            ArcStatusFormat.AppendGroup(sb, T("arc.lbl.control"), controlRows);
        }

        int n = 0;
        bool anyWired = false;
        foreach (var (reactor, missing) in report)
        {
            n++;
            if (missing.Count > 0)
            {
                string miss = T("arc.wiring.missing",
                    ("n", n.ToString(CultureInfo.InvariantCulture)),
                    ("pins", string.Join(", ", missing)));
                if (asTable)
                {
                    sb.Append('\n');
                    sb.AppendLine(ArcStatusFormat.Colorize(miss, ArcStatusFormat.Tone.Error));
                }
                else
                {
                    var warn = new List<(string, string, ArcStatusFormat.Tone)>
                    {
                        (T("arc.lbl.wiring"), string.Join(", ", missing), ArcStatusFormat.Tone.Error)
                    };
                    ArcStatusFormat.AppendGroup(sb, T("arc.lbl.reactor") + " " + n.ToString(CultureInfo.InvariantCulture), warn);
                }
                continue;
            }

            anyWired = true;
            wired.Add(reactor);
            float temp = reactor.Temperature;
            var tempTone = temp >= 69f ? ArcStatusFormat.Tone.Error : (temp >= 50f ? ArcStatusFormat.Tone.Warn : ArcStatusFormat.Tone.Normal);
            float cond = reactor.Item.ConditionPercentage;
            var condTone = cond <= 0f ? ArcStatusFormat.Tone.Error : (cond < _condWarnPercent ? ArcStatusFormat.Tone.Warn : ArcStatusFormat.Tone.Ok);
            var reactorRows = new List<(string, string, ArcStatusFormat.Tone)>
            {
                (T("arc.lbl.temperature"), temp.ToString("0", CultureInfo.InvariantCulture) + " " + T("arc.lbl.unit.c"), tempTone),
                (T("arc.lbl.fission"), reactor.FissionRate.ToString("0", CultureInfo.InvariantCulture) + " %", ArcStatusFormat.Tone.Normal),
                (T("arc.lbl.turbine"), reactor.TurbineOutput.ToString("0", CultureInfo.InvariantCulture) + " %", ArcStatusFormat.Tone.Normal),
                (T("arc.lbl.fuel"), reactor.AvailableFuel.ToString("0", CultureInfo.InvariantCulture), ArcStatusFormat.Tone.Normal),
                (T("arc.lbl.condition"), cond.ToString("0", CultureInfo.InvariantCulture) + " %", condTone)
            };

            string reactorTitle = T("arc.lbl.reactor") + " " + n.ToString(CultureInfo.InvariantCulture);
            if (asTable)
            {
                sb.Append('\n');
                sb.AppendLine(ArcStatusFormat.AsciiTable(
                    reactorTitle,
                    new[] { T("arc.lbl.field"), T("arc.lbl.value") },
                    RowsToCells(reactorRows), maxWidth));
            }
            else
            {
                ArcStatusFormat.AppendGroup(sb, reactorTitle, reactorRows);
            }

            var rodRows = BuildRodRows(reactor, n);
            if (rodRows.Count > 0)
            {
                string rodTitle = T("arc.lbl.rods") + " " + n.ToString(CultureInfo.InvariantCulture);
                if (asTable)
                {
                    sb.Append('\n');
                    sb.AppendLine(ArcStatusFormat.AsciiTable(
                        rodTitle,
                        new[] { T("arc.lbl.field"), T("arc.lbl.value") },
                        RowsToCells(rodRows), maxWidth));
                }
                else
                {
                    ArcStatusFormat.AppendGroup(sb, rodTitle, rodRows);
                }
            }
        }

        if (!anyWired)
        {
            if (asTable)
            {
                sb.Append('\n');
                sb.AppendLine(ArcStatusFormat.Colorize(T("arc.status.noreactor"), ArcStatusFormat.Tone.Error));
            }
            else
            {
                ArcStatusFormat.AppendGroup(sb, T("arc.lbl.reactor"), new List<(string, string, ArcStatusFormat.Tone)>
                {
                    (T("arc.lbl.connection"), T("arc.status.noreactor"), ArcStatusFormat.Tone.Error)
                });
            }
        }

        float termCond = Item.ConditionPercentage;
        var termTone = termCond <= 0f ? ArcStatusFormat.Tone.Error : (termCond < 50f ? ArcStatusFormat.Tone.Warn : ArcStatusFormat.Tone.Ok);
        var termRows = new List<(string, string, ArcStatusFormat.Tone)>
        {
            (T("arc.lbl.condition"), termCond.ToString("0", CultureInfo.InvariantCulture) + " %", termTone)
        };
        if (asTable)
        {
            sb.Append('\n');
            sb.AppendLine(ArcStatusFormat.AsciiTable(
                T("arc.lbl.terminal"),
                new[] { T("arc.lbl.field"), T("arc.lbl.value") },
                RowsToCells(termRows), maxWidth));
        }
        else
        {
            ArcStatusFormat.AppendGroup(sb, T("arc.lbl.terminal"), termRows);
        }

        var batteryRows = new List<(string, string, ArcStatusFormat.Tone)>
        {
            (T("arc.lbl.battery"), ArcStatusFormat.OnOff(_batteryOn), ArcStatusFormat.Tone.Normal),
            (T("arc.lbl.prio"), ArcStatusFormat.OnOff(_batteryPrio), ArcStatusFormat.Tone.Normal),
            (T("arc.lbl.charge"), _batteryChargeMode == 1 ? "on" : (_batteryChargeMode == 2 ? "off" : "auto"), ArcStatusFormat.Tone.Normal),
            (T("arc.lbl.reserve"), _batteryReserve.ToString("0", CultureInfo.InvariantCulture) + " %", ArcStatusFormat.Tone.Normal)
        };
        foreach (var (battery, onGrid) in GetBatteries(wired.Count > 0 ? wired : null))
        {
            string name = battery.Item.Name ?? battery.Item.Prefab.Identifier.ToString();
            string place = onGrid ? T("arc.lbl.samegrid") : T("arc.lbl.othergrid");
            float charge = battery.ChargePercentage;
            var tone = charge <= _batteryReserve ? ArcStatusFormat.Tone.Warn : ArcStatusFormat.Tone.Ok;
            batteryRows.Add((name, charge.ToString("0", CultureInfo.InvariantCulture) + " % (" + place + ")", tone));
        }

        if (asTable)
        {
            sb.Append('\n');
            sb.AppendLine(ArcStatusFormat.AsciiTable(
                T("arc.lbl.batteries"),
                new[] { T("arc.lbl.field"), T("arc.lbl.value") },
                RowsToCells(batteryRows), maxWidth));
        }
        else
        {
            ArcStatusFormat.AppendGroup(sb, T("arc.lbl.batteries"), batteryRows);
        }

        return sb.ToString();
    }

    private List<(string Label, string Value, ArcStatusFormat.Tone Tone)> BuildRodRows(Reactor reactor, int reactorNumber)
    {
        var rows = new List<(string, string, ArcStatusFormat.Tone)>();
        var container = reactor.Item.GetComponent<ItemContainer>();
        if (container?.Inventory == null)
        {
            return rows;
        }

        for (int slot = 0; slot < 4; slot++)
        {
            string label = T("arc.lbl.rod", ("r", (slot + 1).ToString(CultureInfo.InvariantCulture)));
            Item? rod = container.Inventory.GetItemAt(slot);
            if (rod == null)
            {
                rows.Add((label, T("arc.fuel.rod.empty"), ArcStatusFormat.Tone.Warn));
                continue;
            }

            float percent = rod.ConditionPercentage;
            if (percent <= 0f)
            {
                rows.Add((label, T("arc.fuel.rod.empty"), ArcStatusFormat.Tone.Error));
            }
            else if (percent <= _fuelWarnPercent)
            {
                rows.Add((label, T("arc.fuel.rod.low", ("x", percent.ToString("0", CultureInfo.InvariantCulture))), ArcStatusFormat.Tone.Warn));
            }
            else
            {
                rows.Add((label, T("arc.fuel.rod.ok", ("x", percent.ToString("0", CultureInfo.InvariantCulture))), ArcStatusFormat.Tone.Ok));
            }
        }

        return rows;
    }

    private static List<string[]> RowsToCells(IReadOnlyList<(string Label, string Value, ArcStatusFormat.Tone Tone)> rows)
    {
        var list = new List<string[]>();
        foreach (var row in rows)
        {
            list.Add(new[] { row.Label, row.Value });
        }
        return list;
    }
}