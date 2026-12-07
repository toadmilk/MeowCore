# MeowCore

Inspired by SEMI Core and its submods by Psycast and TehAlpacalypse; see Credits in the [root README](../README.md).

The shared base for my Melvor Idle 2 mods. Feature mods (Meow Open, ...) reference it and plug into its menu.
Works with the Astrolabe Loader or Melvor Mod Loader (see the [root README](../README.md)); without Astrolabe's UI kit
the windows use a plainer look.

## What lives here

| File | What it is |
|---|---|
| `MeowcoreMod.cs` | The mod itself: the **MeowCore** entry in the game's top bar (a copy of the Guide entry with the game's cat icon) and the **MeowCore menu**: one card per registered feature. |
| `MeowcoreApi.cs` | What feature mods call: `RegisterFeature`, `ShowMenu` (for a Back button), `CloseMenu`, `CloseAll`, `Log`. |
| `Ui/Kit.cs` | `AKit`: the Astrolabe UI kit (internal to the loader) reached by reflection: `Box`, `Tex`, `Btn`, `Check`, `Heading`, `Hint`, `Icon`, `Rarity`, `Theme`, texture paths. |
| `Ui/Windows.cs` | `IWin` and the two window kinds (kit window / plain modal). Fixed size: no resize grip, no scroll bar. |
| `Ui/Ui.cs` | `Ui.MakeWindow`, controls (`Btn`, `Check`, `Heading`, `Hint`, `Dim`, `Indent`, `Icon`), `StyleToggle` (green-when-on tiles), `LockBadge`, `Toast`, `PanelStyle`, `Palette`. |
| `RecentEvents.cs` | `RecentEvents.Post(game, title, text, icon, items, more, log)`: an entry in the game's Recent Events list, with item icons, in MeowCore's filter category. |
| `EventFilter.cs` | Adds the **MeowCore Notifications** row to the game's own Recent Events **Event Filtering** list, under "Item Lost due to Bank Full". |
| `Game/GameSession.cs` | `GameSession.Current`, `Opened` / `Closed` events: MeowCore notices a character opening or closing once and tells every mod. |
| `Game/GameBank.cs` | The open character's bank: `Quantity`, `IsLocked`, `LockedItems`, `IsFull`, `Snapshot` / `Gained`, and main-thread events `ItemGained`, `LockChanged`, `StacksChanged` (hooked per character, unhooked on close). |
| `Game/MainThread.cs` | `MainThread.Post(action)`: hand work from the game's background threads to the main thread (run at MeowCore's next frame). |
| `Game/ItemText.cs` | Item wording: `Name`, `Count` ("5x Bird Nests"), `List`, `RarestFirst`. |
| `Game/DropTables.cs` | `DropTables.GetShares(openable)` / `ShareOf`: each reward's chance per open, from the game's own drop table (`OpenableCapability.AlwaysDrops` and `DropTable`). |
| `Settings.cs` | `CharacterSettings<T>` (per-character JSON in a mod's folder) and `MeowcoreSettings` (MeowCore's own: `mods\MeowCore\settings.json`). |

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
       icon: () => someTexture, open: ShowMyWindow, status: () => "On");
   ```
3. Windows: `IWin win = Ui.MakeWindow("My Mod", 0, onClosed: Save);` then fill `win.Body`, add
   `Ui.Btn("Back", MeowcoreApi.ShowMenu)` to `win.Header`, and in `ShowMyWindow` call `MeowcoreApi.CloseMenu(); win.Open();`.
   The top-bar button closes every window made this way (each runs its `onClosed` once).
4. Notices: `RecentEvents.Post(game, "My Mod", RecentEvents.Escape(text), icon, items, log: ctx.Log)`; if it returns
   false, fall back to `Ui.Toast(...)`.
5. Settings: `new CharacterSettings<MySettings>(ctx.Directory)` then `Load(game)` / `Save(game, s)`.
6. Characters and the bank: subscribe in `OnLoad` to `GameSession.Opened` / `Closed` (load and save settings
   there) and to `GameBank.ItemGained` / `LockChanged` / `StacksChanged`; they run on the main thread and MeowCore
   cleans up the game hooks itself when a character closes.

## Load order

Astrolabe loads every `mods\*\*.dll`, sorted by full path (case-insensitive), into one shared load context that can
resolve DLLs from every mod folder, and calls each mod's `OnLoad` as it goes. `mods\MeowCore` sorts before
`mods\MeowOpen` ("meowc" < "meowo"). The API doesn't depend on that anyway: registrations made before Meowcore's
`OnLoad` are kept, and log lines are held until it has started.
