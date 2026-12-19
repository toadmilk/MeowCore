using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Data.Items;               // Item, OpenableCapability
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowOpen;

/// <summary>Meow Open's settings: the shared ones, and an old one.</summary>
public sealed class OpenSettings : AutoItemsSettings
{
    public bool? KeepOne { get; set; }   // the old on/off setting: read once, then dropped
}

/// <summary>
/// Meow Open: selected openable items are opened automatically as they reach the bank
/// (and when their stack is unlocked); locked stacks never are. Lives in the MeowCore menu (needs mods\MeowCore),
/// which also has the queue, settings and window (AutoItems), the item wording (ItemText) and the drop chances
/// (DropTables). Items are opened with the bank's own ItemOpeningComponent.OpenItem, the call the game's Open
/// button makes. Settings per character: mods\MeowOpen\settings.json.
/// </summary>
public class MeowOpen : AutoItems<OpenSettings>, IMod
{
    protected override string Id => "meowopen";
    protected override string Title => "Meow Open";
    protected override string Hint => "Opens chests and other openables.";
    protected override string SwitchLabel => "Auto open";
    protected override Key WindowKey => Key.F10;
    protected override int Columns => 10;

    const int MaxShown = 5;   // rarest items listed in a notification
    const string BankFull = "full";

    readonly Once _once = new();   // problems already reported (bank full)
    // opened during the offline catch-up: one notice per item for all of it, when it ends
    readonly Dictionary<Item, (long qty, Dictionary<Item, long> gained)> _offlineOpened = new(ReferenceEqualityComparer.Instance);

    protected override List<Item> LoadItems(Game game) =>
        game.Data.GetDataRegistryOutput<Item>().GetAllObjects()
            .Where(i => i.Capabilities.TryGet<OpenableCapability>(out _))
            .OrderBy(i => i.SellsFor.Quantity)   // cheapest first
            .ToList();

    protected override void OnSettingsLoaded()
    {
        if (Options.KeepOne is bool keepOne) { Options.KeepAtLeast = keepOne ? 1 : 0; Options.KeepOne = null; }
    }

    protected override void OnClosed()
    {
        _once.Clear();
        _offlineOpened.Clear();
    }

    protected override void OnStacksChanged()
    {
        if (!GameBank.IsFull && _once.Resolved(BankFull)) QueueSelected();   // room again: open what waited
    }

    protected override void ReportOffline()
    {
        var opened = _offlineOpened.ToList();
        _offlineOpened.Clear();
        foreach (var (item, (qty, gained)) in opened)
            Notify(item, qty, gained.Select(g => (g.Key, g.Value)).ToList());
    }

    // ================= core: open items =================
    protected override void Process(List<Item> items)
    {
        foreach (Item item in items) OpenItem(item);
    }

    void OpenItem(Item item)
    {
        if (GameBank.Entity is not { } bank || !Allowed(item)) return;
        if (GameBank.IsFull)
        {
            if (_once.First(BankFull) && Options.ShowNotifications && Game != null)
                RecentEvents.Notice(Game, Title, $"Bank full: can't open {ItemText.Name(item, 2)}.", item.Icon, Ctx.Log);
            return;
        }

        int qty = Spare(item);
        if (qty <= 0) return;

        try
        {
            // the game reports what it opened and what dropped (ItemOpenedEventArgs: Count, Drops)
            var result = bank.ItemOpening.OpenItem(item, qty);
            var gained = result.Drops
                .Where(d => !ReferenceEquals(d.Item, item))
                .GroupBy(d => d.Item)
                .Select(g => (item: g.Key, qty: (long)g.Sum(d => (long)d.Quantity)))
                .ToList();
            long count = result.Count > 0 ? result.Count : qty;
            if (Offline) AddOffline(item, count, gained);
            else Notify(item, count, gained);
        }
        catch (Exception ex)
        {
            Ctx.Log($"Could not open {item.Id}: {ex.Message}");
        }
    }

    void AddOffline(Item item, long qty, List<(Item item, long qty)> gained)
    {
        if (!_offlineOpened.TryGetValue(item, out var total)) total = (0, new Dictionary<Item, long>(ReferenceEqualityComparer.Instance));
        foreach (var (g, q) in gained) total.gained[g] = total.gained.GetValueOrDefault(g) + q;
        _offlineOpened[item] = (total.qty + qty, total.gained);
    }

    // ================= notifications =================
    void Notify(Item item, long qty, List<(Item item, long qty)> gained)
    {
        if (!Options.ShowNotifications) return;

        // rarest first by the chest's own drop chances (DropTables), then fewest, then most valuable
        var ordered = ItemText.RarestFirst(gained, reward => DropTables.ShareOf(item, reward));
        var top = ordered.Take(MaxShown).ToList();
        int more = ordered.Count - top.Count;

        string head = $"{ItemText.Count(item, qty)} opened";

        // the game's Recent Events list: "5x Bird Nest opened" and the rarest finds with their icons
        if (Game != null && RecentEvents.Post(Game, Title, $"{RecentEvents.Count(item, qty)} opened", item.Icon, top, more, Ctx.Log)) return;
        Ui.Toast(head + (top.Count > 0 ? " and found:" : ""), item.Icon, top, more);   // fallback
    }

    // A tile's tooltip: the item, how many are in the bank, and how many different things it can give.
    protected override string TileTooltip(Item item)
    {
        string text = ItemText.Tooltip(item);
        int rewards = DropTables.GetShares(item).Count;
        if (rewards > 0) text += $"\nCan give {rewards} different item" + (rewards == 1 ? "" : "s");
        if (GameBank.IsLocked(item)) text += "\nLocked: not opened";
        return text;
    }
}
