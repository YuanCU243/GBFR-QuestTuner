# GBFR Quest Tuner — source code

Source for the Reloaded-II mod **GBFR Quest Tuner** for *Granblue Fantasy: Relink*
(game version 2.1.1.0).

Nexus mod page: https://www.nexusmods.com/granbluefantasyrelink/mods/918

---

## What this mod does

- Adjusts quest difficulty: per-tier multipliers for monster HP, damage, stun gauge,
  OD gauge speed and boss attack cooldown.
- Per-quest overrides that take precedence over the tier settings.
- A boss HP HUD overlay (rendered by a separate PowerShell process, not by the game).
- Endless-summon drop table override: adds summon rows for every quest by shipping a
  modified `reward_summon.tbl` as a Reloaded-II data file.

## Why an antivirus engine may flag the DLL

The mod is a normal Reloaded-II mod: it reads and writes the game's process memory,
which is how basically every Relink gameplay mod works. The specific Windows APIs used are:

- `VirtualQuery` — enumerate memory regions (read-only) to find the game's data tables
- `ReadProcessMemory` / `Marshal.ReadInt32` — read table rows
- `Marshal.WriteInt32` / `VirtualProtect` — write the patched values back

There is no networking code, no file encryption, no process injection into other
processes, no persistence and no code packing.

## Repository layout

```
Mod.cs                       main mod entry point and all game logic
RewardDrop.cs                reward table lookup / patching (drop table override)
HudOverlay.cs                writes HUD state to disk for the overlay process
Config.cs                    mod configuration
Configurator.cs              configurator launcher
gbfr.dbg.questwatch.csproj   project file
scripts/                     PowerShell UI (configurator + HUD overlay)
libs/                        (not committed — see build steps)
```

## Build steps

1. Install the **.NET 9 SDK** (https://dotnet.microsoft.com/download/dotnet/9.0).
2. Create a `libs` folder next to `gbfr.dbg.questwatch.csproj` and copy these three
   assemblies from your Reloaded-II installation into it
   (they are part of Reloaded-II, not part of this repository):

   ```
   Reloaded.Mod.Interfaces.dll
   Reloaded.Hooks.Definitions.dll
   Reloaded.Hooks.ReloadedII.Interfaces.dll
   ```

3. Build:

   ```
   dotnet build gbfr.dbg.questwatch.csproj -c Release
   ```

4. The output is `bin/Release/net9.0/gbfr.dbg.questwatch.dll`. Put it in a Reloaded-II
   mod folder together with `ModConfig.json`, the `switcher`, `hud` and `lang` folders.

## License

MIT (except the enemy name tables under `lang/`, which are from
[villith/relink-logs](https://github.com/villith/relink-logs) and are MIT licensed —
see `licenses/RELINK-LOGS-MIT.txt` in the released package).
