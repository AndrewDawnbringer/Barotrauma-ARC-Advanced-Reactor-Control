using System.Collections.Generic;
using System.Globalization;
using Barotrauma;
using Barotrauma.Items.Components;

namespace ARC;

public partial class ArcTerminal
{
    /// <summary>
    /// Radio replies are chat, not a monospaced terminal: compact
    /// "label : value" lines, still coloured (the chat box renders the tags).
    /// Everything else is measured from the terminal GUI.
    /// </summary>
    private Layout CurrentLayout()
    {
        return _outputCapture != null ? Layout.Radio : Layout.Terminal(GetLineWidth());
    }

    private void WriteStatus()
    {
        WriteOutput("status", ArcOutput.BuildStatus(GatherStatus(), CurrentLayout(), T), CurrentLayout());
    }

    /// <summary>
    /// Writes one multi-line output. The terminal history keeps a limited number
    /// of lines (ArcStatusFormat.HistoryCap: 150 with the cap patch, else 60)
    /// and trims the oldest, so an output above the aim logs a warning to F3
    /// and one above the hard max is cut with a notice.
    /// </summary>
    internal void WriteOutput(string kind, List<string> lines, Layout lay)
    {
        if (lines.Count > ArcStatusFormat.TargetMaxLines)
        {
            DebugLog(kind + " output is " + lines.Count.ToString(CultureInfo.InvariantCulture)
                + " lines (aim " + ArcStatusFormat.TargetMaxLines.ToString(CultureInfo.InvariantCulture)
                + ", hard max " + ArcStatusFormat.HardMaxLines.ToString(CultureInfo.InvariantCulture)
                + ", history cap " + ArcStatusFormat.HistoryCap.ToString(CultureInfo.InvariantCulture) + ").");
        }

        lines = ArcStatusFormat.ClampLines(lines, T("arc.output.cut"), lay);
        WriteLine(string.Join("\n", lines));
    }

    internal void ReportRodsAfterOn()
    {
        var wired = new List<ReactorInfo>();
        foreach (ReactorInfo info in GatherReactors())
        {
            if (info.Wired)
            {
                wired.Add(info);
            }
        }

        Layout lay = CurrentLayout();
        List<string> lines = ArcOutput.BuildRods(wired, lay, T);
        if (lines.Count == 0)
        {
            return;
        }

        WriteOutput("on", lines, lay);
    }

    /// <summary>"fuel": only the fuel rods of the wired reactors (SPEC 6.2).</summary>
    private void WriteFuel()
    {
        var wired = new List<ReactorInfo>();
        foreach (ReactorInfo info in GatherReactors())
        {
            if (info.Wired)
            {
                wired.Add(info);
            }
        }

        if (wired.Count == 0)
        {
            WriteLine(T("arc.status.noreactor"), ArcStatusFormat.Tone.Error);
            return;
        }

        Layout lay = CurrentLayout();
        List<string> lines = ArcOutput.BuildRods(wired, lay, T);
        if (lines.Count == 0)
        {
            WriteLine(T("arc.fuel.none"), ArcStatusFormat.Tone.Warn);
            return;
        }

        WriteOutput("fuel", lines, lay);
    }

    private readonly Dictionary<Reactor, int> _reactorNumbers = new();
    private double _reactorNumbersTime = -1.0;

    /// <summary>The reactor's number in status (1, 2, ...), or 0; refreshed at most once a second.</summary>
    internal int ReactorNumberOf(Reactor reactor)
    {
        double now = Timing.TotalTime;
        if (_reactorNumbersTime < 0.0 || now - _reactorNumbersTime > 1.0)
        {
            _reactorNumbers.Clear();
            int n = 0;
            foreach (var (wiredReactor, _) in GetWiringReport())
            {
                n++;
                _reactorNumbers[wiredReactor] = n;
            }

            _reactorNumbersTime = now;
        }

        return _reactorNumbers.TryGetValue(reactor, out int number) ? number : 0;
    }

    private List<ReactorInfo> GatherReactors()
    {
        var list = new List<ReactorInfo>();
        int n = 0;
        foreach (var (reactor, missing) in GetWiringReport())
        {
            n++;
            var info = new ReactorInfo { Number = n };
            if (missing.Count > 0)
            {
                info.Missing.AddRange(missing);
                list.Add(info);
                continue;
            }

            info.Temperature = reactor.Temperature;
            info.Fission = reactor.FissionRate;
            info.Turbine = reactor.TurbineOutput;
            info.Fuel = reactor.AvailableFuel;
            info.Condition = reactor.Item.ConditionPercentage;
            info.Rods = GatherRods(reactor);
            list.Add(info);
        }

        return list;
    }

    private RodInfo?[]? GatherRods(Reactor reactor)
    {
        var container = reactor.Item.GetComponent<ItemContainer>();
        if (container?.Inventory == null)
        {
            return null;
        }

        var rods = new RodInfo?[4];
        for (int slot = 0; slot < 4; slot++)
        {
            Item? rod = container.Inventory.GetItemAt(slot);
            if (rod == null)
            {
                rods[slot] = null;
                continue;
            }

            float percent = rod.ConditionPercentage;
            RodState state = percent <= 0f ? RodState.Empty : (percent <= _fuelWarnPercent ? RodState.Low : RodState.Ok);
            rods[slot] = new RodInfo { State = state, Percent = percent };
        }

        return rods;
    }

    private StatusModel GatherStatus()
    {
        var model = new StatusModel
        {
            MasterOn = _masterOn,
            AutoMode = _autoMode,
            HeatProtection = _heatProtectionOn,
            AutoRestart = _autoRestart,
            HasPower = SupplyPresent,
            ProtectionLock = _protectionLock,
            LimitKw = _outputLimitKw,
            ConditionWarnPercent = _condWarnPercent,
            TerminalCondition = Item.ConditionPercentage,
            BatteryOn = _batteryOn,
            BatteryPrio = _batteryPrio,
            ChargeMode = _batteryChargeMode,
            BatteryReserve = _batteryReserve,
        };
        model.Reactors = GatherReactors();

        var wired = new List<Reactor>();
        foreach (var (reactor, missing) in GetWiringReport())
        {
            if (missing.Count == 0)
            {
                wired.Add(reactor);
            }
        }

        foreach (var (battery, onGrid) in GetBatteries(wired.Count > 0 ? wired : null))
        {
            model.Batteries.Add(new BatteryInfo
            {
                Name = battery.Item.Name ?? battery.Item.Prefab.Identifier.ToString(),
                Percent = battery.ChargePercentage,
                OnGrid = onGrid,
            });
        }

        return model;
    }
}