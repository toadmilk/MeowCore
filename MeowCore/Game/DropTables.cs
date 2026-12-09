using System.Collections.Generic;
using GamesByMalcs.Melvor2.Data.DropTables;   // WeightedItemDrop
using GamesByMalcs.Melvor2.Data.Items;        // Item, OpenableCapability, ItemQuantity

namespace Meowcore;

/// <summary>
/// What an openable item (chest, nest, ...) can give, from the game's own data.
///
/// game 0.11.8, all public: <c>OpenableCapability.AlwaysDrops</c> (ItemQuantity: given every open) and
/// <c>OpenableCapability.DropTable</c> (IReadOnlyWeightedTable&lt;WeightedItemDrop&gt;: one entry rolled per open,
/// each with Item, Weight, MinQuantity, MaxQuantity). The table's own <c>GetItemChance(entry)</c> is
/// Weight / TotalWeight, the same number the game's chest "drops" view shows.
/// <code>
/// IReadOnlyDictionary&lt;Item, double&gt; shares = DropTables.GetShares(chest);   // reward -> chance per open
/// </code>
/// A share is the chance per open of getting that item at all: 1.0 for always-drops, the table chance for rolled
/// ones (added up if an item is in the table more than once). Smaller = rarer. Cached per item; empty for an item
/// that isn't openable.
/// </summary>
public static class DropTables
{
    static readonly Dictionary<Item, IReadOnlyDictionary<Item, double>> s_cache = new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
    static readonly IReadOnlyDictionary<Item, double> s_empty = new Dictionary<Item, double>();

    // A character's items are its own objects: the cache is emptied when it closes (Meow Core does this).
    internal static void Clear() => s_cache.Clear();

    /// <summary>Each reward of <paramref name="openable"/> with its chance per open (0..1).</summary>
    public static IReadOnlyDictionary<Item, double> GetShares(Item openable)
    {
        if (s_cache.TryGetValue(openable, out var cached)) return cached;
        if (!openable.Capabilities.TryGet<OpenableCapability>(out OpenableCapability? cap) || cap == null) return s_empty;

        var shares = new Dictionary<Item, double>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        foreach (ItemQuantity always in cap.AlwaysDrops)
            shares[always.Item] = 1.0;
        if (cap.DropTable != null)
            foreach (WeightedItemDrop entry in cap.DropTable.Items)
                shares[entry.Item] = System.Math.Min(1.0, shares.GetValueOrDefault(entry.Item) + cap.DropTable.GetItemChance(entry));

        s_cache[openable] = shares;
        return shares;
    }

    /// <summary>The chance per open of <paramref name="reward"/> from <paramref name="openable"/>, or null if it
    /// isn't in its tables.</summary>
    public static double? ShareOf(Item openable, Item reward) =>
        GetShares(openable).TryGetValue(reward, out double s) ? s : null;
}
