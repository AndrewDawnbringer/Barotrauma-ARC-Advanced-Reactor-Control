using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace ARC;

/// <summary>
/// ARC terminal: SPEC 4.4 wiring, 14.2.1 lamps, 7.3 automatic control, and arc commands.
/// </summary>
public partial class ArcTerminal : Powered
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

    private readonly Dictionary<Item, Dictionary<int, bool>> _fuelWarnLatched = new();

    // The official reference assemblies mark Terminal as internal, so the
    // component is reached through Item.Components and reflection (SPEC 6).
    private ItemComponent? _terminal;
    private int _historySeen;


    public ArcTerminal(Item item, ContentXElement element)
        : base(item, element)
    {
        IsActive = true;
    }

    public override void OnItemLoaded()
    {
        base.OnItemLoaded();
        _terminal = FindTerminalComponent(Item);
        if (_terminal != null && string.IsNullOrEmpty(GetTerminalWelcome(_terminal)))
        {
            SetTerminalWelcome(_terminal, T("arc.welcome"));
        }

    }

    public override void Update(float deltaTime, Camera cam)
    {
        base.Update(deltaTime, cam);
        if (!IsNetworkClient)
        {
            PollTerminalCommands();
            UpdateFeatures(deltaTime);
            UpdateControl(deltaTime);
        }
        UpdateStatusLamps();
    }

    /// <summary>
    /// The client assembly runs the simulation in single player (GameMain.Client is null).
    /// Dedicated-server and listen-server simulation runs in the server assembly.
    /// </summary>
    private static bool IsNetworkClient
    {
        get
        {
#if CLIENT
            return GameMain.Client != null;
#else
            return false;
#endif
        }
    }

    internal static string T(string key, params (string Name, string Value)[] vars)
    {
        LocalizedString text = TextManager.Get(key);
        string value = text.ToString();
        if (string.IsNullOrEmpty(value) || value == key)
        {
            // If the key is missing, ToString may still return the key or empty.
            value = string.IsNullOrEmpty(value) ? key : value;
        }
        foreach ((string name, string replacement) in vars)
        {
            value = value.Replace("{" + name + "}", replacement, StringComparison.Ordinal);
        }
        return value;
    }

    private void PollTerminalCommands()
    {
        _terminal ??= FindTerminalComponent(Item);
        if (_terminal == null)
        {
            return;
        }

        IList? history = GetMessageHistory(_terminal);
        if (history == null)
        {
            return;
        }

        if (_historySeen > history.Count)
        {
            _historySeen = 0;
        }

        for (int i = _historySeen; i < history.Count; i++)
        {
            object? message = history[i];
            if (message == null)
            {
                continue;
            }
            if (IsWelcomeMessage(message))
            {
                continue;
            }
            string line = GetMessageText(message)?.Trim() ?? "";
            if (line.Length == 0)
            {
                continue;
            }
            HandleCommandLine(line);
        }
        _historySeen = history.Count;
    }

    private static ItemComponent? FindTerminalComponent(Item item)
    {
        foreach (ItemComponent component in item.Components)
        {
            if (component.GetType().Name == "Terminal")
            {
                return component;
            }
        }
        return null;
    }

    private static readonly FieldInfo? MessageHistoryField = Type.GetType("Barotrauma.Items.Components.Terminal, Barotrauma")
        ?.GetField("messageHistory", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        ?? Type.GetType("Barotrauma.Items.Components.Terminal, DedicatedServer")
            ?.GetField("messageHistory", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    private static IList? GetMessageHistory(ItemComponent terminal)
    {
        return (MessageHistoryField ?? FindHistoryField(terminal))?.GetValue(terminal) as IList;
    }

    private static FieldInfo? FindHistoryField(ItemComponent terminal)
    {
        return terminal.GetType().GetField("messageHistory", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    }

    private static bool IsWelcomeMessage(object message)
    {
        FieldInfo? field = message.GetType().GetField("IsWelcomeMessage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return field != null && field.GetValue(message) is true;
    }

    private static string? GetMessageText(object message)
    {
        FieldInfo? field = message.GetType().GetField("Text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return field?.GetValue(message) as string;
    }

    private static string? GetTerminalWelcome(ItemComponent terminal)
    {
        return terminal.GetType().GetProperty("WelcomeMessage")?.GetValue(terminal) as string;
    }

    private static void SetTerminalWelcome(ItemComponent terminal, string text)
    {
        terminal.GetType().GetProperty("WelcomeMessage")?.SetValue(terminal, text);
    }

    internal void WriteLine(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (_outputCapture != null)
        {
            foreach (string line in text.Split('\n'))
            {
                if (!string.IsNullOrEmpty(line))
                {
                    _outputCapture.Add(line);
                }
            }
            return;
        }

        // SPEC 4.3 / 4.8.2: the display is dark while unpowered.
        if (!HasPower)
        {
            return;
        }

        _terminal ??= FindTerminalComponent(Item);
        if (_terminal == null)
        {
            return;
        }
        MethodInfo? send = _terminal.GetType().GetMethod("SendOutput", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        foreach (string line in text.Split('\n'))
        {
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }
            if (send != null)
            {
                send.Invoke(_terminal, new object[] { line });
            }
            else
            {
                _terminal.GetType().GetProperty("ShowMessage")?.SetValue(_terminal, line);
            }
        }
        IList? history = GetMessageHistory(_terminal);
        if (history != null)
        {
            _historySeen = history.Count;
        }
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

                if (reactor.PowerOn && !overheat)
                {
                    green = true;
                }

                maxOutputSum += GetReactorMaxOutput(reactor);
                gridLoad ??= GetGridLoad(reactor);
            }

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

    private List<(Reactor Reactor, List<string> Missing)> GetWiringReport()
    {
        var result = new List<(Reactor, List<string>)>();
        foreach (Item other in Item.ItemList)
        {
            var reactor = other.GetComponent<Reactor>();
            if (reactor == null)
            {
                continue;
            }
            List<string> missing = GetMissingWires(reactor);
            // Only mention reactors that have at least one wire to this terminal,
            // or that are fully wired.
            if (missing.Count == 0 || HasAnyWireTo(reactor))
            {
                result.Add((reactor, missing));
            }
        }
        return result;
    }

    internal List<Reactor> GetWiredReactors()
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

    internal bool IsWiredTo(Reactor reactor) => GetMissingWires(reactor).Count == 0;

    private List<string> GetMissingWires(Reactor reactor)
    {
        var missing = new List<string>();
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
                missing.Add(inputName);
            }
        }

        foreach (string outputName in ControlOutputs)
        {
            var output = FindConnection(Item, outputName);
            if (output == null || !OutputReachesReactorInput(output, reactorItem, outputName))
            {
                missing.Add(outputName);
            }
        }

        return missing;
    }

    private bool HasAnyWireTo(Reactor reactor)
    {
        Item reactorItem = reactor.Item;
        foreach (var (inputName, _) in SignalWires)
        {
            var input = FindConnection(Item, inputName);
            if (input != null && IsFreshSignalFrom(input, reactorItem))
            {
                return true;
            }
        }
        foreach (string outputName in ControlOutputs)
        {
            var output = FindConnection(Item, outputName);
            if (output != null && OutputReachesReactorInput(output, reactorItem, outputName))
            {
                return true;
            }
        }
        return false;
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

    internal static float? GetGridLoad(Reactor reactor)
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
