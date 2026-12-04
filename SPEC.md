# ARC - Advanced Reactor Control: specification

1) Status: **0.7 draft**, 2026-11-30. Not yet implemented.
2) Target version: Barotrauma `1.15.34.1`; ARC build `0.0.16` (source: FakeFishGames/Barotrauma `master`, `f3a7e78` = `1.15.33.2`, the newest published reference assemblies, which CI still compiles against; the hook points are identical in `1.15.34.1`, checked with an offline Harmony run against the installed game DLLs).
3) Technical basis: the game's official C# plugin API (since 1.15.30), plus Harmony (HarmonyX).
4) Changes since 0.1: **the LuaCs approach was dropped.** Version 0.1 was built on the LuaCsForBarotrauma mod. Version 0.2 uses the game's official C# plugin API instead, so the LuaCs-specific pieces (Lua hooks, the sandbox, `Networking.*`, `config.lua`) were removed. LuaCs is not a dependency.
5) Changes since 0.2: the open questions from section 20 were settled, and the decisions are recorded in the relevant sections. A few later tasks and tests remain (section 20).
6) Changes since 0.3: terminal condition tiers (4.8). When the terminal is broken, the reactors stay in cold shutdown and the console remains locked.
7) Changes since 0.4: if the terminal loses power while ARC is on and in control, the same cold shutdown and locked console apply as when it is broken. `arc off` still unlocks the console.
8) Changes since 0.5: bot behaviour (8.6) and radio control (6.3).
9) Changes since 0.6: the status lamps on the right side of the terminal (14.2.1): green = normal operation, red = alarm (overheating or overload), blue = low fuel or low reactor condition. The C# plugin drives them.
10) Markers: **[verified]** = checked in the game source or content files. **[test]** = needs to be tried on a prototype. **[proposal]** = Endy has not decided yet.
11) Technical details are in the research notes:
   1) `REACTOR.md`: how the reactor works (heat equation, output band, load, signals, network).
   2) `ARC-FORMULA-CHECK.md`: review and correction of the control formula, and batteries.
   3) `ARC-ITEM-DESIGN.md`: structure of the ARC item, reactor detection, power supply, multiplayer pitfalls.
   4) `ARC-DOCK-IDCARD.md`: docking, ID-card locks, and locking the reactor console.

## 1. Goals and principles

An item called the `ARC terminal`, used to control the ship's reactor (or reactors) with commands. Principles:

1) ARC **only controls a reactor that is wired to it** (4.4). When several reactors are wired in, load is split according to their maximum output (7.4).
2) **Automatic mode**: ARC sets the reactor from the load and holds temperature in the middle of the optimal band (7.3).
3) **Manual mode**: the crew sets the reactor, at the console or with commands. Protections still apply (7.5).
4) **Protections**: heat protection and meltdown protection, with fixed thresholds (section 9).
5) **Warnings**: per fuel rod, reactor condition, and overload, using lights, sound, and output signals.
6) **Batteries first**: ARC also manages batteries and supercapacitors on the same grid. If the batteries can cover the load, they carry all of it, and the reactor waits at warm idle (section 11).
7) **Docking**: at a friendly outpost, if power is actually coming from it, the reactor goes to warm idle and the batteries and supercapacitors charge. On undocking, everything is restored (section 12).
8) **Every important value is also available as an output signal**, so vanilla circuits can take it further (section 13).
9) **There is no vanilla (wiring-only) variant.** The C# plugin is the main line of work; a separate vanilla version is not being made at this time.

Out of scope:

1) Not a new reactor type: we control the vanilla `Reactor` component, we do not replace it.
2) The reactor console is locked while ARC is in automatic control (section 8). A semi-transparent overlay and a centred label are drawn on the existing console; no separate control panel is added to it.
3) There is no built-in circuit box in the ARC item (4.7).

## 2. Terms

| Term | Meaning |
|---|---|
| ARC | Advanced Reactor Control, the name of the system. |
| ARC terminal | The mod item (`arc_terminal`). |
| Plugin | The C# part of the mod (DLL), loaded through the game's official plugin API. |
| Reactor | An item that has the vanilla `Reactor` component (vanilla: `reactor1`). |
| Temperature | The reactor's `Temperature` value, between 0 and 100, shown as °C on the console. The wired `temperature_out` signal is a hundred times this (so 5000 is 50 °C). |
| Fission rate | `TargetFissionRate` (setpoint) and `FissionRate` (actual value). |
| Turbine output | `TargetTurbineOutput` (setpoint) and `TurbineOutput` (actual value). |
| Load | How much power (kW) the grid is asking for. |
| Maximum output | The reactor's real maximum output (kW), including upgrades and talents (`GetMaxOutput()`). |
| Master switch | `arc on` and `arc off`. When off, ARC does nothing, including protections. |
| Protection lock | After a protection shutdown, the reactor does not restart on its own (unless automatic restart is enabled). |
| Outpost | A sub of type `Outpost` or `OutpostModule` (`SubmarineInfo.IsOutpost`). |
| Captain | The player who has an ID card tagged `id_captain`. |

## 3. Architecture

1) **Plugin (C#, official API).** The entry point is the game's plugin interface. Services used: Harmony (patches), simple hooks (round start, update), item-component registration (a custom `ItemComponent` type for the XML), and networking [verified: `BarotraumaShared/SharedSource/Plugins/`].
2) **Custom component**: `ArcTerminal` (the name must be unique, because the game looks up components in XML by class name, and vanilla types take precedence) [verified, `ARC-ITEM-DESIGN.md` 1.1]. It derives from `Powered`, so it has a power draw (4.3).
3) **The server decides.** Anything that changes game state (reactor setpoints, battery charge rate, locks) is decided only on the server (or in the local game in single player). The client displays information and sends commands (section 16).
4) **The plugin reads and writes the reactor directly.** The wires only provide flavour and permission (4.4). Reactor setpoints are written directly, not through `set_*` signals, because those signals move the setpoint by at most 5 units per second [verified, `ARC-FORMULA-CHECK.md` A5].
5) **Harmony patches** (must be rechecked after every game update):
   1) locking the reactor console (section 8),
   2) the client-side reactor UI (lock overlay, automatic-control lamp, lever),
   3) bot reactor operation (`ReactorBase.CrewAIOperate`, 8.6),
   4) a broken ARC (`on`, in control): keep the controlled reactors in cold shutdown and the console locked; a power outage of 10 seconds or more while in automatic control does the same, then `autorestart` may restart below 45 °C (4.3, 4.8, 8.5),
   5) intercepting radio commands: `GameServer.SendChatMessage` in multiplayer, `CrewManager.AddSinglePlayerChatMessage` in single player (6.3),
   6) the terminal history cap: transpilers on `Terminal.ShowOnDisplay` and `Terminal.Load` (6.2, 0.0.12). This one is independent of the lock: if it cannot be applied, the lock still works and the history keeps 60 lines.

All of these patches live in `src/Shared/ArcHarmonyPatches.cs`. They hook game internals and must be rechecked after every game update. At runtime the plugin uses the `0Harmony.dll` that ships with the game (HarmonyX 2.16.0). The mod does not ship a copy. Local builds reference that file when `GameDir` is set; CI compiles against the HarmonyX 2.16.0 NuGet package (compile-time only).

6) File layout:

```
mod\
  filelist.xml
  PluginInfo.xml
  Items\arc_terminal.xml
  Texts\English.xml
  Texts\Hungarian.xml
  Windows\Client\ARCClient.dll
  Windows\Server\ARCServer.dll
src\                          (C# source, on the GitHub repository)
```

## 4. The ARC terminal item

### 4.1 Basics

1) A custom item with identifier `arc_terminal`, wall-mounted, with a terminal-style interface.
2) Components: `ArcTerminal` (command line, display, control), `ConnectionPanel` (pins, screwdriver required), `LightComponent` (three status lamps: green, red, blue, 14.2.1), an alarm sound, and `Repairable` (4.8).
3) Acquisition: placeable in the Submarine Editor, and craftable. Not sold in stores. Recipe: one vanilla terminal (`terminal`), one circuit box (`circuitbox`), one FPGA circuit (`fpgacircuit`), and 2 copper (`copper`), at the electrical fabricator, in 30 seconds, with electrical skill 50 (the same time and skill as the vanilla terminal; SPEC listed the ingredients, not the skill or time). A fabricated unit is attached and detached with a wrench, like the vanilla terminal.

### 4.2 Connections

The connection panel supports up to 256 pins, which is more than enough [verified, `ConnectionPanel.cs:12`].

Inputs:

| Pin | Display name | Purpose |
|---|---|---|
| `power_in` | `connection.powerin` | Power supply (4.3). |
| `temperature_in` | `arc.pin.temperature_in` | From the reactor's `temperature_out` output. |
| `meltdown_warning_in` | `connection.meltdownwarning` | From the reactor's `meltdown_warning` output. |
| `power_value_in` | `arc.pin.power_value_in` | From the reactor's `power_value_out` output. |
| `load_value_in` | `arc.pin.load_value_in` | From the reactor's `load_value_out` output. |
| `fuel_in` | `arc.pin.fuel_in` | From the reactor's `fuel_out` output. |
| `condition_in` | `arc.pin.condition_in` | From the reactor's `condition_out` output. |
| `fuel_percentage_in` | `connection.fuelpercentageout` | From the reactor's `fuel_percentage_left` output. |

Outputs toward the reactor:

| Pin | Display name | Goes to |
|---|---|---|
| `shutdown` | `connection.shutdown` | The reactor's `shutdown` input. |
| `set_fissionrate` | `connection.setfissionrate` | The reactor's `set_fissionrate` input. |
| `set_turbineoutput` | `connection.setturbineoutput` | The reactor's `set_turbineoutput` input. |

The remaining outputs (state, alarms, measured values) are in section 13.

The 7 signal inputs are in the same order as the vanilla reactor's matching outputs, and the 3 control outputs are in the same order as the reactor's matching inputs. Display names reuse the vanilla `connection.*` text keys when the vanilla label should stay as-is (`power_in`, `meltdown_warning_in`, `fuel_percentage_in` as `connection.fuelpercentageout`, and the 3 control outputs). Inputs whose vanilla label is an "out" name (`temperature_in`, `power_value_in`, `load_value_in`, `fuel_in`, `condition_in`) use custom `arc.pin.*` keys: English is the vanilla word with `_in` instead of `_out` (same casing), Hungarian uses `_be` instead of `_ki`.

Input names end in `_in` because pin names must be unique on an item, and ARC has its own `temperature_out` output.

### 4.3 Power supply

1) `ArcTerminal` derives from `Powered`, with `powerconsumption` of 50 kW, and has a `power_in` input [verified, `ARC-ITEM-DESIGN.md` 3.1].
2) **Grid sense (0.0.16).** The vanilla `HasPower` (voltage at least `MinVoltage`, 0.5) is not used for outages any more: a large load pulls the voltage below 0.5 while the supply is still there, and 0.0.15 then took an overload for a power loss (repeated warnings, and a cold shutdown after 10 s of a deep overload). ARC now reads the terminal's `power_in` grid (`GridInfo.Power`, `.Load`, `.Voltage`): a **real power loss** is no grid (not wired) or no supply on it (`Power` below 1 kW); supply present with the load above it is an **overload** (9.7), never a power loss. Voltage on `power_in` is used only as a grid-sense signal. It never gates commands or automatic control.
3) Commands always work whether or not the terminal has voltage; there is no "no power" command reply. Automatic control also runs without voltage: on a cold, dark ship, `on` then `auto` starts the reactor (`PowerOn` on, fission and turbine targets written) the same way a hand start would.
4) Outage handling applies only if ARC is on, in automatic mode, owns the reactor, and had already been controlling it with power present. A fresh cold start (the terminal never had voltage) just starts the reactor and does not raise an outage warning or shut down. In **manual** mode a power loss is not an ARC outage; the console stays unlocked and ARC's protections still apply (7.5).
5) Timing (`ArcPowerMonitor`, named constants): a real loss starts after it has lasted 1.5 s; then one warning goes to the terminal, the F3 console, the log, and the radio. The 10-second countdown runs from the start of the loss and only while the loss lasts: if the supply returns briefly it **pauses** instead of resetting, and a return of supply that is sagging (an overload) also only pauses it. The loss clears after the voltage has stayed at or above 0.5 for 5 s ("Power restored", once). If the loss reaches 10 seconds, the controlled reactors go into a safe cold shutdown (`PowerOn` off, setpoints 0) and the protection lock is set, once per loss. `autorestart` (on by default) then restarts only below 45 °C (9.4), and does not wait for terminal voltage to return. **An overload never shuts a reactor down.**
6) The console lock stays only while auto mode and the master switch are still on; `off` or `manual` release the console lock (8.1, 8.5). An outage does not release the console lock or the protection lock. `off` always releases both (8.5), including while the terminal has no power. The vanilla Terminal component is not `Powered` and has no voltage gate on input or display; ARC keeps the display and the input usable without power.
7) The status `Terminal power` line shows supply present (not the vanilla voltage threshold).

### 4.4 Mirror wiring (reactor signals and control wires)

Endy's decision: the plugin reads the reactor directly, but **the terminal must be wired as if it were working from the wires**. The wiring is therefore cosmetic, but required.

1) A reactor counts as wired if all **7 of its signal outputs** run to the matching terminal inputs, and the terminal's **3 control outputs** run to the matching reactor inputs.
2) Check on the 7 inputs: the source of the incoming signal (`signal.source`) is the reactor itself. This still holds through a plain wire, a junction box pass-through, a relay, and a circuit box. It does not hold through a logic item (memory, adder), because that item sends a new signal with itself as the source [verified, `ARC-ITEM-DESIGN.md` 2.2]. An input is live if a signal from the reactor arrived on it in the last 1 second (game clock). Since 0.0.14 ARC records this itself: the terminal overrides `ReceiveSignal` and keeps the time of the last signal per input pin **and per source** (`ArcSignalRecord`). Vanilla `Connection.LastReceivedSignal` keeps only one signal per pin, so with two reactors on one shared input only the reactor that sent last in the frame was seen, and the other was shown as missing wires (0.0.13 bug; which one depended on the update order). Entries of removed items and entries older than 10 s are pruned every 5 s, and the record is cleared when the terminal item is removed.
3) Exception: a broken reactor only sends `temperature_out` and `meltdown_warning`, not the rest. For a broken reactor, missing values on the other inputs are therefore not treated as a wiring fault.
4) Check on the 3 outputs: the wires from those pins reach the reactor input of the same name (directly, or through a relay and a junction box). This only needs to be recomputed when the wiring changes, not every frame.
5) **ARC does not send a signal on the 3 control outputs.** A real `set_fissionrate` or `set_turbineoutput` signal would start the reactor's slow, 5-units-per-second signal control and would fight the direct write [verified, `ARC-FORMULA-CHECK.md` A5]. `shutdown` shuts the reactor down for any value (including "0"), so nothing is sent on that pin either.
6) If wiring is missing:
   1) ARC does not control that reactor,
   2) the terminal display and the `arc status` reply name which reactor is missing which wire (for example: "Reactor 1: missing: fuel_in, set_turbineoutput"),
   3) no chat message is sent,
   4) if no reactor is properly wired, the display shows "No reactor connection" (text key, 14.4), and ARC controls nothing.
7) More than one reactor may be wired in. Several wires may run to one input (5 by default), because reactors can be told apart by signal source: each reactor is checked against its own entry of the per-pin, per-source record (item 2), so every reactor on a shared input counts, in any update order, and the load is split across all of them (7.4). A logic item between a reactor and the pin still breaks that reactor's link.
8) If two terminals are wired to the same reactor: a warning is shown, and the first terminal wins (7.1).

### 4.5 Same grid only

1) The plugin groups reactors by power grid (`Connection.Grid`). A group's load is shared only among reactors on the same grid (7.4).
2) ARC finds batteries from the grid, with no extra wiring: it only manages those on the same grid as the controlled reactors (11.1).

### 4.6 XML sketch

The live item is `mod/Items/arc_terminal.xml`. The body, decorative cable overhangs, header glow, and indicator lights use the final14 textures (`arc_terminal_final14_*.png`). Status-lamp and header LightComponents use `alphablend="true" so the baked worn-lit overlays are drawn on the item (game-style alpha-over). Indicator lights have `range="0" so they do not wash the room light map. The sketch below is the pin list and the other SPEC-defined components; it is not a full copy of the file.

```xml
<Item identifier="arc_terminal" category="Electrical,Machine" tags="arc" scale="0.5">
  <Sprite texture="%ModDir%/Items/arc_terminal_final14_body.png" sourcerect="0,0,264,328" depth="0.8"/>
  <ArcTerminal canbeselected="true" selectkey="Select" powerconsumption="50" minvoltage="0.5" msg="ItemMsgInteractSelect">
    <GuiFrame relativesize="0.4,0.45" anchor="Center" style="ItemUI"/>
    <!-- ID-card lock: off by default, can be added per placed terminal in the Submarine Editor (5.2) -->
  </ArcTerminal>
  <ConnectionPanel selectkey="Action" canbeselected="true" msg="ItemMsgRewireScrewdriver" hudpriority="10">
    <GuiFrame relativesize="0.2,0.32" minsize="400,350" maxsize="480,420" anchor="Center" style="ConnectionPanel"/>
    <RequiredItem items="screwdriver" type="Equipped"/>
    <input name="power_in" displayname="connection.powerin"/>
    <input name="temperature_in" displayname="arc.pin.temperature_in"/>
    <input name="meltdown_warning_in" displayname="connection.meltdownwarning"/>
    <input name="power_value_in" displayname="arc.pin.power_value_in"/>
    <input name="load_value_in" displayname="arc.pin.load_value_in"/>
    <input name="fuel_in" displayname="arc.pin.fuel_in"/>
    <input name="condition_in" displayname="arc.pin.condition_in"/>
    <input name="fuel_percentage_in" displayname="connection.fuelpercentageout"/>
    <output name="shutdown" displayname="connection.shutdown"/>
    <output name="set_fissionrate" displayname="connection.setfissionrate"/>
    <output name="set_turbineoutput" displayname="connection.setturbineoutput"/>
    <!-- the outputs from section 13 are not in the first control pass -->
  </ConnectionPanel>
  <!-- Terminal UI (Select): arc commands. Holdable+Body: wrench mount. Fabricate: see 4.1. -->
  <!-- three status lamps (green, red, blue), driven by the C# plugin, see 14.2.1 -->
  <!-- Repairable: a 1:1 copy of vanilla reactor1, see 4.8 -->
</Item>
```

### 4.7 Circuit box: a companion item, not built in

1) A built-in circuit box (as the lower part of the ARC item) was **rejected**. Reasons [verified, `ARC-ITEM-DESIGN.md` 1.5-1.6]:
   1) the box treats every pin on the item as its own input or output, including the power and reactor pins,
   2) selecting the item also opens the box editor next to the terminal,
   3) the plugin can only feed signals into the box through its input nodes.
2) Later (not in the first pass): a **separate vanilla circuit box** that can be mounted under the terminal and wired to the terminal outputs. That needs no plugin work; the game already handles saving and sync.

### 4.8 Repair and terminal condition

The terminal's `Repairable` component is **a 1:1 copy of vanilla `reactor1`**, based on `reactor.xml` [verified].

1) Header: `electricalrepairsheader`. Can only be repaired with an equipped screwdriver (`RequiredItem type="equipped"`). Required skill: `electrical` 55 (Electrical Engineering).
2) Wear: `deteriorationspeed` 0.125 / s, with a random delay between 120 and 720 s (`mindeteriorationdelay` / `maxdeteriorationdelay`). Repair starts below 50% (`RepairThreshold` 50). Repair time: 5 s with enough skill, 25 s with little skill (`fixDurationHighSkill` 5, `fixDurationLowSkill` 25).
3) Natural wear **stops at 10%** (`MinDeteriorationCondition` 10). Wear can therefore take the terminal into limited operation (below 20%), but it only reaches 0% (broken) from external damage: explosion, fire, EMP, or sabotage. The sabotage floor is also 10% (`minsabotagecondition` 10).
4) Below 50%, the terminal's power draw increases (vanilla `Repairable.AdjustPowerConsumption`, 1.5× at 0%).
5) A failed repair causes the same electric shock as on the reactor (`OnFailure`: stun, shock, burn, spark). Below 50%, the same smoke particles appear (`damagebubbles`, `DarkSmoke`), and below 15% `heavysmoke` as well.
6) Wear only proceeds if the terminal has power (`Powered.ShouldCauseDeterioration` = `HasPower`). On a friendly outpost, spontaneous wear pauses under the vanilla rule.

#### 4.8.1 Condition tiers (Endy's decision)

The tiers apply to the terminal's own condition (`Condition`), not the reactor's. At 50% and above it is fully operational, below 50% it is in degraded operation, below 20% in limited operation, and at 0% it is broken.

1) **50% and above: fully operational.** Control, the display, and protections work as usual.
2) **Below 50%: degraded operation.** Load is followed more slowly and less accurately, the display sometimes flickers, and a warning is shown on the UI, in the `arc status` reply, and on the `alarm_out` output. Annoying, not dangerous. Follow speed is half of normal, and the setpoint is tracked with a ±5 percentage-point error [proposal].
3) **Below 20%: limited operation.** Only safe idle and heat protection run, and output is held at a fixed, conservative level. Load is not followed. The ship is weaker, but safe. The fixed level: turbine at 25% of maximum output, temperature around 50 °C [proposal].
4) **0% (broken, from damage only):** the controlled reactors go into a **safe cold shutdown** (`PowerOn` off, setpoints 0). ARC **does not hand the reactor back** to manual control, and **the console stays locked**. Reason: in combat nobody can run the reactor by hand, and it would melt down. A quick screwdriver repair restores it; a separate `arc restart` is not required.
5) **Heat protection still works at the lowest tier, and stays available to the end:** at 0%, and even after everything else has stopped. At 0% it cannot be turned off, even if `arc hp off` would otherwise apply.

#### 4.8.2 Unpowered and broken

A broken terminal still triggers an immediate safe cold shutdown. A power outage does not: voltage is only a grid-sense signal (4.3). The console lock stays only while auto mode and the master switch are still on; `off` or `manual` release it immediately (8.1, 8.5). Heat protection still applies wherever it can. They differ in how they recover and in what the display shows.

1) **No power** (`on`, in automatic control, the terminal is not broken): every command still works; there is no "no power" reply. Automatic control continues, and on a fresh cold start the reactor is started (`PowerOn` on, targets written) without an outage warning. A real outage (ARC was already controlling in auto with power, and still owns the reactor) first warns on the terminal, F3, and the log. If power returns within 10 seconds, the timer resets and the reactor is not shut down. If the outage lasts 10 seconds or more, the controlled reactors go into a safe cold shutdown and the protection lock is set. `autorestart` (on by default) then restarts only below 45 °C, without waiting for terminal voltage to return; otherwise `restart` is required, under the same rule.
2) **Broken terminal** (0%): the display shows the broken state and that a repair is needed (the broken-state announcement still requires the terminal to have voltage so the message can be shown). A quick screwdriver repair restores it; a separate `restart` is not required. After the repair, the no-power rule in (1) applies if the terminal still has no voltage. A broken terminal does not by itself keep a lock if ARC is in manual mode or off.
3) `off` (the master switch) always unlocks the console independently of this (8.5), and always releases the protection lock.

## 5. Access

### 5.1 Open by default

By default, anyone who can reach the terminal may use it (under the game's own `CanInteractWith` rules).

### 5.2 ID-card lock, per placed terminal

1) The vanilla mechanism: `RequiredItem type="Picked"` on the `ArcTerminal` component. This can be set per placed terminal in the Submarine Editor, the same way as on doors and cabinets [verified, `ARC-DOCK-IDCARD.md` 2.1]. Example: `id_captain,id_engineer` (the comma means any one of them is enough).
2) The tags are on the card, not on the player. Anyone who takes or finds the card can get in [verified, `ARC-DOCK-IDCARD.md` 2.2].
3) Without a card, the terminal cannot be selected. In multiplayer the server rechecks the card on every incoming command, because the game's `CanClientAccess` check does not look at the card.
4) The connection panel is a separate component; the card lock does not apply to it (a screwdriver is required there).

### 5.3 PIN

1) An optional 4-digit PIN. The captain sets it with `pin set <4 digits>` and clears it with `pin clear` (on the radio: `arc pin set` / `arc pin clear`). The captain is recognized by the character's job (`JobIdentifier` / `HasJob("captain")`), the ID card's job (`IdCard.OwnerJobId` / `OwnerJob.Identifier`), and the card item tags `id_captain` and `jobid:captain`. `OwnerTagSet` / `OwnerTags` alone are not used as the captain check.
2) If a PIN is set, and the player has not unlocked the terminal yet in this round, the terminal itself prompts: the display shows "PIN:", and the player types **only the 4 digits**, with no command. The typed digits are shown as asterisks. After a successful entry, that player is not prompted again for the rest of the round. Since 0.0.16 `pin <4 digits>` is also accepted as the entry, on the terminal and on the radio (6.3.7).
3) Failed attempts:
   1) after 3 failed attempts, no further attempt is allowed for 60 seconds,
   2) after 5 failed attempts, the terminal enters **lockdown** (5.4).
4) The failed-attempt counter is **shared per terminal**, not per player.
5) The typed PIN does not appear in the terminal history and is not written to the server log.
6) The PIN is stored with the terminal's saved data (section 15). It is not encrypted: anyone who opens the submarine file can see it. This must be stated in the mod description.
7) In the submarine editor's Test Mode the test character may have no job. If the character has no job, `pin` and `lockdown` are allowed when that character is the controlled character and holds any ID card (`IdCard` / `identitycard`). This exception applies only in Test Mode. In a real round the job or captain tags still apply.

### 5.4 Lockdown

1) In lockdown the terminal accepts no commands. The exception is `lockdown off` (on the radio: `arc lockdown off`), which only the captain may issue.
2) `lockdown on` (on the radio: `arc lockdown on`): the captain can also put the terminal into lockdown by hand.
3) During lockdown, ARC control, protections, and warnings **keep running** with the last settings. Only commands are blocked.
4) Clearing the lockdown resets the failed PIN-attempt counter.

## 6. Commands

### 6.1 Rules

1) On the terminal, commands have no prefix: the first word is the command (`status`, `on`, `help`). The `arc` prefix is not an alias on the terminal; a leading `arc` is treated as an unknown command.
2) On the radio, the `arc` prefix is mandatory (`arc status`, `arc help`). Without it, the line is ordinary radio chat and is not handled as a command (6.3).
3) Case does not matter, and extra spaces are ignored. The `%` sign is optional, and both a comma and a decimal point are accepted.
4) Setter commands with no parameter print the current value.
5) On bad input, the reply says what is wrong and what to type.
6) A line is at most 200 characters (the game's chat-message limit). Long replies are split across several lines. Since 0.0.14 every output has **one datum per line**: one value per `label : value` line (each fuel rod, battery, missing wire, and help command on its own line; a list such as the missing wires puts its first item next to the label and the others below it, in the value column). The only exceptions are the reactor tables that `status` uses to stay within the line budget (6.2). A radio reply is sent as **one** chat message: the lines are joined with line breaks, blank lines dropped, and a new message is started only where the 200-character chat limit forces it (if the plain text needs fewer messages than the coloured text, the plain text is sent). Every multi-line reply (`status`, `help`, `help <topic>`, `help <command>`, `log`, and the fuel rods after `on`) uses the pre-0.0.11 layout (since 0.0.13): groups of aligned `label : value` lines under a `-- Group --` heading, with full words and no abbreviations. The label column is padded to the longest label of the group (at most half the width; a longer label wraps inside its column) and the values wrap on words in theirs; a short value piece such as `Fission 33 %` or `Rod 2: empty` is never split. The width is measured from the terminal GUI (F3 shows `Terminal line width: ...`; the dedicated server, which has no GUI, assumes 62). Below 24 characters, or when the value column would be narrower than 10, the labels are not padded (compact `label : value` lines with a two-space hanging indent). As a last step every line written to the terminal is wrapped on words to the measured width (the colour tags are kept whole), and a line whose tags would take it over 200 characters is sent without its tags. Radio replies are chat, which is not monospaced, so they always use the compact form; the chat box runs the same `RichString` markup, so they keep their colours. The `table` and `tabletest` commands were removed in 0.0.13; their measurements are kept in `docs/TABLE-MEASUREMENTS.md`. The Terminal runs `RichString.Rich` on every line, so `‖color:#RRGGBB‖…‖color:end‖` markup is used for tones: headers `#66CCFF`, OK `#33CC33`, warning `#FFD800`, error `#FF3333` (`[WARNING]` and `[ALERT]` lines get the warning and error tone in any language). The serialized `Terminal.TextColor` is never written; the default stays the fixed lime 50,205,50. The item has `UseMonospaceFont` on, which selects `GUIStyle.MonospacedFont`. **Length limit and history cap:** the vanilla Terminal keeps only the newest 60 history lines (`private const int MaxMessages = 60`) and trims the oldest from the front. Since 0.0.12 ARC raises this to 150 for its own terminals (`ArcHistoryLimit.ArcCap`, never more than 200, the number of lines one chat-sized message could fill). A const is inlined by the compiler, so a Harmony transpiler (`ArcTerminalCapPatch`) replaces the literal `ldc.i4.s 60` in `Terminal.ShowOnDisplay` (history list on client and server, plus the GUI list box on the client: 2 literals on the client, 1 on the dedicated server) and in `Terminal.Load` (the loop that restores saved lines: 1 literal) with `ArcTerminalCapPatch.Cap(terminal)`, which returns 150 for a terminal whose item has an ARC terminal component and 60 for any other terminal. The constructor (list capacity only) and the network code are not touched: the server sends one string of at most 200 characters per history line, with no line count in the message. The patch checks the exact IL first and applies both methods or none; if a game update changes it, ARC logs one line to F3 and the history stays at 60 (`ArcStatusFormat.HistoryCap` then reports 60, and the F3 warnings and the cut follow it). The cap only changes how many old lines stay visible: the budget of this section is unchanged, and every reply is still designed to stay at or below 40 lines. The hard max is 50: a longer output is cut with a notice, and anything above 40 is logged to F3. `log` drops its oldest rows to fit, and `help` is split into an overview, topics, and commands for the same reason. The 0.0.4 history-trim sync (`ArcHistoryCursor`) still finds new commands, and the poller reads all new command lines before it runs any, so a long reply cannot shift them.
7) Rate limit: at most 5 commands per second per terminal.
8) Command words are English and are not translated. Replies appear in the player's own language (14.4).
9) A command may come from the terminal or from the radio (6.3). A radio command is subject to the same PIN, ID card, lockdown, and failure counter.
10) `help` on the terminal lists the unprefixed commands. `arc help` on the radio lists the same commands with the `arc` prefix. `help` prints an overview of topics (`control`, `safety`, `access`, `alerts`, `info`; the translated topic names also work). `help <topic>` lists the commands of one topic with a one-line description each. `help <command>` (or `arc help <command>` on the radio) describes the command in aligned lines: a short description, usage, an example, and the allowed values. `help help` (or `arc help help`) is a valid one-sentence explanation, not an error.

### 6.2 Full command list

The table shows the terminal form. On the radio, put `arc` in front of each command (`arc status`, `arc pin set 1234`).

| Command | Effect | Default |
|---|---|---|
| `help [topic or command]` | An overview of topics, the commands of one topic, or a detailed description of one command (6.2 item 10). | |
| `status` | Full state in groups of aligned `label : value` lines with full words: a Control group (master switch, mode, heat protection, auto restart, terminal power, terminal condition, the protection lock and the output limit when set, the number of wired reactors), one group per wired reactor (temperature, fission, turbine, fuel, condition, then `Rod 1` to `Rod 4`, one per line), one group per reactor with missing wiring (one missing wire per line), a Batteries group (management, priority, charge, reserve, then one line per battery on the same grid), and a "Batteries on a separate grid" group when there are any (0.0.14). If that is longer than 40 lines and two or more reactors are wired, the reactors are shown as a table instead, whichever is shorter and fits the width: one row per reactor in fixed columns with full-word headers (plus a fuel rod table), or one row per quantity with one column per reactor (the matrix, which fits down to about 40 characters and is split into several tables if the reactors do not fit side by side; on the radio it is one compact row per quantity). Headers are cyan, OK values green, warnings yellow, errors red. Measured at width 62 (0.0.14, 2 batteries): 28 lines for 1 reactor, 39 for 2 reactors (groups), 29 for 4 reactors (columns); 45 in the worst measured case (4 reactors, 6 batteries with long names, a lock, a limit, and a missing wire). At width 40 that worst case is 54 lines, so the budget cut (6.1) ends it with the cut notice. | |
| `on` / `off` | Master switch. When off, ARC does nothing (including protections, warnings, battery management, and docking), and the reactor console unlocks. | off |
| `auto` / `manual` | Operating mode. | auto |
| `fission <0-100>` | Manual mode: fission-rate setpoint. Error in automatic mode. | |
| `turbine <0-100>` | Manual mode: turbine-output setpoint. Error in automatic mode. | |
| `limit <kW>` / `limit off` | Upper cap on the combined output of the reactors (7.6). Replaces the old `arc output`. | off |
| `hp on\|off` | Heat protection on/off (9.2). | on |
| `autorestart on\|off` | Automatic restart after a protection shutdown, once the reactor has cooled (9.4). | on |
| `fuel` | Only the fuel rods of the wired reactors, one per line (`Reactor n rod r : x %`), in the same format and colours as the rod lines of `status` (0.0.15). On the radio the same lines in the compact form. Without a wired reactor: the `status` no-reactor error; without rods: a warning. | |
| `restart` | Clears the protection lock, an emergency shutdown, or a cold shutdown after power loss, and restarts, but only below 45 °C (9.4). | |
| `fuelwarn <1-50>` | Fuel-warning threshold, per rod, in percent (section 10). | 5% |
| `cond <0-100>` / `cond off` | Reactor-condition warning threshold, in percent (9.6). | 30% |
| `overload on\|off` | Overload warning: the load is higher than the reactors can supply (9.7). | on |
| `dock on\|off` | Docking automation on/off (section 12): warm idle and charging at a friendly outpost. | on |
| `battery on\|off` | Battery management on/off (section 11). This also does not run under `off`. | on |
| `battery prio on\|off` | Battery priority: the batteries carry the load first (11.3). | on |
| `battery charge on\|off\|auto` | Charging: `on` always, `off` never (both override docking charge), `auto` lets ARC decide (11.4). | auto |
| `battery reserve <0-100>` | Reserve: below this percentage ARC holds the batteries back and the reactor carries the full load (11.3). | 10% |
| `pin <4 digits>` | Enter the PIN (5.3), on the terminal or the radio (`arc pin 1234`); same counter, wait and lockdown as the digits alone (0.0.16). | |
| `pin set <4 digits>` / `pin clear` | Set or clear the PIN, captain's card only (5.3). Entering the PIN is not a command: the terminal prompts for it. | no PIN |
| `lockdown on\|off` | Lockdown on/off, captain only (5.4). | off |
| `radio on\|off` | The only switch for ARC text on the radio: accepting radio commands (6.3) and sending ARC's own radio alerts (14.2). `chat` was removed in 0.0.15. | on |
| `alarm on\|off\|test` | Alarm sound on/off, or a test. | on |
| `light on\|off` | Alarm light on/off. | on |
| `log [n]` | The last n events (protection, docking, alarm, lockdown) with timestamps. | n = 10 |
| `cls` | Clears the messages shown on the terminal, the same way the vanilla `clear_text` input does; in multiplayer the clients clear their view through the ARC sync event. Terminal only: `arc cls` on the radio replies that it works only on the terminal and does nothing (0.0.16). Hungarian: `törlés`, `képernyőtörlés`, `töröl`. | |

Command words themselves are unchanged from earlier drafts; only the terminal prefix was dropped (6.1).

Changes from the 0.1 list:

1) Dropped: `arc scram` (the `off` command releases the lock instead, 8.3), `arc mode auto|manual` (`arc auto` and `arc manual` instead), `arc reactor on|off`, `arc target`, `arc mp` (meltdown protection cannot be turned off, except with the master switch), `arc ack`, `arc list`, `arc select`, `arc reset`.
2) Renamed: `arc flv` became `arc fuelwarn`, `arc output` became `arc limit <kW>`.
3) New: `arc autorestart`, `arc cond`, `arc overload`, `arc battery ...`, `arc pin ...`, `arc lockdown`, `arc radio`, `arc light`; `arc fuel` (0.0.15).
4) Removed in 0.0.15: `arc chat` (its job is now `arc radio`, 14.2).

### 6.3 Radio control (Endy's decision)

Commands may also be issued over radio chat if the player has a headset (a picked-up `WifiComponent` linked to chat), the device can transmit, and the player is within the terminal's radio range. On the radio the `arc` prefix is mandatory (`arc status`, `arc help`); without it the line is ordinary radio chat. The same PIN, ID card, lockdown, and failure counter apply as at the terminal. `radio on|off` (on the radio: `arc radio on|off`), on by default.

1) **This is feasible** without an official chat hook, using Harmony patches [verified, source: FakeFishGames/Barotrauma `f3a7e78`]. The official plugin API (`HookDelegates.cs`) does not offer a chat event.
2) Multiplayer: the client message arrives through `ChatMessage.ServerRead` (`GameServer.ClientReadIngame`, 1518), then `GameServer.SendChatMessage` decides the type and, for radio, checks `ChatMessage.CanUseRadio` (4031-4034). The plugin patches `SendChatMessage`: if the type is radio, the text is an ARC command, `arc radio` is on, and the player is in range, the command is processed.
3) Single player: in `CrewManager` chat input, the type becomes `ChatMessageType.Radio` if radio mode or the `r`/`radio` prefix is used and `CanUseRadio` is true (CrewManager.cs, 168-181). The plugin patches `CrewManager.AddSinglePlayerChatMessage`. [test]: the command reaches the plugin in both single player and multiplayer.
4) Radio is recognized when the type is `ChatMessageType.Radio` and `CanUseRadio` is true. That checks whether the character's inventory has a picked-up item with a `WifiComponent`, whether `LinkToChat` is on, and whether `CanTransmit` is true (not jammed, and `HasRequiredContainedItems` is satisfied). The vanilla `headset` (`Content\Items\Jobgear\misc.xml`) has a range of 35000 and `LinkToChat` is on. Since the 0.18 update this headset **has no** required battery: the `CanTransmit` contained-items check is true on an empty list. If another radio item requires a battery, the game already asks for it.
5) Distance: the ARC terminal **does not** get a `WifiComponent`, so the terminal needs no battery and no channel. The plugin compares the distance between the player's picked-up radio `WorldPosition` and the terminal `WorldPosition` with the radio's `Range`, the same way `WifiComponent.CanReceive` uses the sender's range (162-180). The terminal position is more accurate than the submarine origin.
6) If several terminals are in range, the command reaches the nearest one the player is allowed to use (card and lockdown; a PIN is then entered on that terminal).
7) The plugin **swallows** the radio command (and the PIN in particular): it is not broadcast as a radio transmission to others. The reply is a direct message to the sender (`SendDirectChatMessage`, or the local chat in single player), packed into as few chat messages as possible (6.1). The PIN is therefore not overheard.
   1) **PIN over the radio (0.0.16):** radio commands respect the PIN exactly like the terminal. While a PIN is pending for the sender, `arc pin 1234` (or the 4 digits alone) is the entry, checked by the same code with the same shared failed-attempt counter, 60-second wait after 3 failures, and lockdown after 5 (5.3, 5.4). Any other radio command gets "PIN required" and does nothing. `arc pin 1234` may reach a terminal in lockdown, like the digits alone, so an entry is possible there. `arc pin set` / `arc pin clear` are unchanged (captain only).
   2) The entry is never echoed: the chat message is swallowed (not broadcast, not written to the server log), the reply goes only to the sender and contains no digits, and a radio entry does not draw the asterisks on the terminal screen.
8) Ordinary (non-radio) chat does not control ARC. Voice chat (VOIP) does not either. The terminal UI keeps working as usual, including when `arc radio` is off.
9) Limits: if the radio is jammed (`JamTimer`), `CanUseRadio` is false and the command does not go through. There is no channel matching on the terminal, because it has no wifi component. [test]: edge of range, another submarine, jamming, no card, PIN over the radio.

### 6.4 Localized command words (0.0.15)

1) Every command word, value word (`on`, `off`, `auto`, `test`), `battery` option (`prio`, `charge`, `reserve`) and `pin` option (`set`, `clear`) has a text key `arc.kw.<id>` (`arc.kw.val.<id>`, `arc.kw.battery.<id>`, `arc.kw.pin.<id>`). The value is a comma-separated list of alternatives. English.xml holds the English words, so English always works; Hungarian.xml holds the Hungarian words, for example `súgó`, `állapot`, `rudak, fűtőrúd`, `akku`, `töltés`, `sziréna`, `próba, teszt`, `pin új 1234`.
2) Matching ignores case and accents in any mix (`sugo`, `súgo` and `SÚGÓ` are all `help`): both sides are decomposed (NFD), the combining marks are dropped, and the result is lower-cased.
3) Each word is mapped to its English id before the command switch, so the rest of the code sees only English. The first argument is translated in its own scope (a `help` topic or command, a `battery` option, a `pin` option); the other arguments as values. PIN digits and numbers stay as typed.
4) Which table applies: the English words always; the Hungarian words when the game language is Hungarian, and on a dedicated server when the sending client's language is Hungarian. The words are read from ARC's own `Texts\Hungarian.xml`, not from the language currently loaded.
5) `help` is localized: the overview, topics and details show the first word of each key in the current language, and the Hungarian help ends with one note that the English words also work.
6) Collisions: the build runs `tools/check_command_words.py` before compiling. It fails the build (`error ARC0001`) if one word means two different things in the same scope in any language, or if a `arc.kw.*` key is missing. At runtime ARC also writes any collision it finds to F3.

## 7. Control

### 7.1 States

1) Master switch: `on` or `off`.
2) Mode: `auto` or `manual`.
3) Protection lock: none, or active because of heat protection or meltdown protection.
4) Docked state: none, or at a friendly outpost with outpost power.
5) Settings are per terminal. If two terminals are wired to the same reactor, a warning is shown (on the display and in `arc status`, not in chat), and **the terminal that first obtained a valid wiring connection controls the reactor**. The second one does not write to that reactor. If the first loses its wiring, the other may take over.

### 7.2 Priority within a cycle

The cycle runs on the server, every frame (the reactor also calculates every frame). From highest priority to lowest:

1) Meltdown protection (9.3).
2) Heat protection (9.2), including at 0% (4.8).
3) Broken terminal: immediate cold shutdown. A real outage of 10 seconds or more: cold shutdown, then `autorestart` below 45 °C (4.3, 4.8).
4) Limited operation, below 20% (4.8).
5) Emergency shutdown at the reactor console (8.3).
6) Docking automation (section 12).
7) Degraded operation (below 50%, 4.8), or a manual setting (7.5), or the automatic calculation (7.3), with the `limit` cap (7.6).

### 7.3 Automatic mode: the corrected formula

The old formula (`turbine = load / 5000 * 100`, `fission = turbine / (fuel_out / 75)`) is wrong [verified, `ARC-FORMULA-CHECK.md` A2-A3]:

1) 5000 is only the base reactor's maximum output. The submarine file can override it, upgrades add +3% per level, and an engineering talent multiplies by 1.1. The real `GetMaxOutput()` value must be used instead.
2) With the constant 75, temperature settles at half of the turbine value (10 °C at 20% turbine), not at a constant value. The reactor then has no headroom upward, and rarely enters the optimal band.

The corrected formula (on the server, every frame, per grid, `T* = 50`):

```
M_i    = GetMaxOutput(reactor_i)                   kW, including upgrades and talents
F_i    = the reactor's fuel_out value              (sum of the rods' heat potential: 80/100/150 per rod)
cap_i  = min(100, F_i)                             fission upper cap
tMax_i = min(100, max(0, cap_i * F_i / 50 - T*))   the highest turbine at which T* can still be held

L      = grid load (GridInfo.Load)
u      = min(1, max(0, L / (M_1 + M_2 + ...)))     shared turbine ratio
Turbine setpoint_i = min(100 * u, tMax_i)
Fission setpoint_i = 50 * (TurbineOutput_i + T*) / F_i + P(T* - Temperature_i) / F_i
                     (clamped between 0 and cap_i)
P(e)   = 0 if |e| < 0.5 °C, otherwise 0.5 * 50 * e  (deadband, 0.0.13)
```

1) Fission is calculated from the **actual** turbine output, not from the setpoint, because the turbine follows about twice as fast as fission. In simulation, temperature stayed between 47 and 53 °C even under large load steps this way; calculated from the setpoint, it swung between 18 and 89 °C [verified by simulation, `ARC-FORMULA-CHECK.md` A4].
2) 50 °C is the middle of the optimal band at every skill level. This is where the reactor reaches its full output (below 50 °C the output cap is `maximum output * T / 50`).
3) Fuel limit: with one uranium rod (F = 80), at 50 °C the turbine can reach at most about 78%. If `tMax_i` is the limiting factor, batteries cover the shortfall and an overload warning is raised (9.7).
4) ARC turns off the vanilla `AutoTemp` switch on the controlled reactor. Otherwise the vanilla automatic would overwrite it every frame, and a separate intervention would also run in the first 5 seconds of the round [verified, `REACTOR.md` 6.3].
5) With battery priority (11.3), `L` in the formula is replaced by the part the batteries do not cover, and if they cover all of it, the reactor goes to warm idle.
6) ARC writes the setpoints directly (immediately) and flags the game that they must be synced (`unsentChanges`), so clients see them within 0.5 seconds [verified, `ARC-ITEM-DESIGN.md` Q4].
7) Deadband (0.0.13). Vanilla moves the temperature towards `heat - turbine` by at most 10 °C per second, but never by more than the remaining difference, so for a small error the whole difference is applied in one frame. With the formula above the difference is `1.5 * (T* - Temperature)`, so without a deadband every frame overshoots by half the error: the temperature alternates around 50 °C and, in float32, settles into a rounding cycle of 49.99998 / 50.00002 °C. 50 °C is exactly where the output cap `maximum output * min(1, T / 50)` stops rising, so at turbine 100 % the reactor's maximum output (shown as a whole number) flipped between 4999 and 5000 every frame. Inside the 0.5 °C band only the feed-forward term is used; then the difference is `T* - Temperature` and vanilla lands on 50 °C in one step and stays there. Outside the band the proportional term works as before, so load steps are still corrected. [verified by a float32 simulation of the vanilla step: 299 changes of the shown value in 5 s without the band, 0 with it; a small fuel mismatch between frames leaves a constant offset of a few hundredths of a degree, with no flicker].

### 7.4 Multiple reactors

1) Every wired reactor on the same grid gets the **same turbine percentage**: `100 * L / (M_1 + M_2 + ...)`. This splits the load in proportion to maximum outputs, the same way the game does [verified, `ARC-FORMULA-CHECK.md` A6]. Example: a 5000 kW and a 3000 kW reactor, 6000 kW load: both at 75%, 3750 + 2250 kW.
2) Each reactor gets its fission from its own fuel, temperature, and turbine.
3) Total load must be read from the grid, not by summing the reactors' `load_value_out` values, because outside the band that would count the shortfall more than once.
4) A reactor that is broken, shut down, under a protection lock, or limited by fuel drops out of the shared calculation. The others then redistribute the load.
   1) **No fuel at all (0.0.16):** a reactor with no usable rod (every slot empty or every rod depleted, condition 0) is shut down (`PowerOn` off, setpoints 0) and kept off, in automatic mode and in limited operation, whatever `autorestart` says, until a rod is inserted. The others take the load. One warning when it is taken off ("Reactor n: no fuel", terminal, radio, log) and one line when fuel is back; then ARC controls it again. In manual mode ARC does not switch it.
5) Reactors on different grids are controlled independently.

### 7.5 Manual mode

1) The reactor console is **not locked**; the crew can also set it at the console. The `arc fission` and `arc turbine` commands work too.
2) Protections (section 9) and warnings still apply in manual mode, and they override a manual setting.
3) In manual mode, vanilla `AutoTemp` belongs to the crew.

### 7.6 Output limit (`arc limit`)

1) `arc limit <kW>`: the combined output of the controlled reactors may be at most this much. In the formula, `L` is then replaced by `min(L, limit)`.
2) If the load is above the cap, batteries cover the shortfall and an overload warning is raised.
3) The old `arc output x +y%` command is not needed, because the plugin reads maximum output including bonuses.

## 8. Locking the reactor console

### 8.1 When

**Only in automatic mode**, and only if ARC is on (`on`) and this terminal owns the reactor. In manual mode the console is free: the crew sets the reactor with the vanilla sliders or with terminal commands, and ARC's protections still apply (7.5). The master switch `off` **always** releases the lock, even if auto mode is set or was set, and even if the terminal has no power (master off prevents auto anyway).

If ARC is still on and in automatic mode when power is lost or the terminal is broken, the lock may remain until `off` (or `manual`, once that command is available). Power loss or a broken terminal does **not** keep or apply the lock in manual mode. If a Harmony patch fails, the lock is not applied (19.1): vanilla controls are restored, and a warning is written to the terminal and F3.

### 8.2 How [verified, `ARC-DOCK-IDCARD.md` 3.]

1) **Server-side overwrite**: every frame, ARC rewrites `AutoTemp = off`, `PowerOn`, and the two setpoints. Any change made by hand or by a bot is lost within one frame.
2) **Rejecting console events in multiplayer**: a Harmony patch on `Reactor.ServerEventRead` that saves, then restores, the state (setpoints, `AutoTemp`, `PowerOn`, heat pulse, last user). The patch must not skip the original method, or the message will not be read through and the network data will desync.
3) **Lock overlay**: client-side patches on `Reactor.UpdateUIElementStates`, `UpdateHUDComponentSpecific`, and `Reactor.Update`. While locked, a semi-transparent grey overlay is drawn every frame over the whole reactor console (the `GuiFrame` plus visible children after layout, including the load/output graph). A larger `arc.console.locked` label is centred on that full rect. The overlay swallows mouse clicks so the vanilla sliders and AutoTemp lever cannot be used. The top-right "?" help button, the top-centre 6-dot drag handle, and the top-left settings cogwheel are carved out of both the draw and the hit-test area (soft, blended edges) so the vanilla HUD chrome stays usable. Since 0.0.11 the POWER button and its led are **not** carved out: the overlay covers them and swallows their clicks, so in automatic mode the console cannot be switched off by hand (8.3). The left-hand fuel-rod inventory is left uncovered so rods can be reloaded. The overlay uses a light soft dim with rounded faded edges. The "Controlled by ARC" label and the live ASCII status line (AUTO and the 50 C target) sit on a dark semi-transparent rounded plaque with a thin border and generous padding around the measured text: the title is a saturated red (#E04040), and the second line is smaller and dimmer and wraps or shrinks so it does not overflow on a narrow console. While the vanilla "?" help layer is open (`Reactor.IsInfographicVisible`, the private `infographic` frame), the lock overlay is hidden entirely so it does not cover the help tooltips or the "Close info" button, and it does not enlarge itself with those out-of-frame elements. The overlay does not cover the ARC terminal or the usual way to close the console (deselect). The sliders, the automatic switch, and the heat-pulse buttons stay disabled underneath as a backstop. The overlay is removed when the console is unlocked.
4) **The lever and the Automatic-control lamp are shown for appearance only**: the console's automatic/manual switch looks like it is in automatic, and the yellow indicator lamp next to it is lit, while vanilla `AutoTemp` is actually off so ARC can write setpoints.
5) **Bots**: see 8.6. Control is blocked while locked by a patch on `ReactorBase.CrewAIOperate`. Fuel-rod changes remain allowed while locked.
6) The console container (fuel rods) can still be used while locked.

### 8.3 The POWER button is covered while locked (changed in 0.0.11)

1) Decision changed: the console POWER button is no longer the emergency shutdown. While the console is locked (ARC on, automatic mode) the overlay covers the whole console, OFF and its led included, for both drawing and clicks. Only the "?" help button, the drag handle, the settings cogwheel, and the fuel-rod container stay usable.
2) To stop the reactor by hand, type `off` on the terminal (or `arc off` on the radio): it releases the lock and stops ARC. In manual mode there is no lock, so the vanilla console works as usual.
3) The server-side `Reactor.ServerEventRead` patch is unchanged: a power-off event that still reaches the server (for example from a modified client) is treated as an emergency shutdown. ARC stays on, does not restart the reactor on its own, and `arc restart` works under the same rules as the protection lock (9.4).
4) The reactor's `shutdown` input (a wired signal) also shuts it down; ARC does not block that.
5) **Keyboard (0.0.15):** vanilla lets WASD and the arrow keys nudge the fission and turbine sliders whenever the console is open and automatic temperature control is off, even with the overlay drawn. While the console is locked, ARC's `Reactor.UpdateHUDComponentSpecific` prefix sets the private `autoTemp` flag for the duration of that call only (the one branch that reads it there is the keyboard nudge), and the postfix restores it (a finalizer also restores it if the original throws). The setpoints therefore no longer move behind the overlay, and nothing is sent to the server.
6) **Overlay text (0.0.15):** under the mode line (for example `AUTO - target 50 C`) a third line shows the reactor's ARC number, the same number as in `status` (`arc.console.overlay.reactor`: "Reactor 2", Hungarian "2. reaktor"). The line is left out while the number is not known yet.

**Overlay lifetime (0.0.14):** the cover overlay is cached per `Reactor` object (`ConditionalWeakTable`), not per item ID, and is rebuilt whenever its parent is not the reactor's current window or it belongs to another reactor; the old one is detached. An editor test and the return to the editor load new items with the same IDs, and in 0.0.13 the ID-keyed overlay stayed on the old, no longer drawn window, so the console was locked but nothing covered it. The cache and dead entries of the reactor owner table are cleared when the terminal is removed (round end, sub unload); the lock check skips a dead owner and scans again. F3 logs every overlay build and every time the overlay is shown.

### 8.4 What the lock cannot do

1) Keyboard (arrow-key) adjustment can move the displayed value on the client for a moment; the server overwrites it at once.
2) The patches depend on the game's internal code and must be rechecked after every game update.

### 8.5 Safe unlock

The console lock is cleared **immediately** if ARC is turned off (`off`), loses its reactor wiring, or switches to manual mode, so the crew can take over the reactor. `off` always unlocks the console, including while the terminal has no power. Manual mode never locks the console, including after a later power loss. If ARC remains on and in automatic mode during a blackout, the lock may stay until `off`.

### 8.6 Bots (Endy's decision)

ARC has no fuel of its own, only the reactor does. Bots change the reactor rods; they do not refuel ARC.

1) **In automatic mode**, if the console is locked, bots do not touch reactor-console controls. They may still change fuel rods while it is locked.
2) The terminal is handled by the vanilla repair AI: `AIObjectiveRepairItems` and `AIObjectiveRepairItem`. Because `Repairable` matches the reactor's (`electrical` 55), the same bots that repair the reactor (engineer / Engineer) repair it. The Mechanic job's mechanical skill is not enough unless the bot's `electrical` value is high enough. No extra patch is needed for this: the `Repairable` component is added to the `Item.RepairableItems` list. [test]: bots find and repair a damaged terminal.
3) If ARC is off (`arc off`), or the console is not locked, bots run the reactor the vanilla way (`CrewAIOperate`).
4) In a cold shutdown with the console locked (broken or unpowered, 4.3, 4.8), bots **do not** operate the reactor. They may change rods and repair the terminal, but they do not turn the reactor back on.
5) Bots never issue `arc` commands and do not deal with the PIN.
6) Required patch: `ReactorBase.CrewAIOperate` (ReactorBase.cs, 396). While locked, the control branch (`PowerOn`, `AutoTemp`, setpoints, shutdown/detonate) is skipped, and the fuel-change branch is kept. If the console is free, the patch does not intervene. `AIObjectiveOperateItem` calls this method (375), so it does not need a separate patch, but [test] that a bot does not turn the reactor back on after a locked cold shutdown.

## 9. Protections and warnings

### 9.1 Vanilla thresholds

| What | Condition | If nobody has operated the reactor in the round (the usual case with ARC) |
|---|---|---|
| Fire | 20 s above the fire threshold (`optimalTemperature.Y`, between 60 and 70 °C depending on skill) | 60 °C |
| Meltdown | 120 s above the meltdown threshold (`allowedTemperature.Y`, between 70 and 90 °C) | 70 °C |

[verified, `ARC-FORMULA-CHECK.md` A7, `REACTOR.md` 6.5 and 8.] The old `6482` (64.82 °C) threshold is above the fire limit in the worst case.

### 9.2 Thresholds (Endy's decision: 50 / 55 / 59 / 69 °C)

| Temperature | Role |
|---|---|
| 50 °C | Automatic-mode target temperature (7.3). |
| 55 °C | Warning (message, light, `overheat_out`), and heat protection starts reducing fission. |
| 59 °C | **Heat protection**: the reactor shuts down, protection lock, alarm. Can be turned off with `arc hp off`. |
| 69 °C | **Meltdown protection**: immediate emergency shutdown, protection lock, alarm. Cannot be turned off (except with the master switch). |

The thresholds are set for the worst case (no skill), so they trip before the fire and meltdown limits.

Heat protection still works at the terminal's lowest condition, and stays available to the end: at 0%, and even after everything else has stopped (4.8). At 0% it cannot be turned off, even if `arc hp off` would otherwise apply.

### 9.3 Meltdown protection

1) Condition: temperature is at least 69 °C, or the reactor is in `meltdown_warning`.
2) Action: `PowerOn` off, setpoints 0, protection lock, alarm (light, sound, `alarm_out`).

### 9.4 Protection lock and restart

1) After a trip, an emergency shutdown (8.3), or a long power outage (10 seconds or more, 4.3), the reactor does not restart on its own. ARC stays on and waits for `arc restart` (or automatic restart, if that is enabled).
2) `arc restart`: clears the lock and restarts, **but only if temperature is below 45 °C**. At a higher temperature the reply says to wait.
3) `autorestart on`: after cooling, ARC restarts on its own, **also only below 45 °C**. **On** by default. After a long power outage, automatic restart works the same way and does **not** wait for terminal voltage to return, still only below 45 °C.

### 9.5 What protection cannot do

1) It cannot do anything with a melted or broken reactor (condition 0).
2) After a shutdown, a ship with no batteries is left without power.

### 9.6 Reactor condition (`arc cond`)

If the reactor's condition (`condition_out`) falls below the threshold, a warning is raised (message, light, `condition_low_out`). Default: 30%.

### 9.7 Overload (`arc overload`)

Since 0.0.16, from the reactor grid (`GridInfo.Load` and `.Power`, `ArcPowerMonitor`): an overload is supply present (at least 1 kW delivered) and the load above both what is delivered and what the sources can deliver now (the reactors' maximum output, in automatic mode capped by the fuel-limited turbine ceiling and `limit`, plus what the batteries actually put out, not their rated output). It must last 3 s before the warning (message, radio, log, `overload_out`), and it is over after 5 s without it ("Overload over", once). A reactor that is still ramping up within its capacity is not an overload. An overload never shuts anything down; heat and meltdown protection still apply.

## 10. Fuel warning, per rod

1) The vanilla reactor has 4 rod slots, and the rods deplete together [verified, `REACTOR.md` 3.].
2) ARC **watches all 4 slots separately**, and warns per rod when that rod's condition falls below the threshold (`arc fuelwarn`, 5% by default). Example: "Rod 2: 15% left" (text key).
3) An empty slot and a 0% rod get a separate message ("Rod 3: empty"). A 0% rod no longer produces any heat.
4) Rod condition is also shown on the `r1_rod1_out` ... `r3_rod4_out` outputs (section 13), per reactor, but only for the first 3 wired reactors (12 pins). For an empty slot the output is `-1` [proposal]. From the 4th reactor onward, rods are only shown on the display and in the `arc status` reply.
5) Hysteresis: the warning clears 2 percentage points above the threshold.
6) With several reactors, the message also includes the reactor number.

## 11. Batteries and supercapacitors

### 11.1 Which ones are managed

1) Only those on the **same grid** as the controlled reactors (4.5). No extra wiring is required.
2) Both the battery (`battery`, `shuttlebattery`) and the supercapacitor (`supercapacitor`) are a `PowerContainer` [verified].
3) Batteries on another grid are not managed by ARC, but `arc status` still lists them ("on a separate grid").

### 11.2 How they work [verified, `ARC-FORMULA-CHECK.md` B1-B2]

1) Charging appears on the grid as ordinary consumption, which the reactor sees as load.
2) Discharge comes after the reactor, and only covers the shortfall.
3) Charge rate is set in steps of 10% of the maximum (50 kW steps on a vanilla battery).
4) Efficiency: battery 0.95, supercapacitor 0.1.

### 11.3 Battery priority (Endy's decision)

With `arc battery prio on` (on by default), in automatic mode:

1) **If the batteries can cover the load** (their combined charge is above the reserve, and their combined maximum output covers the load), everything runs from the batteries, and the reactor goes to **warm idle**: turbine around 0, fission just enough to hold temperature around 50 °C. The reactor can then take over the load in seconds (the turbine follows in about 0.5 s). It does not shut down.
2) **If the batteries cannot cover it** (their output is not enough), the reactor supplies **only the difference**, and the batteries keep discharging down to the reserve. The reactor's load is then `L - (combined maximum output of the batteries)`, and the 7.3 formula is calculated from that.
3) **Below the reserve**, ARC holds the batteries back (discharge is disabled), and the reactor carries the full load (7.3).
4) The reserve needs hysteresis so it does not chatter: hold-back is only released once charge has risen 5 percentage points above the reserve.
5) `arc battery prio off`: the reactor carries the load (7.3), and the batteries only cover the shortfall, as they do in the game by default.
6) In manual mode the crew decides the load; ARC only holds the batteries back according to the reserve.

### 11.4 Charging

1) **Batteries do not charge** except on command or while docked. The game charges them as consumers by default, so ARC sets the charge rate of managed batteries to 0 when they should not be charging.
2) `arc battery charge on`: charge always, at full rate (the reactor sees this as load too). This overrides docking charge.
3) `arc battery charge off`: never charge, not even while docked.
4) `arc battery charge auto` (the default): ARC decides:
   1) at a friendly outpost with outpost power: charge from the outpost at full rate (12.2),
   2) otherwise from reactor surplus, but only if the load is not high: the load is at most 50% of the output the reactors can reach at 50 °C, and there is no overheating or fuel limit.
5) When charging from surplus, ARC raises the charge rate in small steps and, in the same frame, adjusts the turbine to match, so the reactor does not leave its output band [verified, `ARC-FORMULA-CHECK.md` B4]. Charge rate is set in steps of 10% of the maximum.
6) If there is a shortfall (the reactor cannot keep up, fuel limit, overheating), surplus charging drops to **0 at once**. The battery then does not charge and discharge at the same time.
7) Order: the least-charged battery is charged first.

### 11.5 Other

1) Supercapacitors have poor efficiency (0.1), so ARC only charges them while docked, or when `arc battery charge on` is set.
2) Hold-back is done by disabling `PowerContainer` discharge (the state that corresponds to the `disable_output` input). The plugin sets this directly on the server; the client only displays it [test: discharge is actually disabled on the server, and the client display matches].
3) If ARC is setting the charge rate, bots do not change it [verified].
4) `arc battery off`: ARC does not touch the batteries (no charging, hold-back, or priority), and only displays them. The reactor then carries the full load.
5) Battery management also does not run under `arc off`.

## 12. Docking

### 12.1 Detection [verified, `ARC-DOCK-IDCARD.md` 1.]

1) The same condition the reactor uses to conserve fuel:
   1) the level is an outpost level,
   2) the submarine belongs to the players' team,
   3) among the docked vessels there is an outpost on the `FriendlyNPC` team.
2) In that case the rods do not deplete anyway, but the reactor still produces power and heat.

### 12.2 Logic

1) **Checking outpost power**: ARC only acts if outpost power has actually arrived. That requires an outpost reactor or power source on the grid, and voltage must be in order. Vanilla ships and outposts have their docking connectors wired [verified: 233 vanilla submarine files], but not every outpost has a reactor.
2) If power is coming in (and `arc dock on`):
   1) the controlled reactors go to **warm idle** (turbine around 0, temperature held around 50 °C); they do not shut down. The rods do not deplete there anyway, and on undocking the reactor can take over the load quickly,
   2) the batteries **and** the supercapacitors charge from the outpost at full rate (unless `arc battery charge off` is set).
3) If no power is coming in, ARC keeps controlling as usual, and the terminal shows that there is no outpost power.
4) **On undocking**, everything is restored to the pre-docking state: reactor modes and settings, and battery charge rates and hold-back.
5) While docked, the outpost reactor is also on the grid, so the load is not only on ARC's reactors. Warm idle avoids that [verified, `ARC-DOCK-IDCARD.md` 1.3].
6) The docked state must hold for 3 seconds before ARC acts [proposal].

## 13. Output pins

Every output is updated every frame. The numbers are integers, with no decimals.

| Output | Value |
|---|---|
| `alarm_out` | 1 if any alarm is active, otherwise 0. Also 1 when the terminal is below 50% (4.8). |
| `overheat_out` | 1 at 55 °C or above, otherwise 0. |
| `fuel_low_out` | 1 if any rod is below the threshold, otherwise 0. |
| `condition_low_out` | 1 if reactor condition is below the threshold, otherwise 0. |
| `overload_out` | 1 on overload, otherwise 0. |
| `state_out` | State code, see below. |
| `temperature_out` | Temperature in °C (the hottest controlled reactor). |
| `fission_out` | Fission rate % (average). |
| `turbine_out` | Turbine output % (average). |
| `output_out` | Combined output of the controlled reactors, in kW. |
| `load_out` | Grid load, in kW. |
| `r1_rod1_out` ... `r1_rod4_out` | Condition of each rod in the 1st wired reactor, in %, or -1 for an empty slot [proposal]. |
| `r2_rod1_out` ... `r2_rod4_out` | Rods of the 2nd wired reactor, the same way. |
| `r3_rod1_out` ... `r3_rod4_out` | Rods of the 3rd wired reactor, the same way. |
| `battery_charge_out` | Average battery charge %. |
| `battery_stored_out` | Total stored energy (kW·min). |
| `battery_flow_out` | Net flow in kW: positive = charging, negative = discharging. |
| `battery_count_out` | Number of managed batteries and supercapacitors. |

`state_out` values for the first pass:

| Value | Code | Meaning |
|---|---|---|
| 0 | OFF | ARC is off (`arc off`). Power loss while ARC was on is not OFF, but TRIPPED (waiting for a restart). |
| 1 | AUTO | Automatic mode. |
| 2 | MANUAL | Manual mode. |
| 3 | TRIPPED | Protection lock or emergency shutdown, waiting for a restart. |
| 4 | DOCKED | Docked, with outpost power, at warm idle. |
| 5 | LOCKDOWN | The terminal is in lockdown. |
| 6 | DAMAGED | Terminal condition is below 50% (degraded, limited, or broken) [proposal]. |

If more than one state is true at once, the output gives the more severe one, in this order: OFF, TRIPPED, LOCKDOWN, DOCKED, then AUTO or MANUAL. "No reactor connection" is not a separate code: the display and `arc status` show it. If 6 (DAMAGED) is included, the proposed order is: OFF, TRIPPED, DAMAGED, LOCKDOWN, DOCKED, then AUTO or MANUAL [proposal].

Rod outputs exist only for the first 3 wired reactors, 4 pins each, 12 connections in total. These `rN_rodK_out` names are used instead of `rod1_out` ... `rod4_out`. If there is no wired reactor at a given index, the 4 outputs for it are -1. From the 4th reactor onward, rods appear only on the display and in the `arc status` reply.

The 3 control outputs toward the reactor (`shutdown`, `set_fissionrate`, `set_turbineoutput`) are silent (4.4).

## 14. Messages, alarms, and texts

### 14.1 Display

1) ARC replies and events appear on the terminal display, prefixed with `ARC> ` and a severity marker (`[OK]`, `[INFO]`, `[WARNING]`, `[ALERT]`, as text keys).
2) The list of missing wires appears on the display and in the `arc status` reply, not in chat.
3) Terminal condition below 50% (degraded, limited, or broken) is shown on the UI and in the `arc status` reply (4.8).

### 14.2 Alarms

1) Light: the red status lamp on the right side of the terminal (14.2.1). The `arc light` switch controls the light signal.
2) Sound: an alarm sound on the terminal (`arc alarm`).
3) Output signals: section 13.
4) `arc radio on|off` (on by default) is the only switch for ARC text on the radio (0.0.15; `arc chat` was removed): when off, ARC neither accepts radio commands nor sends radio alerts. The list of missing wires never goes to chat (14.1). Migration: a terminal saved with `chat off` loads with `radio off`, so a terminal that was silenced stays silent; the old `chat` attribute is read but no longer written.
   1) **Radio alerts (0.0.14):** while `radio` is on, ARC sends important events on the radio by itself, as a radio-type message from "ARC terminal": a protection trip and the heat-protection warning (9.2-9.4), the emergency shutdown, a fuel rod running low or depleted (10; an empty slot without a rod is written on the terminal only), the reactor condition warning (9.6), overload (9.7), and terminal power loss and the shutdown after it (4.3). The text is the same as the terminal line (EN/HU keys), coloured, at most 200 characters.
   2) Vanilla radio chat needs a sending character with a radio, and the terminal has none, so each listener whose own character carries a working radio (`ChatMessage.CanUseRadio`) within that radio's range of the terminal gets the alert as a direct message (`SendDirectChatMessage` on the server; the local chat in single player).
   3) Once per event: each alert is latched and is sent again only after the condition has cleared (the heat-protection warning re-arms 2 °C below its threshold, the condition warning 2 points above its threshold, a fuel rod when it is replaced or refilled).
   5) **Rate limit (0.0.16):** on top of the latch, each alert key goes at most once per 30 s to the terminal and once per 60 s to the radio, and an event-driven log entry at most once per 30 s (14.3). Command replies, PIN entries and failed-PIN log entries are never limited.
   4) ARC's own radio command handlers (6.3) let these alerts through untouched (`ArcTerminal.SendingAlert`), so an alert is never read as a command.
5) `arc alarm on|off` (sound) and `arc light on|off` (light) are on by default.

#### 14.2.1 Status lamps (Endy's decision)

There are three round lamps on the right side of the terminal, stacked vertically: green, red, and blue. The C# plugin drives them from reactor state:

1) Green: the reactor is running normally.
2) Red: alarm (overheating or overload).
3) Blue: low fuel or low reactor condition.

In the official item the plugin sets each lamp's `LightComponent.IsOn`. The lamp overlays are worn-lit sprites drawn with `alphablend="true"` (so they appear on the item, not only in the light map). In the sprite test mod, the same lamps can be driven from the `lamp_green`, `lamp_red`, and `lamp_blue` inputs (a continuous 1/0 signal, for example from a switch; a button pulse only flashes them briefly).

### 14.3 Log

`log [n]` (radio: `arc log [n]`): the most recent interventions and events (protection trip, power loss, restart, docking, alarm, lockdown, failed PIN), each prefixed with the in-round game time (for example `12:04 SCRAM: temperature 83 C`). The default is the last 10 events. At most 50 events are kept per terminal, and printed lines are fitted to the terminal width. They are also written to the server log, without the PIN. Since 0.0.16 entries raised by events (power loss, overload, no fuel) are limited to one per key every 30 s.

### 14.4 Texts and languages

1) **No text is hard-coded.** Every string is a text key in the `Texts\*.xml` files, with the `arc.` prefix.
2) The default language is English (`Texts\English.xml`). Hungarian is ARC's own `Texts\Hungarian.xml` file, **not** part of the Hungarian language mod. Both files are listed in `filelist.xml`, the same way as in the Revolver rifle mod.
3) The game loads every `Text` file listed in `filelist.xml` and selects by the root element's `language` attribute (`language="English"`, `language="Hungarian"`). If a key is missing in the selected language, the English one is shown instead.
4) The server sends a text key and parameters; the client assembles the string in its own language. Every player therefore sees the reply in their own language.
5) In the English texts, avoid the word "link" (use "connection" or "wiring" instead). Example: `arc.status.noreactor` = "No reactor connection", in Hungarian "Nincs reaktorkapcsolat".
6) Translation: to add another language, copy `English.xml`, change the `language` attribute (for example `language="German"`), and either send it to us for inclusion in the mod or release it as a small separate mod. The Workshop description will include a short translation guide (section 17).
7) Example keys:

| Key | English |
|---|---|
| `arc.welcome` | ARC - Advanced Reactor Control. Type "arc help" for commands. |
| `arc.status.noreactor` | No reactor connection. |
| `arc.status.nopower` | No power. |
| `arc.wiring.missing` | Reactor {n}: missing wiring: {pins} |
| `arc.hp.warn` | [WARNING] Reactor {n} temperature {t} C. Reducing fission. |
| `arc.hp.trip` | [ALERT] HEAT PROTECTION: reactor {n} shut down at {t} C. |
| `arc.mp.trip` | [ALERT] MELTDOWN PROTECTION: reactor {n} emergency shutdown! |
| `arc.fuel.rod` | [WARNING] Reactor {n}, rod {r}: {x}% left. |
| `arc.pin.prompt` | PIN: |
| `arc.lockdown.on` | [ALERT] Terminal locked down. Only the captain can unlock it. |
| `arc.console.locked` | Controlled by ARC |
| `arc.warn.twoterminals` | [WARNING] Reactor {n} is already controlled by another ARC terminal. |
| `arc.cond.degraded` | [WARNING] ARC terminal at {x}%. Control is slower and less precise. |
| `arc.cond.reduced` | [WARNING] ARC terminal at {x}%. Safe idle only, limited output. |
| `arc.cond.broken` | [ALERT] ARC terminal broken. Reactors in cold shutdown. Repair with a screwdriver. |

8) **Language restore (0.0.15):** when a package with an unapproved DLL is enabled, the game defers every other package until the code warning is answered and meanwhile falls back to English in memory (`TextManager.VerifyLanguageAvailable`); after Continue the language can stay English although `config_player.xml` says Hungarian. ARC waits until all packages have loaded (the loading screen is closed, then 30 more frames). Only if the current language is English, the language saved in `config_player.xml` is not English, and that language is in `TextManager.AvailableLanguages`, it calls `GameSettings.SetCurrentConfig` with the saved language without saving the config. Every decision is logged to F3. In any other case it does nothing.

## 15. Saving

1) Settings saved per terminal: master switch, mode, `hp`, `autorestart`, `fuelwarn`, `cond`, `overload`, `limit`, `dock` settings, battery settings, `radio` (a saved `chat off` from 0.0.14 or earlier becomes `radio off`, 14.2), `alarm`, `light`, PIN, lockdown, and the pre-docking state.
2) Approach: saved properties on the `ArcTerminal` component (`IsPropertySaveable.Yes`), so they persist with the submarine file and the campaign save.
3) Not saved: the protection lock, timers, the PIN-attempt counter, per-player PIN unlocks for the round, and the log.
4) The vanilla Terminal saves its history lines as attributes (`msg0`, `msg1`, ...). With the history cap patch an ARC terminal can save up to 150 lines; the patched `Terminal.Load` restores them all. Without the patch (or without ARC) a vanilla load reads only the first 60 saved lines.

## 16. Multiplayer

1) **The plugin is required on both the client and the server** (the custom component type is needed on both sides, and console locking, the lock overlay, and language assembly are client-side).
2) Control, protections, batteries, and locks are decided only on the server. A client never writes to the reactor [verified, `ARC-ITEM-DESIGN.md` Q4].
3) A typed command is sent from the client as the vanilla Terminal network event (the typed text). The server rechecks access, the card, and the PIN. **Known limitation (found in 0.0.12, not changed):** the reply is written to the server's terminal history only (the server runs ARC and calls `ShowOnDisplay`); vanilla replicates just the typed input line back to clients, so a remote client does not see the reply lines. The earlier plan to send the reply as a text key and parameters (14.4) is not implemented for the terminal. It needs its own server-to-client event and has not been tried in a live multiplayer session. Single player is not affected (the simulation and the terminal run in the same process).
4) ARC's own state (master switch, mode, autorestart, protection lock, and which reactors this terminal owns) is synced from the server to clients with `IServerSerializable` (`CreateServerEvent` on change and about every two seconds). The server remains authoritative: clients do not write lock or reactor state. The lock overlay and disabled sliders on remote clients follow that snapshot. Reactor setpoint authority in multiplayer is unchanged: the existing `Reactor.ServerEventRead` save/restore patch still runs. Limits: this is a straightforward snapshot, not a full mid-round-sync hook; a late joiner should receive the state within about two seconds. It has not been verified in a live multiplayer session.
5) Signals are simulated on both sides, so output-pin values on the client may be approximate. Anything that changes game state is decided on the server.
6) The plugin is two separate DLLs (client and server), because server-only calls (`CreateServerEvent`) exist only in the server program.

## 17. Release and distribution

1) A **public GitHub repository** with the full source.
2) The DLLs are built by **GitHub Actions**, with **attestation** (build provenance), so anyone can check that a released DLL was built from the public source.
3) **No obfuscation.**
4) The Workshop description will state that the mod contains a C# plugin, where the source is, how to verify a release, and a short translation guide (copy `English.xml`, change the `language` attribute, and send it to us or release it as a small separate mod).
5) The local `mod` folder remains the canonical content; `deploy.ps1` mirrors it into `LocalMods`.

## 18. Test plan (draft)

| # | Test | Expected result |
|---|---|---|
| 1 | Terminal without power (`on`, in automatic control) | On a fresh cold start, `on` then `auto` starts the reactor (`PowerOn` on, targets written); there is no outage warning and no "no power" command reply (every command works). A real outage (ARC was already controlling in auto with power) warns on the terminal, F3, and the log; under 10 seconds the reactor stays running and the timer resets when power returns; at 10 seconds or more there is a cold shutdown and the protection lock is set. `autorestart` (on by default) then restarts only below 45 °C, without waiting for terminal voltage. The console lock stays only while auto is still set; `off` always unlocks the console and releases the protection lock. In manual mode there is no console lock. Heat protection still applies wherever it can. |
| 2 | A missing wire (each of the 10 in turn) | The display and `arc status` name it exactly, and there is no control. |
| 3 | Automatic mode, load steps | Temperature around 47 to 53 °C, voltage around 1. |
| 4 | Two reactors (5000 + 3000 kW) | The same turbine percentage, proportional split. |
| 5 | Heat protection, meltdown protection, and emergency shutdown | Trip at 59 °C or 69 °C (the covered console power button cannot be clicked in automatic mode; `off` releases the lock). Lock, ARC stays on, `arc restart` only works below 45 °C. |
| 6 | Console lock in multiplayer | A client-side change does not stick, the lock overlay is shown over the whole console including the power button, and `off` releases the lock. |
| 7 | Bots | In automatic mode with a locked console they do not touch the controls, but may change rods. Under `arc off` they run the reactor the vanilla way. After a broken or unpowered cold shutdown they do not turn it back on. Engineer bots repair the terminal. |
| 8 | Battery priority | At a light load everything runs from the batteries and the reactor stays at warm idle. At a heavy load the reactor supplies only the difference. Below 10% the reactor carries all of it. |
| 8b | Charging from surplus (`auto`) | Charges only at a light load, and does not push the reactor out of its band. |
| 9 | Docking at an outpost with and without power | Warm idle and charging of batteries and supercapacitors, or normal control. Restored on undocking. |
| 10 | PIN and lockdown | The terminal shows a "PIN:" prompt, digits as asterisks. After 3 failures, a 60 s wait; after 5, lockdown; the captain unlocks it. |
| 11 | Per-terminal card lock | Cannot be selected without a card; can be selected with a taken card. |
| 12 | Language | An English client and a Hungarian client each see the same reply in their own language. |
| 13 | Two terminals on the same reactor | A warning, the first one controls, the second does not write. |
| 14 | Battery hold-back (discharge disabled) | Discharge is actually disabled on the server, and the client display matches. [test] |
| 15 | Loading the plugin on a client from the Workshop | The client loads the plugin, and it is clear what the player must allow. [test] |
| 16 | Terminal wear and condition tiers | Natural wear stops at 10% and enters limited operation; it does not go to 0%. Below 50%: slower follow, flickering display, warning, and `alarm_out`. Below 20%: fixed conservative output, heat protection still runs. |
| 17 | Broken terminal (0%, from damage) | Cold shutdown, console stays locked, heat protection stays available. A screwdriver repair restores it. Without power the console also stays locked, the same as after power loss (4.3, 4.8.2). |
| 18 | Radio command | With a headset, in range, and `arc radio on`, the command is accepted; the PIN and card are still required. The command is not broadcast as a radio transmission. Without a headset or range, or with `arc radio off`, it does not go through. [test] |
| 19 | Radio PIN | The digits do not appear on other players' radios. A failed PIN increments the terminal counter. [test] |
| 20 | Terminal history cap (0.0.12) | After the F3 line `PATCH OK  ArcTerminalCapPatch`, 100 lines of output (`status` several times) stay on the ARC terminal and the oldest line is cut only after 150; another terminal in the same sub still keeps 60. After a save and load an ARC terminal still shows its lines. [test]; the offline Harmony run applies it on client and server, and a simulated 200-line run on the server code keeps 150 lines on an ARC terminal and 60 on another one. |
| 23 | Two reactors on shared inputs (0.0.14) | Two reactors wired to the same 7 inputs and with their control outputs wired: `status` shows both as wired (no missing wires), both are controlled, and the load is split. A memory or adder between reactor 2 and an input makes reactor 2 show that wire as missing. [test]; the offline run checks both update orders (the old method misses one reactor in each order, the new record sees both), a logic item in between, staleness, and pruning. |
| 24 | Lock overlay after an editor test (0.0.14) | In the sub editor: Test, back to the editor, Test again, several times. In automatic mode the reactor console is covered every time, and F3 shows `Console lock overlay built for reactor ...` after each rebuild. [test] |
| 25 | One radio reply (0.0.14) | `arc status` on the radio arrives as one message (or the fewest messages the 200-character limit allows), with no blank lines. [test]; the offline run checks the packing (2-reactor status: 3 messages, the lower bound). |
| 26 | Radio alerts (0.0.14) | With `radio` on and a headset in range: overheating, a low fuel rod, overload, and a protection trip each arrive once on the radio from "ARC terminal", and again only after the condition has cleared. With `radio off`, nothing is sent. A player without a headset or out of range gets nothing. An alert is not taken as a command. [test] |
| 21 | Output format (0.0.13) | `status`, `help`, `help control`, `help battery`, `log`, and `on` show aligned `label : value` groups with full words and the 0.0.11 colours; no line wraps on the terminal, at the normal size and with a narrow terminal (F3 `Terminal line width` shows the width used). `arc status` on the radio shows the compact coloured form. `table` and `tabletest` are unknown commands. [test]; the offline measurement run checks every line against the width and the 200-character limit (4 scenarios, widths 20 to 195, and the radio), and that every locale key exists. |
| 22 | Maximum output display at full turbine (0.0.13) | In automatic mode at turbine 100 % the reactor's maximum output stays at one value (5000 for a 5000 kW reactor) instead of 4999 / 5000 every frame, and the temperature still holds about 50 °C under load steps. [test]; float32 simulation in 7.3.1 (7). |
| 27 | `chat` removed (0.0.15) | `chat` is an unknown command. `arc radio off` stops both radio commands and radio alerts; `arc radio on` brings both back. A 0.0.14 save with `chat off` loads with `radio off`. [test] |
| 28 | Hungarian commands (0.0.15) | With the game in Hungarian: `súgó`, `sugo` and `SÚGÓ` show the help, with Hungarian words and the English note; `arc akku töltés ki`, `arc pin új 1234`, `sziréna próba`, `rudak` work, and the English `arc battery charge off` still works. In English the Hungarian words are unknown commands. [test]; the offline run checks 42 word cases, and the build fails on an injected collision. |
| 29 | `fuel` (0.0.15) | `fuel` (`rudak`) lists only the rods, one per line, coloured like `status`; on the radio in the compact form; without a reactor or rods, a clear message. [test] |
| 30 | Keyboard on a locked console (0.0.15) | With the console locked in automatic mode, holding WASD or the arrow keys does not move the fission or turbine slider. In manual mode the keys still work. [test] |
| 31 | Overlay reactor line (0.0.15) | The lock overlay shows a third line `Reactor n` (`n. reaktor`) under `AUTO - target 50 C`, matching the number in `status`. [test] |
| 32 | Language after the code warning (0.0.15) | With Hungarian saved and the code warning shown: after Continue, ARC and the game texts are Hungarian, F3 shows the restore line, and `config_player.xml` is unchanged. With English saved nothing happens. [test] |
| 33 | Half load (0.0.16) | Reactor at half load: no power-loss or overload line, `status` shows terminal power present. [test]; offline: no events in 10 minutes. |
| 34 | Double and triple load (0.0.16) | A load two or three times the reactor output: one overload warning after 3 s (terminal, radio, log), no power-loss line, the reactor keeps running at its limit. [test]; offline: one overload event in 10 minutes, no loss; 0.0.15 cold-shut the reactor after 10 s at triple load. |
| 35 | Flapping steering (0.0.16) | Steering the over-sized engine so the load swings around twice the output: still one overload line and nothing else. [test]; offline: one event; the 0.0.15 logic printed 3096 power-loss warnings in the same 10 minutes. |
| 36 | Cut wire (0.0.16) | Cut the terminal's `power_in` (or the junction box) while ARC controls in auto: one power-loss warning after 1.5 s, cold shutdown 10 s after the cut, once; brief returns pause the countdown; after the wire is back for 5 s "Power restored". [test]; offline: cut, blips, restore and a second cut. |
| 37 | No fuel (0.0.16) | Two reactors in auto, remove all rods from one (or let them deplete): it is shut down with one warning and stays off with `autorestart on`, the other takes the load; inserting a rod brings it back with one line. [test] |
| 38 | `cls` (0.0.16) | `cls` (Hungarian `törlés`) empties the terminal; in multiplayer the other players' view of that terminal is cleared too; `arc cls` on the radio only replies that it works on the terminal. [test] |
| 39 | Radio PIN (0.0.16) | With a PIN set: `arc status` on the radio replies "PIN required"; `arc pin 1234` unlocks; three wrong entries give the 60 s wait and five the lockdown, shared with the terminal; nobody else sees the digits. [test] |

## 19. Risks

1) The Harmony patches depend on the game's internal code and may break with each update (console, UI, bots).
2) The plugin API is relatively new (1.15.30). How Workshop-distributed plugins load, and player trust, are still open questions (section 17).
3) The 7-input signal-source check does not work through a logic item. That is intentional, but it must be explained to the player.
4) While docked, the outpost reactor is also on the grid, which can interfere with control (12.2).

## 20. Open questions and remaining tests

The decisions from the 0.2 list are in the relevant sections. What is still open or needs testing:

1) The companion circuit box (4.7): later, a vanilla circuit box mounted under the terminal. Not in the first pass.
2) How the plugin is loaded on clients from the Workshop, and what the player must allow for that? [test]
3) Server-side disabling of battery discharge: the prototype must confirm that `PowerContainer` discharge actually stops, and that the client display matches (11.5). [test]

## 21. Sources

1) Research notes (internal notes, not part of this repository): `REACTOR.md`, `ARC-FORMULA-CHECK.md`, `ARC-ITEM-DESIGN.md`, `ARC-DOCK-IDCARD.md`.
2) The game's source: https://github.com/FakeFishGames/Barotrauma (`master`, `f3a7e78` = `1.15.33.2`).
3) The game's installed content files (read only): `Content\Items\Reactor\reactor.xml`, `Content\Items\Electricity\poweritems.xml`, `Content\Items\Electricity\signalitems.xml`, `Content\Items\Door\doors.xml`, `Content\Talents\Engineer\TalentsEngineer.xml`, `Content\Upgrades\UpgradeModules.xml`, and the vanilla submarine files.
4) The earlier system: `FDF-Vortex-E1` (a wiring-only ARC), and the 0.1 specification draft.
