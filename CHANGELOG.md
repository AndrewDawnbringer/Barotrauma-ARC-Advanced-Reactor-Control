# Changelog

Entry format:

Version: X.Y.Z
– change

Version: 0.0.6

– The lock overlay is a lighter, softer grey with rounded corners and faded edges, so the gauges stay slightly visible. The POWER carve-out no longer uses the whole PowerButtonFrame as a hard black rectangle: only the POWER button and the small POWER led (lamp) are left open, and the hole edges are feathered so they blend. The top-right vanilla "?" help button is also excluded from both the draw and the hit-test. The "Controlled by ARC" label is smaller, with a subtle dark outline, and a second live ASCII line under it reads "AUTO - target 50 C" (Hungarian: "AUTO - cél 50 C"). The ServerEventRead save/restore patch is unchanged.
– `tabletest` is short (well under 50 lines) and prints the width ruler last, just above the input, so it does not scroll off the screen. It still logs the computed width to F3. `table` is unchanged except that it keeps the 0.0.5 width-fitting logic.

Version: 0.0.5

– The lock overlay is always drawn while ARC is on and in automatic mode, not only when the cursor hovers the console. The 0.0.4 overlay was an unstyled GUIButton (style: null). A GUIButton does not draw its own background; it relies on a styled inner frame, so the dim fill and the label only showed up in the hover state, and then only as a partial rectangle over the gauges. The overlay is now a GUICustomComponent that fills a semi-transparent grey rectangle every frame, recomputes its rect from the GuiFrame plus visible children after layout, and is drawn last so it covers the whole console including the right-hand load/output graph. The "Controlled by ARC" text is larger and centred on that full rect.
– Clicks on the POWER button are no longer swallowed. The overlay carves the power button (and its frame) out of both the draw and the hit-test area, so the button works like vanilla as the emergency shutdown (8.3). Click-forwarding from 0.0.4 is removed. The ServerEventRead save/restore patch is unchanged.
– The left-hand fuel-rod container (inventory slots) is excluded from the overlay rect, so rods can still be reloaded while ARC is in auto.
– `tabletest` now prints a width ruler (columns numbered every 10, plus exact-length lines and a line-count marker). The plugin measures the terminal history text area against the monospaced font glyph width, subtracts the `ARC> ` prefix, caps at 200 characters, logs the computed width to F3 once, and builds `table` (and the `tabletest` sample) to that width, shrinking or truncating columns. If the measured width is below 24 characters, a compact "label : value" form is used. status/table/tabletest log a warning to F3 if they go over 50 lines (history cap is 60).

Version: 0.0.4

– After `table` (or any output long enough to fill the Terminal's 60-line history), later commands were echoed but got no reply, and the lock visuals stopped appearing because they depend on those commands. The cause was not rich-text parsing of `|` `+` `-` or `‖`. Vanilla `ShowOnDisplay` trims `messageHistory` from the front at 60 lines; the poller then set its cursor to `history.Count` (still 60), so the next command sat at index 59 and was never seen. The poller now fingerprints the history, aligns a snapshot to detect how many front lines were trimmed, and only reads the new lines. `WriteLine` and welcome recording call the same sync. `table` and `tabletest` are safe.
– The command poller and each command handler are wrapped in try/catch that writes `PollTerminalCommands failed` / `HandleCommandLine failed` to the F3 console, so a thrown exception cannot kill the reply loop silently.
– The lock visuals no longer rely on greying the sliders and AutoTemp lever (those controls already look grey in vanilla). While ARC is on and in automatic mode, a semi-transparent grey overlay covers the reactor console `GuiFrame`, with a larger centred "Controlled by ARC" label (`arc.console.locked`). The overlay swallows mouse clicks so the vanilla sliders cannot be used. Clicks on the power button are forwarded so it remains the emergency shutdown (8.3). The ARC terminal and the usual way to close the console (deselect) are not covered. The overlay is removed when ARC is off or in manual mode. The sliders stay disabled underneath as a backstop. The ServerEventRead save/restore patch is unchanged.
– While ARC is in automatic control, the vanilla "Automatic control" indicator lamp (`autoTempLight`) is lit for appearance; it returns to the vanilla AutoTemp && PowerOn behaviour when ARC is not in control.

Version: 0.0.3

– `status` is no longer a dense blob: it uses a header, a separator, one labelled value per line, and a blank line between the control, reactor, rod, battery, and terminal groups. The same layout is used for `help`.
– The Terminal already runs RichString.Rich on every line, so warnings are yellow, errors red, and OK values green (`‖color:#RRGGBB‖…‖color:end‖`). This was verified in the game source (f3a7e78); in-game colour should be confirmed visually.
– New commands `table` and `tabletest` (`arc table` / `arc tabletest` on the radio). `table` prints the same status as an ASCII table; `tabletest` also prints a fixed alignment sample. The terminal already has UseMonospaceFont, which selects the vanilla monospaced font. The Terminal still prefixes every history line with `ARC> `.
– After `on`, rods that were read are reported as well as empty ones (`Rod 1: OK, condition X%` / `Rúd 1: OK, kondíció X%`).
– The LightComponent color panel no longer opens when the terminal is selected. allowingameediting=false was not enough: LightColor is [InGameEditable], Test Mode can build the editor HUD with inGame=false (which ignores that flag), and the in-game editable cache can still treat the item as editable. Runtime AllowInGameEditing is now forced off for lights and the Terminal, and a Harmony prefix on Item.CreateEditingHUD treats Test Mode as in-game.
– Welcome is a single line. In Test Mode the vanilla Terminal draws the welcome without adding it to history; the plugin then drew a second copy. The first visible line is now reused and recorded in history without a duplicate.
– Reactor console sliders, the AutoTemp switch, and the heat-pulse buttons are disabled and visibly dimmed while ARC is in control. The red label already appeared because the HUD postfix ran, but Reactor.AutoTemp was assigned every control tick (the setter always calls UpdateUIElementStates and re-enables the sliders), and Reactor.Update re-enables the heat-pulse buttons every frame. AutoTemp is now only written when it is not already off, lock visuals are reapplied from Reactor.Update, and disabled controls are tinted. The ServerEventRead save/restore patch is unchanged.

Version: 0.0.2

– Terminal welcome now appears in a real round and in the submarine editor's Test Mode (vanilla TestGameMode showed the welcome once without adding it to history).
– Light components on the terminal (including the header glow) have allowingameediting turned off, so their color panel cannot steal the Terminal UI.
– Captain checks use the character job, the ID card job, and the card tags id_captain and jobid:captain. In editor Test Mode, if the character has no job, pin and lockdown are allowed when the controlled character holds any ID card (SPEC 5.3). Captain-check results are written to the F3 console.
– Trailing tofu glyphs on replies are fixed: Windows newlines are normalized so a leftover CR is not shown as an unknown character.
– Long replies, including help, are wrapped at the 200-character Terminal/chat limit (SPEC 6.1).
– `status` no longer ends with two "Unknown command" lines. The cause was that status lines beginning with "ARC" were written into the Terminal history and then parsed as new commands. The poller now snapshots the history count before handling a command, and WriteLine advances the seen-line cursor, so replies are not treated as input. The same fix applies to unprefixed `status` on the terminal and to `arc status` on the radio.
– On the terminal, commands are unprefixed only (`status`, `help`, `on`). The `arc` prefix is not an alias there. On the radio the `arc` prefix stays mandatory. `help` lists the unprefixed commands; `arc help` on the radio lists the prefixed form. `help <command>` describes every command (description, usage, example, allowed values). `help help` is a valid one-sentence explanation (SPEC 6).
– The reactor console lock visuals (greyed sliders, AutoTemp switch, and heat-pulse buttons, plus the red "Controlled by ARC" label) are applied every frame the HUD is open, from a postfix on UpdateHUDComponentSpecific as well as UpdateUIElementStates. Each Harmony patch logs OK or FAILED to the F3 console. The lock itself (setpoint overwrite and ServerEventRead restore) was already working.

Version: 0.0.1

– Added the ARC terminal item, using the final12 sprite and the three status lamps.
– The plugin links each terminal to reactors through the SPEC 4.4 wiring, reads reactor state, and drives the green, red, and blue lamps (SPEC 14.2.1).
– Terminal pin labels reuse the vanilla reactor connection.* keys and follow the reactor's pin order, so names match the reactor in every language.
– SPEC 4.2 and 4.6 now use the same pin order and vanilla connection.* display names as the terminal item.
– Input pins whose vanilla label is an "out" name now use custom arc.pin.* keys with _in / _be labels; the other pins stay on the vanilla connection.* keys.
– fuel_in now uses a custom arc.pin.fuel_in label (fuel_in / üzemanyag_be); fuel_percentage_in is back on the vanilla connection.fuelpercentageout label.
– The terminal sprite is the final14 art (full pump and oxygen gauge extracts). Unused final12 and final13 item textures were removed from the mod; art sources and XCFs were left in place.
– Indicator lamps are drawn on the item with alphablend and baked worn-lit overlays; they do not add a room light (range 0).
– The terminal can be fabricated (vanilla terminal, circuit box, FPGA circuit, and 2 copper; electrical skill 50, 30 seconds at the fabricator). It is not sold in stores. A fabricated unit is mounted with a wrench.
– Repairable is a 1:1 copy of the vanilla reactor (electrical 55, screwdriver, the same wear, delay, and failure shock). Natural wear still stops at 10%. Condition-tier control effects that need a Harmony patch (console lock when broken or unpowered) are not in this pass; the plugin already applies a cold shutdown every frame when it can.
– Automatic reactor control (SPEC 7.3) is in this pass: with the terminal wired and `arc on`, ARC writes fission and turbine setpoints directly and turns vanilla AutoTemp off. It does not send signals on the three control outputs (SPEC 4.4.5). Heat and meltdown protection, a protection lock, `arc restart`, limited operation below 20% condition, and slower follow below 50% are included. Docking automation and the section 13 status output pins are not in this pass.
– The terminal display uses the vanilla Terminal UI with an `ARC> ` prompt, a welcome message, a dark screen when unpowered, a broken-state message when the terminal is at 0% and still has power, and a flicker in degraded operation. PIN entry is prompted as four digits shown as asterisks, and is not kept in the history or the server log.
– Harmony patches (in `src/Shared/ArcHarmonyPatches.cs`) lock the reactor console in automatic mode, including a save-and-restore patch on `Reactor.ServerEventRead` that never skips the original method, a greyed-out client UI with the automatic lever shown for appearance only, a bot `CrewAIOperate` patch that still allows fuel changes, a lock plus cold shutdown when the terminal is unpowered or broken, and radio-command intercepts. The power button remains the emergency shutdown (8.3). These patches must be rechecked after every game update. The plugin uses the game's `0Harmony.dll` at runtime and does not ship a copy.
– Battery priority (11.3) is on by default in automatic mode: if the batteries can cover the load they do so and the reactor goes to warm idle; otherwise the reactor supplies the remainder; below the reserve (default 10%, with 5 percentage points of hysteresis) discharge is held back. `arc battery`, `prio`, `charge`, and `reserve` are included. Docking-based charging is not in this pass.
– Radio commands (6.3) work when `arc radio` is on (the default), the player has a headset that can transmit, and they are in range. The command is not broadcast; the reply goes only to the sender. If several terminals are in range, the nearest one the player is allowed to use is chosen.
