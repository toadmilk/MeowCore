# Meow Core

The shared base for the Meow mods. A feature mod references Meow Core, gets a card in the **Meow Core** menu, and uses
the helpers below so that every mod looks and behaves the same. Meow Core works with both the Astrolabe Loader and the
Melvor Mod Loader.

Inspired by SEMI Core. See Credits in the [root README](../README.md).

## Making a feature mod

**1. Project.** Copy `MeowOpen.csproj` into a new folder `mods\MyMod\` and reference Meow Core:

```xml
<ProjectReference Include="..\MeowCore\MeowCore.csproj"><Private>false</Private></ProjectReference>
```

Keep `Private=false`. If a second copy of `MeowCore.dll` ends up in your folder, the loader loads it as a second mod.

**2. Menu card.** In `OnLoad`:

```csharp
MeowcoreApi.RegisterFeature("mymod", "My Mod", "One line about what it does.",
    icon: () => someTexture, open: ShowMyWindow, enabled: () => settings.Enabled);
```

`enabled` (optional) shows the card green while on and grey while off. `status: () => "..."` adds a dim line.

**3. Window.**

```csharp
IWin win = Ui.MakeWindow("My Mod", 0, onClosed: Save);   // then fill win.Body
void ShowMyWindow() { MeowcoreApi.CloseMenu(); win.Open(); }
```

The Meow Core button in the top bar (or **F2**) closes every window made this way. F2 is listed in the loader's
Mods menu (F1), where it can be changed.

To give your window its own key, add `MeowcoreApi.AddKey(ctx, "My Mod", ShowMyWindow, Key.F11);` after
`RegisterFeature`. The key opens the window, and closes it again while it is showing. It is listed in the F1 menu
too, and skipped if the game already uses that key. Meow Core's own mods use F2 to F8 and F10. `Key.None` lists it without a key, for the player to pick one.

**4. Settings.** `new CharacterSettings<MySettings>(ctx.Directory)`, then `Load(game)` and `Save(game, s)`.
Settings are kept per save.

**5. Characters and the bank.** Subscribe once in `OnLoad`:

- `GameSession.Opened` / `Closed`: load and save your settings here.
- `GameBank.ItemGained`, `LockChanged`, `StacksChanged`.

These events run on the main thread. Meow Core unhooks the game when a character closes. Act only on game events like these: no timers or per-frame checks.

**6. Notices.** `RecentEvents.Post(game, "My Mod", RecentEvents.Escape(text), icon, items, log: ctx.Log)` adds an
entry to the game's Recent Events. If it returns false, use `Ui.Toast(...)` instead.
`RecentEvents.Notice(game, "My Mod", text, icon)` is the one-line version, with the toast built in. `Once` sends a
problem's notice once, and again only after `Resolved`.

## What you can use

**Menu and logging:** `MeowcoreApi`
- `RegisterFeature`, `AddKey`, `ShowMenu`, `CloseMenu`, `CloseAll`, `Log`

**Windows and controls:** `Ui`, in `Ui/`
- `Ui.MakeWindow`, `Ui.Toggle`: windows that always fit their content.
- `Btn`, `Check`, `Number`, `KeepAtLeast`, `Heading`, `Hint`, `Dim`, `Indent`, `Icon`, `Spacer`, `LoadTexture`, `Toast`, `Mark`
- `Section`: an icon and title with a column under it. `Card`: a panel to group sections in.
- `CardPanel`: a bare panel in the game's worn card look. Use it for any box inside a window (a plain
  `PanelContainer` comes out as a flat black box).
- `ResetBtn`: the small square ⟲ button.
- `StyleToggle`: a tile that is green while on. `LockBadge`: the bank lock mark.
- `CheckBoxes`: a list of settings checkboxes (`Add`, `Refresh`).
- `ItemGrid`: on/off item tiles with lock badges, plus filtering and scrolling.
- `PriorityIcons`: a priority list of icon tiles. Drag to reorder, click to switch one off. `columns: 0` wraps to
  the width it's given; `reorder: false` makes it a plain on/off list.
- `DragReorder`: drag panels or rows by a handle to reorder them.
- `PriorityRow.Make`: the row above a priority list: on/off checkbox, sort dropdown and Reset.
- `PageFinder<T>`: hands you one of the game's pages when the game builds it (call `Search()` when a character opens); `accept` picks one page when the game reuses a view.
- `PageButton<T>`: a button that opens your window from a game page, in the look of the game's category buttons, dark green while open. By default it sits left of a category bar (`T`); `Beside`, `Right` and `Text` put it elsewhere; `Status` adds an On/Off box; `Shown` runs each time the page is shown.
- `Hidden.Get(obj, name)`: reads one of the game's non-public properties.
- `Follow`: keeps a control of yours lined up with one of the game's, re-placing it only when that one moves, resizes, shows or redraws.

**The game:** in `Game/`
- `GameSession.Current`: the open character.
- `GameBank`: `Quantity`, `IsLocked`, `LockedItems`, `IsFull`, `HasRoomFor`, `Lock`, `Snapshot` / `Gained`
- `ItemText`: item wording, such as `Count` ("5x Bird Nests"), `List`, `Name` and `Tooltip` (name and bank count).
- `DropTables`: each reward's chance per open, read from the game's drop tables.
- `ToolbeltLists`: keeps a skill's toolbelt Potion and Utility slots filled by priority, with its settings panel
  (stacked, or side by side with `sideBySide`; `underPotions` adds your own rows). `Watch` tells you when to call
  `Equip`, which fills the slots and locks the items in the bank. Meow Farm, Meow Ranch and Meow Runecraft use it.
  `ToolbeltLists.EquipFirst` puts the first item you have from a list into one slot (Meow Runecraft's pickaxe).
- `MainThread.Post(action)`: runs code on the main thread when it's called from a game background thread.
- `Ids.Local(id)`: an id without its namespace.

**UI kit:** `using Astrolabe.UI;` gives you `Kit` and `KitWindow`. They come from the
[Astrolabe UI kit](https://github.com/Astrolabe-Melvor/loader/tree/main/Kit) by Elocrypt (MIT), copied unchanged into
`Kit/`. Update it by replacing those files. `KitWindow.Meow.cs` is Meow Core's own addition.

If more than one mod needs some code, put it in Meow Core.

## Building and releasing

With the game closed, `build-all.ps1` in the `mods` folder builds Meow Core and then every mod.
`package-release.ps1 -Version 1.0.0` then puts the built DLLs, the README and the licences into `release\`.
The game folder is set once in `Directory.Build.props`: the folder `mods` is in, or pass `/p:GameDir="..."`.

## Load order

Load order doesn't matter. Calls a mod makes before Meow Core has loaded are kept and run once it starts.
