using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.CombatFood;     // FoodCapability
using GamesByMalcs.Melvor2.Components.Equipment;      // EquipmentCapability, WeaponCapability
using GamesByMalcs.Melvor2.Components.ItemBurying;    // BuryCapability
using GamesByMalcs.Melvor2.Components.ItemSales;      // ItemSaleComponent, ItemSoldEventArgs
using GamesByMalcs.Melvor2.Components.Toolbelt;       // ToolbeltCapability
using GamesByMalcs.Melvor2.Data.Currencies;           // Currency
using GamesByMalcs.Melvor2.Data.Items;                // Item and its capabilities
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowSell;

/// <summary>
/// Meow Sell: selected items are sold automatically as they reach the bank, keeping a set number of each.
/// Lives in the MeowCore menu (needs mods\MeowCore).
///
/// Selling goes through the bank's own ItemSaleComponent.SellItem with the stats from GetItemStats, exactly what
/// the game's Sell button calls (SellItemOptions.SellButtonFireActionHandler), so prices, modifiers, statistics
/// and events are the game's own. Like that button, nothing is sold from a locked stack, and never more than the
/// bank holds. Selling waits while the Meow Sell window is open.
/// </summary>
public class MeowSell : IMod
{
    // ---------- settings (per character: mods\MeowSell\settings.json) ----------
    public sealed class Settings
    {
        public bool Enabled { get; set; } = false;         // selling can't be undone: off until the player turns it on
        public bool ShowNotifications { get; set; } = true;
        public int KeepAtLeast { get; set; } = 1;          // never sell the last N of an item
        public List<string> Items { get; set; } = new();  // item ids selected for auto sell
    }

    const string Title = "Meow Sell";
    const int GridColumns = 10, GridRows = 6;
    const int MaxShown = 5;   // items listed in one notification

    ModContext _ctx = null!;
    CharacterSettings<Settings> _store = null!;
    Settings _settings = new();
    Game? _game;

    readonly HashSet<Item> _pending = new(ReferenceEqualityComparer.Instance);
    HashSet<string> _selected = new();
    bool _offline;   // selling during the offline catch-up: one notice for all of it, when it ends
    readonly List<(Item item, long qty, Currency? currency, long amount)> _offlineSold = new();
    bool _gridDirty;

    // every item a player could sell from the bank, in the bank's default order, and what the filters read
    List<Item> _items = new();
    readonly Dictionary<Item, ItemInfo> _info = new(ReferenceEqualityComparer.Instance);
    Texture2D? _coinIcon;

    sealed record ItemInfo(string SearchText, string[] Types, string[] Categories);

    // ui
    IWin? _win;
    ItemGrid? _grid;
    Game? _gridGame;
    LineEdit? _search;
    Label? _shown;
    SpinBox? _keep;
    readonly CheckBoxes _checks = new();
    readonly List<(OptionButton button, FilterDef def)> _filters = new();


    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        _store = new CharacterSettings<Settings>(ctx.Directory);
        ctx.Frame += OnFrame;

        GameSession.Opened += OnCharacterOpened;
        GameSession.Closed += OnCharacterClosed;
        GameBank.ItemGained += item => { if (IsSelected(item)) _pending.Add(item); };
        GameBank.LockChanged += stack =>
        {
            _gridDirty = true;
            if (!stack.IsLocked && !stack.IsPlaceholder && IsSelected(stack.Item)) _pending.Add(stack.Item);
        };
        GameBank.StacksChanged += () => _gridDirty = true;
        GameBank.OfflineGained += OfflineGained;
        GameSession.OfflineEnded += _ => OfflineEnded();

        MeowcoreApi.RegisterFeature("meowsell", Title, "Sells chosen items as they reach the bank.",
            icon: () => _coinIcon,
            open: ShowWindow,
            enabled: () => _settings.Enabled);   // the menu entry is green while auto sell is on, grey while off
        MeowcoreApi.AddKey(ctx, Title, ShowWindow, Key.F3);   // F3 opens and closes the window (changeable in F1)
    }

    // ================= frame loop =================
    // Runs every frame, but only acts on flags the game's events set; otherwise it returns straight away.
    void OnFrame()
    {
        if (_game == null || GameAccess.IsComputingOffline) return;   // only acts on what the bank's events flagged
        if (_pending.Count > 0 && !Paused) DrainPending();
        if (_gridDirty && _win is { Valid: true, Visible: true }) RefreshGrid();
    }

    // Selling waits while the window is open (the player is still choosing).
    bool Paused => _win is { Valid: true, Visible: true };

    void OnCharacterOpened(Game game)
    {
        _game = game;
        _pending.Clear();
        _settings = _store.Load(game);
        if (_settings.KeepAtLeast < 0) _settings.KeepAtLeast = 0;
        SelectionChanged();
        LoadItems(game);
        QueueSelected();   // sell what is already waiting in the bank
    }

    void OnCharacterClosed(Game game)
    {
        if (_win is { Valid: true, Visible: true }) _win.Close();
        _game = null;
        _items = new();
        _info.Clear();
        _pending.Clear();
        _offline = false;
        _offlineSold.Clear();
        _gridDirty = false;
        _gridGame = null;
    }

    // During the offline catch-up, a few times (MeowCore's chunks): sell what came in since the last time.
    void OfflineGained(IReadOnlyCollection<Item> items)
    {
        if (_game == null) return;
        _offline = true;
        foreach (Item item in items) if (IsSelected(item)) _pending.Add(item);
        DrainPending();
    }

    // The catch-up ended: one notice for everything sold during it.
    void OfflineEnded()
    {
        if (!_offline) return;
        _offline = false;
        var sold = _offlineSold.GroupBy(s => s.item)
            .Select(g => (g.Key, g.Sum(s => s.qty), g.Select(s => s.currency).FirstOrDefault(c => c != null), g.Sum(s => s.amount)))
            .ToList();
        _offlineSold.Clear();
        if (sold.Count > 0) Notify(sold);
    }

    // Every item the bank's Sell panel would offer: all real items (placeholders left out), in the bank's
    // default sort order.
    void LoadItems(Game game)
    {
        IReadOnlyDictionary<Item, int>? order = GameBank.Entity?.Inventory.DefaultSortOrder;
        _items = game.Data.GetDataRegistryOutput<Item>().GetAllObjects()
            .Where(i => !ReferenceEquals(i, Item.Placeholder) && !i.Capabilities.TryGet<PlaceholderItemCapability>(out _))
            .OrderBy(i => order != null && order.TryGetValue(i, out int n) ? n : int.MaxValue)
            .ThenBy(i => i.Id)
            .ToList();

        _info.Clear();
        foreach (Item item in _items)
        {
            string[] types = TypesOf(item);
            string[] cats = item.BankTags.Select(t => t.BankTag?.DisplayName?.Text ?? "").Where(t => t.Length > 0).Distinct().ToArray();
            if (cats.Length == 0) cats = new[] { "Other" };
            string search = string.Join("\n", new[] { item.DisplayName.Singular, item.Description?.Text ?? "" }.Concat(types).Concat(cats)).ToLowerInvariant();
            _info[item] = new ItemInfo(search, types, cats);
        }

        // the menu card's icon: the coin most items sell for
        _coinIcon = _items.Select(i => i.SellsFor?.Currency).Where(c => c?.Icon != null)
            .GroupBy(c => c!).OrderByDescending(g => g.Count()).Select(g => g.Key.Icon).FirstOrDefault();
    }

    static string[] TypesOf(Item item)
    {
        var caps = item.Capabilities;
        var t = new List<string>();
        if (caps.TryGet<OpenableCapability>(out _)) t.Add("Openable");
        if (caps.TryGet<WeaponCapability>(out _)) t.Add("Weapon");
        else if (caps.TryGet<EquipmentCapability>(out _)) t.Add("Equipment");
        if (caps.TryGet<ToolbeltCapability>(out _)) t.Add("Tool");
        if (caps.TryGet<FoodCapability>(out _)) t.Add("Food");
        if (caps.TryGet<BuryCapability>(out _)) t.Add("Buryable");
        if (caps.TryGet<CompostCapability>(out _)) t.Add("Compost");
        if (caps.TryGet<FishingBaitCapability>(out _)) t.Add("Fishing bait");
        if (caps.TryGet<HuntingTrapCapability>(out _)) t.Add("Hunting trap");
        if (t.Count == 0) t.Add("Other");
        return t.ToArray();
    }

    // ================= core: sell items =================
    void DrainPending()
    {
        var items = _pending.ToList();
        _pending.Clear();
        var sold = new List<(Item item, long qty, Currency? currency, long amount)>();
        foreach (Item item in items)
            if (SellItem(item) is { } s) sold.Add(s);
        if (sold.Count == 0) return;
        if (_offline) _offlineSold.AddRange(sold);
        else Notify(sold);
    }

    (Item item, long qty, Currency? currency, long amount)? SellItem(Item item)
    {
        if (GameBank.Entity is not { } bank || !_settings.Enabled || !IsSelected(item)) return null;
        if (GameBank.IsLocked(item)) return null;   // the game's Sell button is disabled for locked stacks too

        int qty = GameBank.Quantity(item) - _settings.KeepAtLeast;
        if (qty <= 0) return null;

        ItemSaleComponent sales = bank.ItemSales;
        ItemSaleComponentStats? stats = null;
        Currency? currency = item.SellsFor?.Currency;
        long amount = 0;
        int count = qty;
        EventHandler<ItemSoldEventArgs> onSold = (_, e) =>
        {
            if (!ReferenceEquals(e.Item, item)) return;
            count = e.Quantity;
            currency = e.CurrencyGain?.Currency ?? currency;
            amount = e.CurrencyGain?.Quantity ?? 0;
        };
        try
        {
            // the same two calls as the game's Sell button: the item's sale stats, then SellItem
            stats = sales.GetItemStats(item);
            sales.ItemSold += onSold;
            sales.SellItem(item, stats, qty);
            return (item, count, currency, amount);
        }
        catch (Exception ex)
        {
            _ctx.Log($"Could not sell {item.Id}: {ex.Message}");
            return null;
        }
        finally
        {
            sales.ItemSold -= onSold;
            stats?.Destroy();   // the Sell panel destroys its stats when done with them too
        }
    }

    bool IsSelected(Item item) => _selected.Contains(item.Id);

    void SelectionChanged() => _selected = new HashSet<string>(_settings.Items);

    void QueueSelected()
    {
        foreach (Item item in _items) if (IsSelected(item)) _pending.Add(item);
    }

    void SaveSettings()
    {
        if (_game != null) _store.Save(_game, _settings);
    }

    // Switch one item on or off (a tile, or the bank panel's button). A locked item can't be added, as the game
    // won't sell it either; one already on the list can still be taken off.
    void SetSelected(Item item, bool on)
    {
        if (on && GameBank.IsLocked(item))
        {
            _grid?.Refresh();   // put the tile back to off
            return;
        }
        if (on)
        {
            if (!_settings.Items.Contains(item.Id)) _settings.Items.Add(item.Id);
            SelectionChanged();
            _pending.Add(item);   // sold once the window is closed (right away from the bank panel)
        }
        else
        {
            _settings.Items.Remove(item.Id);
            SelectionChanged();
        }
        _gridDirty = true;
    }

    // ================= notifications =================
    void Notify(List<(Item item, long qty, Currency? currency, long amount)> sold)
    {
        if (!_settings.ShowNotifications || _game == null) return;

        // what was earned, per currency: "[coin] 1,234 GP, [icon] 5 SC"
        var earned = sold.Where(s => s.currency != null)
            .GroupBy(s => s.currency!)
            .Select(g => (currency: g.Key, amount: g.Sum(s => s.amount)))
            .OrderByDescending(e => e.currency.DisplayPriority)
            .ToList();
        string money = string.Join(", ", earned.Select(e =>
            $"{RecentEvents.Icon(e.currency.Icon)}[b]{e.amount:N0}[/b]\u00A0{RecentEvents.Escape(e.currency.DisplayNameShort?.Text ?? "")}".TrimEnd()));
        string plainMoney = string.Join(", ", earned.Select(e => $"{e.amount:N0} {e.currency.DisplayNameShort?.Text}".TrimEnd()));

        string head, plain;
        Texture2D? icon;
        List<(Item item, long qty)> list = new();
        int more = 0;
        if (sold.Count == 1)
        {
            var s = sold[0];
            head = $"Sold {RecentEvents.Count(s.item, s.qty)}" + (money.Length > 0 ? $" for {money}" : "");
            plain = $"Sold {ItemText.Count(s.item, s.qty)}" + (plainMoney.Length > 0 ? $" for {plainMoney}" : "");
            icon = s.item.Icon;
        }
        else
        {
            head = $"Sold {sold.Count} items" + (money.Length > 0 ? $" for {money}" : "");
            plain = $"Sold {sold.Count} items" + (plainMoney.Length > 0 ? $" for {plainMoney}" : "");
            icon = earned.FirstOrDefault().currency?.Icon ?? _coinIcon;
            var ordered = sold.OrderByDescending(s => s.amount).Select(s => (s.item, s.qty)).ToList();
            list = ordered.Take(MaxShown).ToList();
            more = ordered.Count - list.Count;
        }

        if (RecentEvents.Post(_game, Title, head, icon, list, more, _ctx.Log)) return;
        Ui.Toast(plain, icon, list, more);   // fallback
    }

    // ================= the Meow Sell window =================
    void ShowWindow()
    {
        if (_game == null) return;
        if (_win is not { Valid: true }) BuildWindow();
        _checks.Refresh();
        if (_keep != null && GodotObject.IsInstanceValid(_keep)) _keep.SetValueNoSignal(_settings.KeepAtLeast);
        RefreshGrid();
        MeowcoreApi.CloseMenu();
        _win!.Open();
    }

    // Closing: save, then sell whatever is selected (selling waited while the window was open).
    void OnWindowClosed()
    {
        SaveSettings();
        QueueSelected();
    }

    void BuildWindow()
    {
        IWin win = Ui.MakeWindow(Title, 0, OnWindowClosed);
        win.SetIcon(_coinIcon);
        _win = win;
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 10);

        // 1) settings: the two switches on the left, how many of each item to keep on the right
        _checks.Clear();
        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        body.AddChild(top);
        top.AddChild(_checks.Add("Auto sell", () => _settings.Enabled, SetEnabled));
        top.AddChild(_checks.Add("Show notifications", () => _settings.ShowNotifications, v => { _settings.ShowNotifications = v; SaveSettings(); }));
        top.AddChild(Ui.Spacer());
        (Control keepRow, _keep) = Ui.KeepAtLeast(_settings.KeepAtLeast, v => { _settings.KeepAtLeast = v; SaveSettings(); });
        top.AddChild(keepRow);

        // 2) search across the full width, with clear and reset-everything on the right
        var searchRow = new HBoxContainer();
        searchRow.AddThemeConstantOverride("separation", 6);
        body.AddChild(searchRow);
        _search = new LineEdit { PlaceholderText = "Search items...", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _search.TextChanged += _ => ApplyFilters();
        searchRow.AddChild(_search);
        searchRow.AddChild(Ui.Btn("X", () => { _search.Text = ""; ApplyFilters(); }));
        searchRow.AddChild(Ui.ResetBtn(ResetFilters));   // the filters back to their defaults

        // 3) the six filters in an even 3 x 2 grid, each showing its current choice ("Type: Food")
        _filters.Clear();
        var filterGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        filterGrid.AddThemeConstantOverride("h_separation", 6);
        filterGrid.AddThemeConstantOverride("v_separation", 6);
        body.AddChild(filterGrid);
        foreach (FilterDef def in Filters())
        {
            var ob = new OptionButton { FitToLongestItem = false, ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(150, 0) };
            foreach (string option in def.Options) ob.AddItem(option == All ? $"{def.Name}: All" : $"{def.Name}: {option}");
            ob.Selected = def.Default;
            ob.ItemSelected += _ => ApplyFilters();
            filterGrid.AddChild(ob);
            _filters.Add((ob, def));
        }

        // 4) the tiles, in a scroll area (there are many items)
        _grid = new ItemGrid(GridColumns, IsSelected, SetSelected, tooltip: TileTooltip);
        _gridGame = null;
        body.AddChild(_grid.Scrolled(GridRows));

        // 5) footer: how many items show on the left, the rules on the right
        var footer = new HBoxContainer();
        body.AddChild(footer);
        _shown = Ui.Dim("");
        _shown.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        footer.AddChild(_shown);
        footer.AddChild(Ui.Dim("Locked items are skipped. Selling waits until this window is closed."));
    }

    // A tile's tooltip: the item, how many are in the bank, and what they sell for.
    static string TileTooltip(Item item)
    {
        int qty = GameBank.Quantity(item);
        string text = ItemText.Tooltip(item);
        if (item.SellsFor is { Quantity: > 0 } price)
        {
            string unit = price.Currency?.DisplayNameShort?.Text ?? "";
            text += $"\nSells for {price.Quantity:N0} {unit}".TrimEnd();
            if (qty > 1) text += $" each ({(long)price.Quantity * qty:N0} {unit})".TrimEnd();
        }
        if (GameBank.IsLocked(item)) text += "\nLocked: not sold";
        return text;
    }

    void SetEnabled(bool on)
    {
        _settings.Enabled = on;
        SaveSettings();
        if (_grid != null) _grid.Dimmed = !on;
        if (on) QueueSelected();
    }

    void RefreshGrid()
    {
        _gridDirty = false;
        if (_grid == null || _game == null) return;
        if (!ReferenceEquals(_gridGame, _game))
        {
            _gridGame = _game;
            _grid.SetItems(_items);
            ApplyFilters();
        }
        else ApplyFilters();
        _grid.Dimmed = !_settings.Enabled;
    }

    // ================= search and filters =================
    const string All = "\u0001all";

    sealed record FilterDef(string Name, string[] Options, Func<Item, int, FilterContext, bool> Match, int Default = 0);

    sealed class FilterContext
    {
        public HashSet<Item> Locked = new(ReferenceEqualityComparer.Instance);
    }

    static readonly (long min, long max, string label)[] PriceRanges =
    {
        (0, 0, "0"), (1, 999, "1 - 999"), (1_000, 9_999, "1,000 - 9,999"), (10_000, 99_999, "10,000 - 99,999"),
        (100_000, 999_999, "100,000 - 999,999"), (1_000_000, long.MaxValue, "1,000,000+"),
    };

    IEnumerable<FilterDef> Filters()
    {
        yield return new FilterDef("Price", new[] { All }.Concat(PriceRanges.Select(r => r.label)).ToArray(), (item, i, _) =>
        {
            var (min, max, _) = PriceRanges[i - 1];
            long price = item.SellsFor?.Quantity ?? 0;
            return price >= min && price <= max;
        });

        string[] types = _info.Values.SelectMany(v => v.Types).Distinct().OrderBy(t => t == "Other").ThenBy(t => t).ToArray();
        yield return new FilterDef("Type", new[] { All }.Concat(types).ToArray(), (item, i, _) => _info[item].Types.Contains(types[i - 1]));

        string[] cats = _info.Values.SelectMany(v => v.Categories).Distinct().OrderBy(c => c == "Other").ThenBy(c => c).ToArray();
        yield return new FilterDef("Category", new[] { All }.Concat(cats).ToArray(), (item, i, _) => _info[item].Categories.Contains(cats[i - 1]));

        yield return new FilterDef("Bank", new[] { All, "In bank", "Not in bank" }, (item, i, _) => (GameBank.Quantity(item) > 0) == (i == 1), Default: 1);   // what you have
        yield return new FilterDef("Locked", new[] { All, "Locked", "Not locked" }, (item, i, ctx) => ctx.Locked.Contains(item) == (i == 1), Default: 2);   // what can be sold
        yield return new FilterDef("Selected", new[] { All, "Selected", "Not selected" }, (item, i, _) => IsSelected(item) == (i == 1));
    }

    // The search and the drop-downs as one test.
    Func<Item, bool> CurrentFilter()
    {
        string query = _search != null && GodotObject.IsInstanceValid(_search) ? _search.Text.Trim().ToLowerInvariant() : "";
        var active = _filters.Where(f => GodotObject.IsInstanceValid(f.button) && f.button.Selected > 0)
                             .Select(f => (f.def, index: f.button.Selected)).ToList();
        var ctx = new FilterContext();
        if (active.Any(a => a.def.Name == "Locked")) ctx.Locked = GameBank.LockedItems();

        return item =>
        {
            if (query.Length > 0 && (!_info.TryGetValue(item, out var info) || !info.SearchText.Contains(query))) return false;
            foreach (var (def, index) in active) if (!def.Match(item, index, ctx)) return false;
            return true;
        };
    }

    void ApplyFilters()
    {
        if (_grid == null) return;
        _grid.Filter(CurrentFilter());
        if (_shown != null && GodotObject.IsInstanceValid(_shown))
            _shown.Text = _grid.ShownCount == _items.Count ? $"{_items.Count:N0} items" : $"Showing {_grid.ShownCount:N0} of {_items.Count:N0}";
    }

    void ResetFilters()
    {
        if (_search != null && GodotObject.IsInstanceValid(_search)) _search.Text = "";
        foreach (var (button, _) in _filters) if (GodotObject.IsInstanceValid(button)) button.Selected = 0;
        ApplyFilters();
    }
}
