# TODO — ARC – Advanced Reactor Control

Status: design. Targeted at game version 1.15.33.2, using the official C# plugin API.

## Next

1) Remaining open items and tests in `SPEC.md` section 20 (companion circuit box, Workshop plugin loading, and battery discharge hold-back).
2) Finalize the specification at version 1.0.
3) Single-player prototype:
   - `arc_terminal` item (XML), a variant of the vanilla Terminal
   - intercept typed input (`Terminal` patch or `Item.SendSignal` patch)
   - `arc help` and `arc status`
4) Try the points marked `[test]` or `[proposal]` in `SPEC.md`.
5) Control: manual mode, heat protection, meltdown protection, and emergency shutdown.
6) Automatic mode (constant-temperature algorithm) and measurements for tuning.
7) Fuel warning (light and sound).
8) Docking automation.
9) State persistence (saved component properties, see `SPEC.md` section 15).
10) Multiplayer tests (hosted and dedicated server).
11) Localization (English and Hungarian), Workshop description, and icon.

## Maybe later

- A vanilla (wiring-only) variant is not planned at this time (see `SPEC.md` section 1). If that changes, it is still open whether it would live in this repository or a separate one.
- Reactor condition warning (`arc cond`), overload warning, and a command log are already specified (`SPEC.md` sections 9.6, 9.7, and 14.3) and can follow the core prototype.
