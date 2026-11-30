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
