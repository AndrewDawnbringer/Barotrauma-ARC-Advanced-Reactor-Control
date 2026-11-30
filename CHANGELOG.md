# Changelog

Entry format:

Version: X.Y.Z
– change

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
– Automatic reactor control (SPEC 7.3) is in this pass: with the terminal wired and `arc on`, ARC writes fission and turbine setpoints directly and turns vanilla AutoTemp off. It does not send signals on the three control outputs (SPEC 4.4.5). Heat and meltdown protection, a protection lock, `arc restart`, limited operation below 20% condition, and slower follow below 50% are included. Battery management, docking automation, console locking, and the section 13 status output pins are not in this pass.
