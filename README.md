# Gimme Thrust

Space Engineers 2 prototype plugin: select a thruster in the terminal's Control Panel and see the maximum thrust it can give.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it

1. Unzip anywhere.
2. Double-click `launch.cmd`. It finds Space Engineers 2 through Steam and starts it with the plugin.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
3. Load a world, open the terminal (K) on a ship, go to the Control Panel and select a thruster. Its max thrust shows under the block description.

Prefer starting from Steam? Add this to the game's Launch Options instead:
`-plugins:"C:\full\path\to\GimmeThrustMP.dll"`

## What it does

- **Max thrust**: the thruster's rated maximum thrust from its block definition (for example 40.0 kN for a large atmospheric thruster).
- **Available here** (single player): what it can give right now, at the ship's current spot. That counts whether the block is on, whether it has power or fuel, and its thrust-type efficiency at the current air density (ion thrusters weaken in air, atmospheric ones in space) or under water. It refreshes about once a second while the thruster stays selected.
- Select several blocks and it sums all selected thrusters and says how many are off or without power.
- Nothing is saved into your world, and the game's own values are never changed.

## Keys

None. It needs no keys.

## Known limits

- "Available here" needs single player (it reads the in-process server). As a multiplayer client you only see the rated max thrust.
- The rated value comes from the block definition; mods that change thrust at runtime aren't reflected in it.
- Built against Space Engineers 2 4.1.1.97 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\GimmeThrustMP\`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

## Build from source

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.

## Unofficial plugin and credits

This is an unofficial, fan-made plugin for Space Engineers 2. It is not made, endorsed or
supported by Keen Software House. Space Engineers 2 and its game code, assets and trademarks
belong to [Keen Software House](https://www.keenswh.com/).

The project was started from Keen's SE2 prototype plugin scaffold (the PrototypeEngineers
skill in [Se2PrototypeHubandSkill](https://github.com/KeenSoftwareHouse/Se2PrototypeHubandSkill)),
including the vendored `SE2Core\` folder (MIT licence, (c) Keen Software House s.r.o.; see
THIRD-PARTY-NOTICES.md), and has been modified. This repository contains no
game files, game assets or decompiled game code: the game's DLLs are referenced from your own
Steam install at build time.

## Licence

The plugin's own code is MIT-licensed: see `LICENSE`. Keen's `SE2Core\` and template scripts keep their own MIT licence (`THIRD-PARTY-NOTICES.md`).
