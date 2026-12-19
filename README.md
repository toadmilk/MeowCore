# Meow Core mods for Melvor Idle 2

<img src="https://raw.githubusercontent.com/toadmilk/MeowCore/main/docs/header.png" alt="Meow Core" width="900">

![Tested on Melvor Idle 2 v0.11.9](https://img.shields.io/badge/tested%20on%20Melvor%20Idle%202-v0.11.9-6b4f2a)
[![Nexus Mods](https://img.shields.io/badge/Nexus%20Mods-download-d98f40)](https://www.nexusmods.com/melvoridle2/mods/107)

Sick of opening and selling bird nests? Over pressing the repair enclosure button for the 20th time today? Annoyed at constantly swapping the crop you're growing, or crafting just the right ratios of runes, to the point where you just use melee for fewer kills an hour? Then these are the mods for you.

Quality-of-life automation for Melvor Idle 2:

- **Pick what you want.** Each mod is separate and highly customisable, so you automate as much or as little as you like.
- **Opinionated.** Each one starts with the choices I'd make myself, so it works well straight away. Every choice can be changed in its window.
- **No advantage.** They only do what you could do by hand, through the game's own buttons and rules. For example, Meow Farm only uses the game's own farming automations, with their costs, and skips seeds you haven't unlocked automation for. The one exception is Meow Idle's unlimited offline time, which is off unless you turn it on.

They're designed to improve the vanilla Melvor Idle 2 experience, not take away from it.

<img src="https://raw.githubusercontent.com/toadmilk/MeowCore/main/docs/thumbnail.png" alt="Let the cat do the chores." width="600">

### Meow Core

`MeowCore/`: The shared base. Adds a Meow Core entry to the top bar and a menu listing the installed Meow Core mods (also opened with **F2**). Each mod's window has its own key too: **F3** Sell, **F4** Farm, **F5** Ranch, **F6** Idle, **F7** Remind, **F8** Runecraft, **F10** Open (Bury has none to start with). All keys can be changed in the loader's F1 menu. Other mods build on it. Details: [MeowCore/README.md](https://github.com/toadmilk/MeowCore/blob/main/MeowCore/README.md).

<img src="https://raw.githubusercontent.com/toadmilk/MeowCore/main/docs/meowcore-menu.png" alt="Meow Core" width="600">

### Meow Bury

`MeowBury/`: Buries bones and other buryable items automatically as they reach the bank, for Prayer Points, using the game's own Bury action. Pick items in its window; locked items can't be added or buried; keeps one of each by default. Keeps working during the game's offline catch-up.

<img src="https://raw.githubusercontent.com/toadmilk/MeowCore/main/docs/meow-bury.png" alt="Meow Bury" width="566">

### Meow Farm

`MeowFarm/`: Picks seeds, compost and toolbelt items for you by priority. Its four buttons per plot type set the game's farming automations for every plot you haven't ignored, and override changes made on the farm page. Seeds are only picked for plots with Auto Plant on, and compost for plots with Auto Compost on. A plot Auto Plant left empty is planted for you while you have the Wine for it, and a plot you clear by hand is ignored. Also keeps Wine stocked, locks the items it uses and runs the Grain Mill. Keeps working during the game's offline catch-up (Work while offline).

<img src="https://raw.githubusercontent.com/toadmilk/MeowCore/main/docs/meow-farm.png" alt="Meow Farm" width="900">

### Meow Idle

`MeowIdle/`: For when your character is doing nothing. Asks before Main Menu or Quit to Desktop while no skill or combat is running, and can train a skill whenever you go idle (Woodcutting, Mining, Fishing, trapless Hunting or Astrology), including before offline progress. It picks what to train by your custom order, XP / hour, GP / hour, fewest in bank, Mastery tasks or, for Astrology, least majors, and can use that skill's auroras. Can also remove the game's 24 hour limit on offline progress (off by default).

<img src="https://raw.githubusercontent.com/toadmilk/MeowCore/main/docs/meow-idle.png" alt="Meow Idle" width="580">

### Meow Open

`MeowOpen/`: Opens chests and other openable items automatically. Pick items in its window; locked items can't be added or opened; keeps one of each by default. Keeps working during the game's offline catch-up.

<img src="https://raw.githubusercontent.com/toadmilk/MeowCore/main/docs/meow-open.png" alt="Meow Open" width="600">

### Meow Ranch

`MeowRanch/`: Repairs enclosures and pets animals, refills an enclosure by your priority when an animal dies (keeping a gold floor), feeds the treats you allow while you have enough, and keeps the ranching toolbelt filled. Keeps working during the game's offline catch-up (Work while offline).

<img src="https://raw.githubusercontent.com/toadmilk/MeowCore/main/docs/meow-ranch.png" alt="Meow Ranch" width="900">

### Meow Remind

`MeowRemind/`: Reminds you to use your food, potions and consumables, with a notification and red marks, and tells you when you run out. Choose the items for each skill. Does not swap for you, only sends notifications.

<img src="https://raw.githubusercontent.com/toadmilk/MeowCore/main/docs/meow-remind.png" alt="Meow Remind" width="600">

### Meow Runecraft

`MeowRunecraft/`: Once you craft a rune, keeps crafting runes at the ratios you set, using rune packs when they give more. Can take the ratios from a loadout's spell and imbuement, mine essence when it runs out, and keep the toolbelt's potion, utility and tool slots filled. Keeps going during the game's offline catch-up.

<img src="https://raw.githubusercontent.com/toadmilk/MeowCore/main/docs/meow-runecraft.png" alt="Meow Runecraft" width="600">

### Meow Sell

`MeowSell/`: Sells selected items automatically when they enter your bank. Pick items in its window; locked items can't be added or sold; keeps one of each by default. Keeps working during the game's offline catch-up.

<img src="https://raw.githubusercontent.com/toadmilk/MeowCore/main/docs/meow-sell.png" alt="Meow Sell" width="600">

## Requirements

Melvor Idle 2 with a mod loader:
[Astrolabe Loader](https://github.com/Astrolabe-Melvor/loader) or
[Melvor Mod Loader](https://github.com/falorfrozen-cmd/MelvorModLoader).
Both work; Astrolabe is slightly more feature-rich.
Tested on Melvor Idle 2 v0.11.9 with Astrolabe Loader 0.5.11 (the game needs 0.5.11 or newer), and on v0.11.8 with Melvor Mod Loader 0.3.1.

## Installing

1. Download the zip from [Nexus Mods](https://www.nexusmods.com/melvoridle2/mods/107) or the [latest release](https://github.com/toadmilk/MeowCore/releases/latest).
2. Unzip it into `Melvor Idle 2\mods`, so you get `mods\MeowCore`, `mods\MeowFarm` and so on.
3. Start the game.

Meow Core is required; the other mods are optional, so just delete the folders of any you don't want.
To update, unzip the new release over the old one. Don't delete the folders first: your settings are saved in them.

## Enjoying the mods?

⭐ If they save you some clicks, please star the repo, endorse it on Nexus Mods and chuck me a follow.

## Feedback and contributing

Feedback, bug reports and ideas are welcome: [open an issue](https://github.com/toadmilk/MeowCore/issues).
[Pull requests](https://github.com/toadmilk/MeowCore/pulls) are encouraged too.
Made an automation mod you think would fit well into Meow Core? Please open a pull request and it will likely be
added. [MeowCore/README.md](https://github.com/toadmilk/MeowCore/blob/main/MeowCore/README.md) shows how to build one.

## Credits

Inspired by **SEMI** (Scripting Engine for Melvor Idle). Huge thanks to **Psycast** and **TehAlpacalypse** for creating [SEMI Core](https://mod.io/g/melvoridle/m/semi-core#description) and all of its submods, which these mods are inspired by. I also worked on [SEMI's Auto Farming](https://mod.io/g/melvoridle/m/semi-auto-farming#description) & [SEMI's Auto Runecrafting](https://mod.io/g/melvoridle/m/semi-auto-runecrafting#description), specifically on the Into the Abyss expansion updates.

The windows and buttons use the **Astrolabe UI** kit from the [Astrolabe Loader](https://github.com/Astrolabe-Melvor/loader). Thanks to **Elocrypt** for making Astrolabe.

## License

Copyright (c) 2026 toadmilk. Licensed under the GNU General Public License v3.0 (GPL-3.0). See [LICENSE](https://github.com/toadmilk/MeowCore/blob/main/LICENSE).

You may use, change and share these mods. If you share a changed version, keep this copyright notice and release your source under GPL-3.0 too.

`MeowCore/Kit/` is the **Astrolabe UI** kit by **Elocrypt**, still under its own MIT license ([MeowCore/Kit/LICENSE](https://github.com/toadmilk/MeowCore/blob/main/MeowCore/Kit/LICENSE)).
