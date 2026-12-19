using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.ItemBurying;   // BuryCapability, ItemBuryingComponent, ItemBuriedEventArgs
using GamesByMalcs.Melvor2.Data.Currencies;          // CurrencyQuantity
using GamesByMalcs.Melvor2.Data.Items;               // Item
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowBury;

/// <summary>
/// Meow Bury: selected buryable items (bones and the like) are buried automatically as they reach the bank
/// (and when their stack is unlocked), keeping the amount you set; locked stacks never are. Lives in the
/// MeowCore menu (needs mods\MeowCore), which also has the queue, settings and window (AutoItems).
/// Items are buried with the bank's own ItemBuryingComponent.BuryItem, the call the game's Bury button makes,
/// with the same stats it uses. Settings per character: mods\MeowBury\settings.json.
/// </summary>
public class MeowBury : AutoItems<AutoItemsSettings>, IMod
{
    protected override string Id => "meowbury";
    protected override string Title => "Meow Bury";
    protected override string Hint => "Buries bones and the like as they reach the bank.";
    protected override string SwitchLabel => "Auto bury";
    protected override Key WindowKey => Key.None;   // no key unless you pick one
    protected override int Columns => 8;

    // buried during the offline catch-up: one notice per item for all of it, when it ends
    readonly Dictionary<Item, (long qty, Currency? currency, long points)> _offlineBuried = new(ReferenceEqualityComparer.Instance);

    protected override List<Item> LoadItems(Game game) =>
        game.Data.GetDataRegistryOutput<Item>().GetAllObjects()
            .Where(i => i.Capabilities.TryGet<BuryCapability>(out _))
            .OrderBy(i => i.Capabilities.TryGet<BuryCapability>(out var c) ? c.CurrencyGain.Quantity : 0)   // fewest points first
            .ToList();

    protected override void OnClosed() => _offlineBuried.Clear();

    protected override void ReportOffline()
    {
        var buried = _offlineBuried.ToList();
        _offlineBuried.Clear();
        foreach (var (item, (qty, currency, points)) in buried) Notify(item, qty, currency, points);
    }

    // ================= core: bury items =================
    protected override void Process(List<Item> items)
    {
        foreach (Item item in items) Bury(item);
    }

    void Bury(Item item)
    {
        if (GameBank.Entity is not { } bank || !Allowed(item)) return;
        int qty = Spare(item);
        if (qty <= 0) return;

        ItemBuryingComponent burying = bank.ItemBurying;
        ItemBuryingStats stats = burying.GetItemStats(item);   // the stats the Bury button uses
        CurrencyQuantity? gained = null;
        int buried = 0;
        void OnBuried(object? _, ItemBuriedEventArgs e) { buried += e.Quantity; gained = e.CurrencyGained; }
        burying.ItemBuried += OnBuried;
        try
        {
            burying.BuryItem(item, stats, qty);
        }
        catch (Exception ex)
        {
            Ctx.Log($"Could not bury {item.Id}: {ex.Message}");
        }
        finally
        {
            burying.ItemBuried -= OnBuried;
            stats.Destroy();
        }
        if (buried <= 0) return;
        Currency? currency = gained?.Currency;
        long points = gained?.Quantity ?? 0;
        if (!Offline) { Notify(item, buried, currency, points); return; }
        var total = _offlineBuried.GetValueOrDefault(item);
        _offlineBuried[item] = (total.qty + buried, total.currency ?? currency, total.points + points);
    }

    // ================= notifications =================
    // "Buried 12x Bones for [icon] 12 PP"
    void Notify(Item item, long qty, Currency? currency, long points)
    {
        if (!Options.ShowNotifications || Game == null) return;
        string head = $"Buried {RecentEvents.Count(item, qty)}";
        string plain = $"Buried {ItemText.Count(item, qty)}";
        if (currency != null && points > 0)
        {
            string name = currency.DisplayNameShort?.Text ?? "";
            head += $" for {RecentEvents.Icon(currency.Icon)}[b]{points:N0}[/b] {RecentEvents.Escape(name)}".TrimEnd();
            plain += $" for {points:N0} {name}".TrimEnd();
        }
        if (RecentEvents.Post(Game, Title, head, item.Icon, log: Ctx.Log)) return;
        Ui.Toast(plain, item.Icon);   // fallback
    }

    // A tile's tooltip: the item and how many are in the bank, like Meow Open's tiles.
    protected override string TileTooltip(Item item)
    {
        string text = ItemText.Tooltip(item);
        if (GameBank.IsLocked(item)) text += "\nLocked: not buried";
        return text;
    }
}
