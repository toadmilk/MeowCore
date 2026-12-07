# Meow Core

Inspired by SEMI Core and its submods by Psycast and TehAlpacalypse; see Credits in the [root README](../README.md).

The shared base for my Melvor Idle 2 mods. Feature mods (Meow Open, Meow Sell, ...) reference it and plug into its menu.
Works with the Astrolabe Loader or Melvor Mod Loader (see the [root README](../README.md)), with the same look on both:
Astrolabe's UI kit is compiled into MeowCore (see `Kit/`), the way Astrolabe's own mods carry it.

## What lives here

| File | What it is |
|---|---|
| `MeowcoreMod.cs` | The mod itself: the **Meow Core** entry in the game's top bar (a copy of the Guide entry with the game's cat icon) and the **Meow Core menu**: one card per registered feature. |
| `MeowcoreApi.cs` | What feature mods call: `RegisterFeature`, `ShowMenu` (for a Back button), `CloseMenu`, `CloseAll`, `Log`. |
| `Kit/` | The [Astrolabe UI kit](https://github.com/Astrolabe-Melvor/loader/tree/main/Kit) by Elocrypt (MIT, see `Kit/LICENSE`), copied unchanged from commit `448b8ec`: `using Astrolabe.UI;` gives `Kit` (theme, `Btn`, `Check`, `Label`, `Box`, ...) and `KitWindow`. To update it, replace those files with a newer copy. `KitWindow.Meow.cs` is ours: the few window extras Meow Core needs (fixed size, placing). |
| `Ui/Windows.cs` | `IWin`: the kit window, always fitted to its content (no resize grip, no scroll bar). |
| `Ui/Ui.cs` | `Ui.MakeWindow`, controls (`Btn`, `Check`, `Number`, `Heading`, `Hint`, `Dim`, `Indent`, `Icon`), `StyleToggle` (green-when-on tiles), `LockBadge`, `Toast`. |
| `Ui/ItemGrid.cs` | `ItemGrid`: the green on/off item tiles with lock badges, built once and then only refreshed or filtered (`SetItems`, `Refresh`, `Filter`, `Dimmed`, `Scrolled(rows)` for long lists). |
| `RecentEvents.cs` | `RecentEvents.Post(game, title, text, icon, items, more, log)`: an entry in the game's Recent Events list, with item icons, in Meow Core's filter category. |
| `EventFilter.cs` | Adds the **Meow Core Notifications** row to the game's own Recent Events **Event Filtering** list, under "Item Lost due to Bank Full". |
| `Game/GameSession.cs` | `GameSession.Current`, `Opened` / `Closed` events: Meow Core notices a character opening or closing once and tells every mod. |
| `Game/GameBank.cs` | The open character's bank: `Quantity`, `IsLocked`, `LockedItems`, `IsFull`, `Snapshot` / `Gained`, and main-thread events `ItemGained`, `LockChanged`, `StacksChanged` (hooked per character, unhooked on close). |
| `Game/MainThread.cs` | `MainThread.Post(action)`: hand work from the game's background threads to the main thread (run at Meow Core's next frame). |
| `Game/ItemText.cs` | Item wording: `Name`, `Count` ("5x Bird Nests"), `List`, `RarestFirst`. |
| `Game/DropTables.cs` | `DropTables.GetShares(openable)` / `ShareOf`: each reward's chance per open, from the game's own drop table (`OpenableCapability.AlwaysDrops` and `DropTable`). |
| `Settings.cs` | `CharacterSettings<T>` (per-character JSON in a mod's folder) and `MeowcoreSettings` (Meow Core's own: `mods\MeowCore\settings.json`). |

Put anything that more than one mod will use here.

## Writing a feature mod

1. New folder `mods\MyMod\` with a csproj like `MeowOpen.csproj`: the game/loader/Godot references, plus
   ```xml
   <ProjectReference Include="..\MeowCore\MeowCore.csproj"><Private>false</Private></ProjectReference>
   ```
   `Private=false` matters: the loader puts every mod in one load context, and a second copy of `MeowCore.dll`
   in your folder would be loaded as a second mod.
2. In `OnLoad`:
   ```csharp
   MeowcoreApi.RegisterFeature("mymod", "My Mod", "One line about what it does.",
       icon: () => someTexture, open: ShowMyWindow, enabled: () => settings.Enabled);
   // enabled: the menu entry is green while on, grey while off (optional; status: () => "..." adds a dim line)
   ```
3. Windows: `IWin win = Ui.MakeWindow("My Mod", 0, onClosed: Save);` then fill `win.Body`, add
   `Ui.Btn("Back", MeowcoreApi.ShowMenu)` to `win.Header`, and in `ShowMyWindow` call `MeowcoreApi.CloseMenu(); win.Open();`.
   The top-bar button closes every window made this way (each runs its `onClosed` once).
4. Notices: `RecentEvents.Post(game, "My Mod", RecentEvents.Escape(text), icon, items, log: ctx.Log)`; if it returns
   false, fall back to `Ui.Toast(...)`.
5. Settings: `new CharacterSettings<MySettings>(ctx.Directory)` then `Load(game)` / `Save(game, s)`.
6. Characters and the bank: subscribe in `OnLoad` to `GameSession.Opened` / `Closed` (load and save settings
   there) and to `GameBank.ItemGained` / `LockChanged` / `StacksChanged`; they run on the main thread and Meow Core
   cleans up the game hooks itself when a character closes.

## Load order

Astrolabe loads every `mods\*\*.dll`, sorted by full path (case-insensitive), into one shared load context that can
resolve DLLs from every mod folder, and calls each mod's `OnLoad` as it goes. `mods\MeowCore` sorts before
`mods\MeowOpen` and `mods\MeowSell` ("meowc" < "meowo" < "meows"). The API doesn't depend on that anyway: registrations made before Meowcore's
`OnLoad` are kept, and log lines are held until it has started.
