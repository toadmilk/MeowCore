using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.CombatFood;     // FoodCapability
using GamesByMalcs.Melvor2.Components.Equipment;      // EquipmentCapability, WeaponCapability
using GamesByMalcs.Melvor2.Components.ItemBurying;    // BuryCapability
using GamesByMalcs.Melvor2.Components.ItemSales;      // ItemSaleComponent, ItemSoldEventArgs
using GamesByMalcs.Melvor2.Components.Toolbelt;       // ToolbeltCapability
using GamesByMalcs.Melvor2.CustomControls;           // HoldForActionButton (the bank's "Hold to ..." buttons)
using GamesByMalcs.Melvor2.Data.Currencies;           // Currency
using GamesByMalcs.Melvor2.Data.Items;                // Item and its capabilities
using GamesByMalcs.Melvor2.Entities.Bank;             // SellItemOptions (the bank's Sell panel)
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
    int _frame;

    readonly HashSet<Item> _pending = new(ReferenceEqualityComparer.Instance);
    HashSet<string> _selected = new();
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
    readonly List<(BaseButton box, Func<bool> get)> _checks = new();
    readonly List<(OptionButton button, FilterDef def)> _filters = new();

    BankShortcut? _shortcut;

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

        _shortcut = new BankShortcut(this);

        MeowcoreApi.RegisterFeature("meowsell", Title, "Automatically sell selected items when they enter your bank.",
            icon: () => _coinIcon,
            open: ShowWindow,
            enabled: () => _settings.Enabled);   // the menu entry is green while auto sell is on, grey while off
    }

    // ================= frame loop =================
    void OnFrame()
    {
        if (_game == null) return;
        _frame++;
        if (_frame % 6 == 0) _shortcut?.Update();
        if (_frame % 30 == 0) _shortcut?.Attach();
        if (_frame % 6 != 0 || GameAccess.IsComputingOffline) return;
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
        _gridDirty = false;
        _gridGame = null;
        _shortcut?.Reset();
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
        if (sold.Count > 0) Notify(sold);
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
            $"{RecentEvents.Icon(e.currency.Icon)}[b]{e.amount:N0}[/b] {RecentEvents.Escape(e.currency.DisplayNameShort?.Text ?? "")}".TrimEnd()));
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
        foreach (var (box, get) in _checks) if (GodotObject.IsInstanceValid(box)) box.SetPressedNoSignal(get());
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
        _win = win;
        Button back = Ui.Btn("Back", MeowcoreApi.ShowMenu);
        win.Header.AddChild(back);
        win.Header.MoveChild(back, 0);
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 10);

        // 1) settings: the two switches on the left, how many of each item to keep on the right
        _checks.Clear();
        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        body.AddChild(top);
        top.AddChild(MakeCheck("Auto sell", () => _settings.Enabled, SetEnabled));
        top.AddChild(MakeCheck("Show notifications", () => _settings.ShowNotifications, v => { _settings.ShowNotifications = v; SaveSettings(); }));
        top.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore });
        var keepRow = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        keepRow.AddThemeConstantOverride("separation", Ui.IconGap);
        keepRow.AddChild(new Label { Text = "Keep at least", VerticalAlignment = VerticalAlignment.Center });
        _keep = Ui.Number(0, 1_000_000_000, _settings.KeepAtLeast);
        _keep.CustomMinimumSize = new Vector2(96, 0);
        _keep.ValueChanged += v => { _settings.KeepAtLeast = Math.Max(0, (int)v); SaveSettings(); };
        keepRow.AddChild(_keep);
        top.AddChild(keepRow);

        // 2) search across the full width, with clear and reset-everything on the right
        var searchRow = new HBoxContainer();
        searchRow.AddThemeConstantOverride("separation", 6);
        body.AddChild(searchRow);
        _search = new LineEdit { PlaceholderText = "Search items...", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _search.TextChanged += _ => ApplyFilters();
        searchRow.AddChild(_search);
        searchRow.AddChild(Ui.Btn("X", () => { _search.Text = ""; ApplyFilters(); }));
        searchRow.AddChild(Ui.Btn("Reset filters", ResetFilters));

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
            ob.Selected = 0;
            ob.ItemSelected += _ => ApplyFilters();
            filterGrid.AddChild(ob);
            _filters.Add((ob, def));
        }

        // 4) the tiles, in a scroll area (there are many items)
        _grid = new ItemGrid(GridColumns, IsSelected, SetSelected);
        _gridGame = null;
        body.AddChild(_grid.Scrolled(GridRows));

        // 5) footer: how many items show on the left, the rules on the right
        var footer = new HBoxContainer();
        body.AddChild(footer);
        _shown = Ui.Dim("");
        _shown.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        footer.AddChild(_shown);
        footer.AddChild(Ui.Dim("Locked items can't be added or sold. Selling waits until this window is closed."));
    }

    Control MakeCheck(string label, Func<bool> get, Action<bool> changed)
    {
        BaseButton box = Ui.Check(label, get(), changed);
        box.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _checks.Add((box, get));
        return box;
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

    sealed record FilterDef(string Name, string[] Options, Func<Item, int, FilterContext, bool> Match);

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

        yield return new FilterDef("Bank", new[] { All, "In bank", "Not in bank" }, (item, i, _) => (GameBank.Quantity(item) > 0) == (i == 1));
        yield return new FilterDef("Locked", new[] { All, "Locked", "Not locked" }, (item, i, ctx) => ctx.Locked.Contains(item) == (i == 1));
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

    // ================= bank shortcut =================
    /// <summary>
    /// An "Add to Meow Sell" / "Remove from Meow Sell" button inside the bank's own Sell Item box (SellItemOptions),
    /// as its last row, for the item selected in the bank. Being inside the box, it shows and hides with it. Like the
    /// box's Sell button it is disabled for a locked item (unless that item is already on the list: then it removes it).
    /// </summary>
    sealed class BankShortcut
    {
        const string NodeName = "MeowSellShortcut";
        readonly MeowSell _mod;
        Control? _panel;     // the game's SellItemOptions
        Button? _button;
        int _misses;
        bool _logged, _errorLogged;

        public BankShortcut(MeowSell mod) => _mod = mod;

        public void Reset()
        {
            if (_button != null && GodotObject.IsInstanceValid(_button)) _button.Visible = false;
        }

        // Every 30 frames: find the Sell panel (rarely, while it isn't there) and add the button once.
        public void Attach()
        {
            try
            {
                if (_button != null && GodotObject.IsInstanceValid(_button) && _button.IsInsideTree()) return;
                _button = null;
                if (_panel == null || !GodotObject.IsInstanceValid(_panel) || !_panel.IsInsideTree())
                {
                    _panel = null;
                    if (_misses++ % 4 != 0) return;
                    _panel = GameAccess.FindNode<SellItemOptions>(Ui.Tree.Root);
                    if (_panel == null) return;
                    _misses = 0;
                }
                // the earlier version put the button under the box: take that one away
                if (_panel.GetParent()?.GetNodeOrNull(NodeName) is Node old) { old.GetParent().RemoveChild(old); old.QueueFree(); }

                // the box's own column of rows (title, quantity, sell), else the box itself
                Node rows = FirstColumn(_panel, 0) ?? (Node)_panel;
                if (rows.GetNodeOrNull(NodeName) is Button existing) { _button = existing; _text = ""; return; }
                Button b = MakeHoldButton(_panel) ?? MakePlainButton();
                b.Name = NodeName;
                b.Visible = false;
                rows.AddChild(b);
                _button = b;
                _text = "";
                if (!_logged) { _logged = true; _mod._ctx.Log($"Bank shortcut added in {rows.GetPath()}"); }
            }
            catch (Exception ex)
            {
                if (!_errorLogged) { _errorLogged = true; _mod._ctx.Log($"Bank shortcut: could not add the button ({ex.GetBaseException().Message})."); }
                _panel = null;
                _button = null;
            }
        }

        string _text = "";   // the action the button shows now ("Add to Meow Sell" / "Remove from Meow Sell")

        // A copy of the box's own "Hold to Sell Items" button (the game's HoldForActionButton): same look, and
        // the same hold-to-confirm, which follows the game's own press-and-hold setting. Copied without its signal
        // connections, so holding it only does our action (FireAction).
        HoldForActionButton? MakeHoldButton(Node box)
        {
            try
            {
                if (FindHold(box, 0) is not { } template) return null;
                const int flags = (int)(Node.DuplicateFlags.Groups | Node.DuplicateFlags.Scripts | Node.DuplicateFlags.UseInstantiation);
                if (template.Duplicate(flags) is not HoldForActionButton copy) return null;
                copy.TooltipText = "";
                copy.Disabled = false;
                copy.Modulate = Colors.White;   // our own disabled look comes from Disabled (see Update)
                copy.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;   // right-aligned, like the Sell button
                copy.FireAction += (_, _) => Pressed();
                return copy;
            }
            catch (Exception ex)
            {
                _mod._ctx.Log($"Bank shortcut: could not copy the Sell button ({ex.GetBaseException().Message}); using a plain one.");
                return null;
            }
        }

        static HoldForActionButton? FindHold(Node n, int depth)
        {
            if (depth > 5) return null;
            foreach (Node c in n.GetChildren())
            {
                if (c is HoldForActionButton h && c.Name != NodeName) return h;
                if (FindHold(c, depth + 1) is { } deeper) return deeper;
            }
            return null;
        }

        // Fallback: a kit button (one press, no hold).
        Button MakePlainButton()
        {
            Button b = Ui.Btn("Add to Meow Sell", Pressed);
            Ui.UseKitTheme(b);
            b.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
            return b;
        }

        void ShowText(string action)
        {
            if (_button == null || action == _text) return;
            _text = action;
            if (_button is HoldForActionButton h)
            {
                h.HoldActionText = "Hold to " + action;
                h.PressActionText = action;
                h.Call("UpdateText");   // the game's own refresh of the shown text
            }
            else _button.Text = action;
        }

        // The first VBoxContainer inside the box (a few levels down at most).
        static VBoxContainer? FirstColumn(Node n, int depth)
        {
            if (depth > 3) return null;
            foreach (Node c in n.GetChildren())
                if (c is VBoxContainer v) return v;
            foreach (Node c in n.GetChildren())
                if (FirstColumn(c, depth + 1) is { } deeper) return deeper;
            return null;
        }

        // Every 6 frames: follow the selected item (the box itself shows and hides the button with it).
        public void Update()
        {
            if (_button == null || !GodotObject.IsInstanceValid(_button)) return;
            Item? item = SelectedItem();
            bool show = item != null;
            if (_button.Visible != show) _button.Visible = show;
            if (!show) return;
            bool selected = _mod.IsSelected(item!);
            ShowText(selected ? "Remove from Meow Sell" : "Add to Meow Sell");
            // like the game's Sell button: a locked item can't be added (one already added can still be removed)
            bool disabled = !selected && GameBank.IsLocked(item!);
            if (_button.Disabled != disabled) _button.Disabled = disabled;
        }

        static Item? SelectedItem()
        {
            var inv = GameBank.Entity?.Inventory;
            if (inv == null) return null;
            var stack = inv.GetFirstSelectedItemStack();
            return stack == null || stack.IsPlaceholder ? null : stack.Item;
        }

        void Pressed()
        {
            if (SelectedItem() is not { } item || _mod._game == null) return;
            bool add = !_mod.IsSelected(item);
            if (add && GameBank.IsLocked(item)) return;   // locked: can't be added
            _mod.SetSelected(item, add);
            _mod.SaveSettings();
            Update();
        }
    }
}
