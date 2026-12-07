# Meow mods for Melvor Idle 2

Quality-of-life mods for Melvor Idle 2.

- **MeowCore** (`MeowCore/`): the shared base. Adds a MeowCore entry to the top bar and a menu listing the
  installed MeowCore mods, plus a "MeowCore Notifications" row in the game's Recent Events filter. Other mods
  build on it. Details: [MeowCore/README.md](MeowCore/README.md).
- **Meow Open** (`MeowOpen/`): opens chests and other openable items automatically, inspired by SEMI Auto Open.
  Pick items in its window; locked stacks are never opened; optional "keep one of each".

## Requirements

- Melvor Idle 2 with the Astrolabe Loader.
- .NET 10 SDK to build.

## Build

Close the game first (it locks the DLLs), then:

```powershell
cd "E:\SteamLibrary2\steamapps\common\Melvor Idle 2\mods\MeowOpen"
dotnet build -c Release --no-incremental
```

This builds MeowCore too and writes the DLLs straight into `mods\MeowCore` and `mods\MeowOpen`.
The game folder is `GameDir` in each `.csproj` (defaults to the Steam path above); change it if yours differs.

Built DLLs and per-character settings (`settings.json`) are not in the repository.

## Credits

Inspired by **SEMI** (Scripting Engine for Melvor Idle). Huge thanks to **Psycast** and **TehAlpacalypse** for
creating SEMI Core and all of its submods, which these mods are modelled on. Meow Open is a port of SEMI's Auto Open.
