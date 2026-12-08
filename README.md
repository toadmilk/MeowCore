# Meow Core mods for Melvor Idle 2

Quality-of-life automation for Melvor Idle 2 that takes care of the tedious mechanics so you don't have to.

Each mod is separate and highly customisable, so you can automate as much or as little as you like.

- **Meow Core** (`MeowCore/`): the shared base. Adds a Meow Core entry to the top bar and a menu listing the
  installed Meow Core mods. Other mods build on it. Details: [MeowCore/README.md](MeowCore/README.md).
![Meow Core](docs/meowcore-menu.png)
- **Meow Open** (`MeowOpen/`): opens chests and other openable items automatically.
  Pick items in its window; locked items can't be added or opened; optional "keep one of each".
![Meow Open](docs/meow-open.png)
- **Meow Sell** (`MeowSell/`): sells selected items automatically when they enter your bank.
  Pick items in its window; locked items can't be added or sold; keeps one of each by default.
![Meow Sell](docs/meow-sell.png)


- **Meow Farm** (`MeowFarm/`): picks seeds, compost and toolbelt items for you by priority, and switches the game's
  farming automations per plot type. Also keeps Wine stocked, locks the items it uses and runs the Grain Mill.
  It never plants, harvests or composts itself.
![Meow Farm](docs/meow-farm.png)
- **Meow Ranch** (`MeowRanch/`): repairs enclosures, pets and buys animals, and feeds treats. Repairs enclosures
  you can afford once maintenance drops below a % you pick (75% by default, which is the recommended level), and pets animals that want it. When an animal dies, fills its enclosure by priority (custom order, XP, GP, fewest in bank or Fertiliser) without going below a gold floor. Feeds treats only while you have plenty, and keeps the ranching toolbelt filled.
- **Meow Runecraft** (`MeowRunecraft/`): once you craft a rune, keeps crafting runes at the ratios
  you set, using rune packs when they give more. Can take the ratios from a loadout's spell and imbuement, mine
  essence when it runs out, and keep the toolbelt's potion, utility and Runegrafter slots filled.

## Requirements

Melvor Idle 2 with a mod loader:
[Astrolabe Loader](https://github.com/Astrolabe-Melvor/loader) or
[Melvor Mod Loader](https://github.com/falorfrozen-cmd/MelvorModLoader).
Both work; Astrolabe is slightly more feature-rich.

## Enjoying the mods?

⭐ If they save you some clicks, please [star the repo](https://github.com/toadmilk/MeowCore).

## Credits

Inspired by **SEMI** (Scripting Engine for Melvor Idle). Huge thanks to **Psycast** and **TehAlpacalypse** for creating SEMI Core and all of its submods, which these mods are modelled on. I also worked on SEMI's Auto Farming & SEMI's Auto Runecrafting, specifically on the Into the Abyss expansion updates.

The windows and buttons use the **Astrolabe UI** kit from the [Astrolabe Loader](https://github.com/Astrolabe-Melvor/loader). Thanks to **Elocrypt** for making Astrolabe.

## License

Copyright (c) 2026 toadmilk. Licensed under the GNU General Public License v3.0 (GPL-3.0). See [LICENSE](LICENSE).

You may use, change and share these mods. If you share a changed version, keep this copyright notice and release your source under GPL-3.0 too.

`MeowCore/Kit/` is the Astrolabe UI kit by Elocrypt, still under its own MIT license ([MeowCore/Kit/LICENSE](MeowCore/Kit/LICENSE)).
