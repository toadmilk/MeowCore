using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2.Data.Items;

namespace Meowcore;

/// <summary>
/// Item wording for messages and logs, plain text (for Recent Events BBCode with icons see
/// <see cref="RecentEvents.ItemList"/>).
/// <code>
/// ItemText.Count(nest, 5)                  // "5x Bird Nests"
/// ItemText.List(gained)                    // "3x Eggs, 12x Feathers"
/// ItemText.RarestFirst(gained, shareOf)    // order for "and found: ..." lists
/// </code>
/// </summary>
public static class ItemText
{
    /// <summary>The item's name, singular or plural for <paramref name="qty"/>.</summary>
    public static string Name(Item item, long qty) => item.DisplayName.GetPluralText((int)Math.Min(qty, int.MaxValue));

    /// <summary>The start of an item tile's tooltip: its name, then how many the bank holds.</summary>
    public static string Tooltip(Item item) => $"{Name(item, 1)}\n{GameBank.Quantity(item):N0} in bank";

    /// <summary>"1,234x Name".</summary>
    public static string Count(Item item, long qty) => $"{qty:N0}x {Name(item, qty)}";

    /// <summary>"3x Eggs, 12x Feathers".</summary>
    public static string List(IEnumerable<(Item item, long qty)> items, string separator = ", ") =>
        string.Join(separator, items.Select(x => Count(x.item, x.qty)));

    /// <summary>
    /// Items ordered for a "found" list: rarest first by <paramref name="rarity"/> (a drop share, smaller = rarer;
    /// null = unknown, those go last), then fewest, then most valuable, then by id.
    /// </summary>
    public static List<(Item item, long qty)> RarestFirst(IEnumerable<(Item item, long qty)> items, Func<Item, double?> rarity) =>
        items.OrderBy(g => rarity(g.item) ?? double.MaxValue)
             .ThenBy(g => g.qty)
             .ThenByDescending(g => g.item.SellsFor.Quantity)
             .ThenBy(g => g.item.Id)
             .ToList();
}
