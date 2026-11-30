using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;

namespace ARC;

/// <summary>
/// Custom component for the ARC terminal. This slice links each terminal
/// to reactors through the SPEC 4.4 mirror wiring, reads reactor state,
/// and drives the three status lamps (SPEC 14.2.1).
/// </summary>
public class ArcTerminal : Powered
{
    // SPEC 9.2: warning / light at 55 C (heat protection starts reducing fission).
    private const float OverheatWarningCelsius = 55f;

    // SPEC 9.6: default low-condition warning.
    private const float LowConditionPercent = 30f;

    // SPEC 10: default per-rod fuel warning, with 2 percentage points of hysteresis.
    private const float FuelWarnPercent = 5f;
    private const float FuelWarnClearPercent = 7f;

    // SPEC 4.4.2: an input is live if a signal from that reactor arrived in the last second.
    private const double InputSignalFreshSeconds = 1.0;

    private static readonly (string TerminalInput, string ReactorOutput)[] SignalWires =
    {
        ("temperature_in", "temperature_out"),
        ("meltdown_warning_in", "meltdown_warning"),
        ("power_value_in", "power_value_out"),
        ("load_value_in", "load_value_out"),
        ("fuel_in", "fuel_out"),
        ("condition_in", "condition_out"),
        ("fuel_percentage_in", "fuel_percentage_left"),
    };

    private static readonly string[] ControlOutputs =
    {
        "shutdown",
        "set_fissionrate",
        "set_turbineoutput",
    };

    private static readonly string[] BrokenReactorRequiredInputs =
    {
        "temperature_in",
        "meltdown_warning_in",
    };

    // Per-rod fuel-warning latch, keyed by reactor item then slot index (SPEC 10.5).
    private readonly Dictionary<Item, Dictionary<int, bool>> _fuelWarnLatched = new();

    public ArcTerminal(Item item, ContentXElement element)
        : base(item, element)
    {
        IsActive = true;
    }

    public override void Update(float deltaTime, Camera cam)
    {
        base.Update(deltaTime, cam);
        UpdateStatusLamps();
    }

    private void UpdateStatusLamps()
    {
        var wired = GetWiredReactors();

        bool green = false;
        bool red = false;
        bool blue = false;

        if (wired.Count > 0)
        {
            float? gridLoad = null;
            float maxOutputSum = 0f;

            foreach (var reactor in wired)
            {
                bool overheat = reactor.Temperature >= OverheatWarningCelsius;
                bool lowCondition = reactor.Item.ConditionPercentage < LowConditionPercent;
                bool lowFuel = IsLowFuel(reactor);

                if (overheat)
                {
                    red = true;
                }

                if (lowCondition || lowFuel)
                {
                    blue = true;
                }

                // "Running normally": the reactor is switched on and is not overheating.
                // Low fuel or low condition can accompany this (green and blue together).
                if (reactor.PowerOn && !overheat)
                {
                    green = true;
                }

                maxOutputSum += reactor.MaxPowerOutput;
                gridLoad ??= GetGridLoad(reactor);
            }

            // SPEC 9.7: overload if grid load exceeds what the wired reactors can supply.
            // The 3-second "sustained" window in 9.7 is still a proposal and is not applied here.
            if (gridLoad is float load && maxOutputSum > 0f && load > maxOutputSum)
            {
                red = true;
            }
        }
        else
        {
            _fuelWarnLatched.Clear();
        }

        SetLamp("lamp_green", green);
        SetLamp("lamp_red", red);
        SetLamp("lamp_blue", blue);
    }

    private List<Reactor> GetWiredReactors()
    {
        var result = new List<Reactor>();
        foreach (Item other in Item.ItemList)
        {
            var reactor = other.GetComponent<Reactor>();
            if (reactor != null && IsWiredTo(reactor))
            {
                result.Add(reactor);
            }
        }

        return result;
    }

    /// <summary>
    /// SPEC 4.4: all 7 reactor signal outputs must reach the matching terminal
    /// inputs, and the 3 terminal control outputs must reach the matching
    /// reactor inputs. A broken reactor only has to send temperature and
    /// meltdown warning.
    /// </summary>
    private bool IsWiredTo(Reactor reactor)
    {
        Item reactorItem = reactor.Item;
        bool broken = reactorItem.ConditionPercentage <= 0f;

        IEnumerable<string> requiredInputs = broken
            ? BrokenReactorRequiredInputs
            : SignalWires.Select(w => w.TerminalInput);

        foreach (string inputName in requiredInputs)
        {
            var input = FindConnection(Item, inputName);
            if (input == null || !IsFreshSignalFrom(input, reactorItem))
            {
                return false;
            }
        }

        foreach (string outputName in ControlOutputs)
        {
            var output = FindConnection(Item, outputName);
            if (output == null || !OutputReachesReactorInput(output, reactorItem, outputName))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsFreshSignalFrom(Connection input, Item reactorItem)
    {
        Signal signal = input.LastReceivedSignal;
        return signal.source == reactorItem && signal.TimeSinceCreated <= InputSignalFreshSeconds;
    }

    private static bool OutputReachesReactorInput(Connection start, Item reactorItem, string inputName)
    {
        var seen = new HashSet<Connection>();
        var stack = new Stack<Connection>();
        stack.Push(start);

        while (stack.Count > 0)
        {
            Connection current = stack.Pop();
            if (!seen.Add(current))
            {
                continue;
            }

            if (!current.IsOutput && current.Item == reactorItem && current.Name == inputName)
            {
                return true;
            }

            foreach (Wire? wire in current.Wires)
            {
                Connection? other = wire?.OtherConnection(current);
                if (other != null)
                {
                    stack.Push(other);
                }
            }

            if (current.Recipients != null)
            {
                foreach (Connection recipient in current.Recipients)
                {
                    if (recipient != null)
                    {
                        stack.Push(recipient);
                    }
                }
            }
        }

        return false;
    }

    private bool IsLowFuel(Reactor reactor)
    {
        Inventory? inventory = reactor.Item.OwnInventory;
        if (inventory == null)
        {
            return false;
        }

        if (!_fuelWarnLatched.TryGetValue(reactor.Item, out Dictionary<int, bool>? latched))
        {
            latched = new Dictionary<int, bool>();
            _fuelWarnLatched[reactor.Item] = latched;
        }

        bool anyLow = false;
        var seenSlots = new HashSet<int>();

        for (int slot = 0; slot < inventory.Capacity; slot++)
        {
            seenSlots.Add(slot);
            Item? rod = inventory.GetItemAt(slot);
            if (rod == null)
            {
                // An empty slot is a separate message in SPEC 10.3, not "low fuel"
                // for the blue lamp (a single-rod loadout would otherwise always be blue).
                latched[slot] = false;
                continue;
            }

            float percent = rod.ConditionPercentage;
            latched.TryGetValue(slot, out bool wasLow);
            bool isLow = wasLow
                ? percent < FuelWarnClearPercent
                : percent < FuelWarnPercent;
            latched[slot] = isLow;
            if (isLow)
            {
                anyLow = true;
            }
        }

        foreach (int slot in latched.Keys.ToList())
        {
            if (!seenSlots.Contains(slot))
            {
                latched.Remove(slot);
            }
        }

        return anyLow;
    }

    private static float? GetGridLoad(Reactor reactor)
    {
        Connection? powerOut = FindConnection(reactor.Item, "power_out");
        if (powerOut?.Grid != null)
        {
            return powerOut.Grid.Load;
        }

        return reactor.Load;
    }

    private void SetLamp(string identifier, bool on)
    {
        foreach (LightComponent light in Item.GetComponents<LightComponent>())
        {
            if (light.Identifier == identifier && light.IsOn != on)
            {
                light.IsOn = on;
            }
        }
    }

    private static Connection? FindConnection(Item item, string name)
    {
        List<Connection>? connections = item.Connections;
        if (connections == null)
        {
            return null;
        }

        foreach (Connection connection in connections)
        {
            if (connection.Name == name)
            {
                return connection;
            }
        }

        return null;
    }
}
