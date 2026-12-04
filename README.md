# ARC – Advanced Reactor Control

A non-profit Barotrauma mod that adds a terminal-controlled reactor management system. The `ARC Terminal` item lets the crew run the ship's reactor with commands: automatic and manual modes, heat and meltdown protection, fuel warnings, and docking automation.

The three status lamps on the right side of the terminal (see `SPEC.md` section 14.2.1): green = normal operation, red = alarm (overheating or overload), blue = low fuel or low reactor condition. The C# plugin drives them.

- Status: early implementation (automatic control, terminal UI, Harmony console lock, battery priority, radio commands). The plan is in [`SPEC.md`](SPEC.md).
- Version: 0.0.16
- Game version: `1.15.34.1`
- Technical basis: the game's official C# plugin API (since 1.15.30), plus Harmony (HarmonyX). LuaCs is not a dependency. Harmony patches (including the terminal history cap, a transpiler) live in `src/Shared/ArcHarmonyPatches.cs` and must be rechecked after every game update. At runtime the plugin uses the game's own `0Harmony.dll`; a copy is not shipped. CI compiles against the HarmonyX 2.16.0 NuGet package (same version as the game, compile-time only).
- Steam Workshop ID: none yet

The `mod` folder is the canonical content. It is copied into the game's `LocalMods` folder, not the other way around.

## Layout

- `SPEC.md` — detailed specification
- `TODO.md` — remaining work
- `CHANGELOG.md` — changelog
- `src/` — C# plugin source (client, server, and shared code)
- `mod/` — packaged mod content (`filelist.xml`, `PluginInfo.xml`, items, texts, textures; built DLLs go to `mod\Windows\Client` and `mod\Windows\Server`)
- `art/terminal/` — current layered source for the terminal sprite
- `test/ARC Sprite Test/` — local in-game sprite test mod
- `extras/` — Workshop description and other attachments
- `build.ps1` — builds the plugin
- `deploy.ps1` — mirrors `mod` into LocalMods

## Building and installing

The plugin compiles against the official FakeFish NuGet reference assemblies (`Barotrauma.ReferenceAssemblies.Vanilla` and `.Libraries`, version 1.15.33.2, the newest published; the game itself is 1.15.34.1 and the hook points are unchanged). A game install is not required to compile. If `GameDir` is set in `UserBuildData.props`, the local build references the game's `0Harmony.dll` instead of the HarmonyX NuGet package.

To copy the built mod into LocalMods, set the target in `UserBuildData.props` or with the `ARC_DEPLOY_DIR` environment variable. `UserBuildData.props.example` is the template; the filled-in `UserBuildData.props` is not part of the repository.

```powershell
# Copy the template and fill in your LocalMods path:
copy UserBuildData.props.example UserBuildData.props

.\build.ps1    # dotnet build -> mod\Windows\Client|Server
.\deploy.ps1   # robocopy /MIR mod\ -> LocalMods\Advanced Reactor Control (confirm with 'yes')
```

`/MIR` deletes anything in the destination that is not in `mod`. The script will not run unless `mod` contains `filelist.xml`.

Line endings are left unchanged on purpose (`.gitattributes`: `* -text`, `core.autocrlf=false`).


## Commands

On the terminal, type unprefixed commands (`help`, `status`, `on`, `log`). On the radio, the `arc` prefix is required (`arc status`, `arc log`). Every multi-line reply (`status`, `help`, `fuel`, `log`, and the fuel rods after `on`) is a set of aligned `label : value` groups with full words, as before 0.0.11, coloured (headers cyan, OK green, warnings yellow, errors red) and wrapped on words to the terminal's measured width, so no line wraps by itself and none is longer than 200 characters. Below 24 characters, and on the radio, the labels are not padded (compact `label : value` lines); radio replies keep the colours and arrive as one compact chat message (split only where the 200-character chat limit forces it). Every line carries one datum: one fuel rod, one battery, one missing wire, one command per line. The vanilla terminal keeps only 60 lines of history; ARC raises that to 150 for its own terminals with a small Harmony patch (other terminals are untouched; if the patch cannot be applied after a game update, ARC logs it to F3 and the terminal keeps 60). Each reply still stays at or below 40 lines (hard max 50, logged to F3 above 40). `help` is an overview of topics, `help <topic>` lists its commands, and `help <command>` describes one. `log` prints the last interventions with in-round game time. Important events (protection trip, overheating, a fuel rod running low, reactor condition, overload, power loss) are also sent on the radio by ARC itself, once per event, to everyone with a working headset in range of the terminal, while `radio` is on. `radio on|off` is the only switch for ARC text on the radio (commands and alerts); `chat` was removed in 0.0.15, and a saved `chat off` becomes `radio off`. `fuel` lists only the fuel rods, one per line. `cls` clears the terminal screen (terminal only). With a PIN set, radio commands need the PIN too: `arc pin 1234`. A reactor with no fuel at all is kept off until a rod is inserted, and the other reactors take the load. An overload (load above what the reactors and batteries deliver) gives one warning and never shuts the reactors down; only a real power loss (no supply on the terminal's grid for 10 s) does. Alerts are limited to one per event every 30 s on the terminal and 60 s on the radio. With the game in Hungarian the commands also have Hungarian words (`súgó`, `állapot`, `rudak`, `akku töltés ki`, `sziréna próba`, ...), matched without regard to accents or case; the English words always work, and `help` shows the words of the current language.

The reactor-console lock and overlay exist only in ARC automatic mode while the master switch is on. The overlay covers the whole console, including the POWER button (only the "?" help button, the drag handle, the settings cogwheel, and the fuel-rod container stay usable). In manual mode the vanilla sliders stay free; ARC's protections still apply. `off` always releases the lock, including when the ship has no power. Commands always work without terminal power; there is no "no power" command reply. Automatic mode can start a cold reactor on a dark ship the same way a hand start would. A short grid outage (under 10 seconds) only warns; after 10 seconds the reactor is cold-shut down, and automatic restart (on by default) then runs only below 45 C, without waiting for the terminal to be powered again. See SPEC section 6 for the full list.

## Why is this repository public?

A public repository is not required for this mod. Because it ships a compiled plugin DLL, the full source is published so that nothing is obfuscated and the code is fully transparent. That way it is clear that no harmful code is or will be included.

## License

All rights reserved for both the code and the art. The source is public for transparency and review. Viewing, building for personal use, and learning are permitted. Copying, redistribution, modified versions, reuploads (including to the Steam Workshop), and commercial use require prior written permission. See `LICENSE` for the full terms, including the disclaimer of warranty.

## Support

There is no guarantee of support, maintenance, or updates for future game versions. The mod is maintained on a best-effort basis, as the author's time allows. The software and assets are provided "as is"; see `LICENSE`.

## Contributing

Bug reports, fixes, and improvements are welcome as issues or pull requests to this repository. Standalone forks, re-releases, or Workshop reuploads are not permitted without the author's permission.

## Credits & notes

This is a fan-made mod. Barotrauma is © FakeFish / Daedalic Entertainment. This project is not affiliated with or endorsed by them.

This project was made with AI assistance. Design, direction, and review are by the author.
