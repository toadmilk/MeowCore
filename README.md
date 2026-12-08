# Meow Core mods for Melvor Idle 2

Quality-of-life mods for Melvor Idle 2.

- **Meow Core** (`MeowCore/`): the shared base. Adds a Meow Core entry to the top bar and a menu listing the
  installed Meow Core mods. Other mods build on it. Details: [MeowCore/README.md](MeowCore/README.md).
![Meow Core](docs/meowcore-menu.png)
- **Meow Open** (`MeowOpen/`): opens chests and other openable items automatically.
  Pick items in its window; locked items can't be added or opened; optional "keep one of each".
![Meow Open](docs/meow-open.png)
- **Meow Sell** (`MeowSell/`): sells selected items automatically when they enter your bank.
  Pick items in its window; locked items can't be added or sold; keeps one of each by default.
![Meow Sell](docs/meow-sell.png)


- **Meow Farm** (`MeowFarm/`): picks each farming plot's seed (custom order or fewest crops in bank) and compost
  by a priority you set; the game's own farming automations still incur the Wine cost.
  Also switches the game's Auto Plant / Harvest / Water / Compost for a whole plot type at once, shows each plot
  type's estimated Wine per day, and can keep Wine topped up from the shop. Locks the seeds, compost and Wine it uses in the bank so they aren't sold. Posts a Recent Events notice if it can't buy enough Wine or a plot type runs out of seeds to plant. It never plants, harvests or composts
  itself. On the mill page it can keep the mill running, top up its stored
  goods after each Mill Farm harvest, and switch product by priority.
![Meow Farm](docs/meow-farm.png)
- **Meow Ranch** (`MeowRanch/`): keeps your enclosures in good repair and your animals happy. Repairs enclosures
  you can afford once maintenance drops below a % you pick (75% by default, which is the recommended level), and pets animals that want it.

## Requirements

Melvor Idle 2 with a mod loader:
[Astrolabe Loader](https://github.com/Astrolabe-Melvor/loader) or
[Melvor Mod Loader](https://github.com/falorfrozen-cmd/MelvorModLoader).
Both work; Astrolabe is slightly more feature-rich.

## Credits

Inspired by **SEMI** (Scripting Engine for Melvor Idle). Huge thanks to **Psycast** and **TehAlpacalypse** for creating SEMI Core and all of its submods, which these mods are modelled on. I also worked on SEMI's Auto Farming, specifically on the Into the Abyss expansion update for it.

The windows and buttons use the **Astrolabe UI** kit from the [Astrolabe Loader](https://github.com/Astrolabe-Melvor/loader). Thanks to **Elocrypt** for making Astrolabe.

## License

MIT. See [LICENSE](LICENSE).

`MeowCore/Kit/` is the Astrolabe UI kit by Elocrypt, included under its own MIT license ([MeowCore/Kit/LICENSE](MeowCore/Kit/LICENSE)).
