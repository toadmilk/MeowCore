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
/// MeowCore menu (needs mods\MeowCore). Items are buried with the bank's own ItemBuryingComponent.BuryItem,
/// the call the game's Bury button makes, with the same stats it uses.
/// </summary>
public class MeowBury : IMod
{
    // ---------- settings (per character: mods\MeowBury\settings.json) ----------
    public sealed class Settings
    {
        public bool Enabled { get; set; } = false;         // master switch: off = nothing is buried
        public int KeepAtLeast { get; set; } = 1;          // never bury the last N of an item
        public bool ShowNotifications { get; set; } = true;
        public List<string> Items { get; set; } = new();  // item ids selected for auto bury
    }

    const string Title = "Meow Bury";
    const int GridColumns = 8;

    ModContext _ctx = null!;
    CharacterSettings<Settings> _store = null!;
    Settings _settings = new();
    Game? _game;

    // items the bank's events flagged (deduplicated), buried in one pass on the next frame; all on the main thread
    readonly HashSet<Item> _pending = new(ReferenceEqualityComparer.Instance);
    bool _gridDirty;
    bool _offline;   // burying during the offline catch-up: one notice per item for all of it, when it ends
    readonly Dictionary<Item, (long qty, Currency? currency, long points)> _offlineBuried = new(ReferenceEqualityComparer.Instance);

    HashSet<string> _selected = new();   // _settings.Items as a set, for quick lookups
    List<Item> _buryables = new();       // the buryable items of the open character

    // ui
    IWin? _win;
    ItemGrid? _grid;
    Game? _gridGame;   // the character the grid's tiles were built for
    SpinBox? _keep;
    readonly CheckBoxes _checks = new();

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
            _gridDirty = true;   // redraw the lock badges
            if (!stack.IsLocked && !stack.IsPlaceholder && IsSelected(stack.Item)) _pending.Add(stack.Item);
        };
        GameBank.StacksChanged += () => _gridDirty = true;
        GameBank.OfflineGained += OfflineGained;
        GameSession.OfflineEnded += _ => OfflineEnded();

        MeowcoreApi.RegisterFeature("meowbury", Title, "Buries bones and the like as they reach the bank.",
            icon: FirstIcon,
            open: ShowWindow,
            enabled: () => _settings.Enabled);   // green while auto bury is on, grey while off
        MeowcoreApi.AddKey(ctx, Title, ShowWindow, Key.F8);   // F8 opens and closes the window (changeable in F1)
    }

    // ================= frame loop =================
    // Runs every frame, but only acts on flags the game's events set; otherwise it returns straight away.
    void OnFrame()
    {
        if (_game == null || GameAccess.IsComputingOffline) return;   // flags kept until offline catch-up ends
        if (_pending.Count > 0) DrainPending();
        if (_gridDirty && _win is { Valid: true, Visible: true }) RebuildGrid();
    }

    void OnCharacterOpened(Game game)
    {
        _game = game;
        _pending.Clear();
        _settings = _store.Load(game);
        if (_settings.KeepAtLeast < 0) _settings.KeepAtLeast = 0;
        SelectionChanged();
        _buryables = game.Data.GetDataRegistryOutput<Item>().GetAllObjects()
            .Where(i => i.Capabilities.TryGet<BuryCapability>(out _))
            .OrderBy(i => i.Capabilities.TryGet<BuryCapability>(out var c) ? c.CurrencyGain.Quantity : 0)   // fewest points first
            .ToList();
        QueueSelected();   // bury what is already waiting in the bank
    }

    void OnCharacterClosed(Game game)
    {
        if (_win is { Valid: true, Visible: true }) _win.Close();   // saves under the character it belongs to
        _game = null;
        _buryables = new();
        _pending.Clear();
        _offline = false;
        _offlineBuried.Clear();
        _gridDirty = false;
        _gridGame = null;
    }

    // During the offline catch-up, a few times (MeowCore's chunks): bury what came in since the last time.
    void OfflineGained(IReadOnlyCollection<Item> items)
    {
        if (_game == null) return;
        _offline = true;
        foreach (Item item in items) if (IsSelected(item)) _pending.Add(item);
        DrainPending();
    }

    // The catch-up ended: one notice per item for everything buried during it.
    void OfflineEnded()
    {
        if (!_offline) return;
        _offline = false;
        var buried = _offlineBuried.ToList();
        _offlineBuried.Clear();
        foreach (var (item, (qty, currency, points)) in buried) Notify(item, qty, currency, points);
    }

    // ================= core: bury items =================
    void DrainPending()
    {
        var items = _pending.ToList();
        _pending.Clear();
        foreach (Item item in items) ProcessItem(item);
    }

    void ProcessItem(Item item)
    {
        if (GameBank.Entity is not { } bank || !_settings.Enabled || !IsSelected(item)) return;
        if (GameBank.IsLocked(item)) return;   // locked stacks are never buried

        long qty = GameBank.Quantity(item) - _settings.KeepAtLeast;
        if (qty <= 0) return;

        ItemBuryingComponent burying = bank.ItemBurying;
        ItemBuryingStats stats = burying.GetItemStats(item);   // the stats the Bury button uses
        CurrencyQuantity? gained = null;
        int buried = 0;
        void OnBuried(object? _, ItemBuriedEventArgs e) { buried += e.Quantity; gained = e.CurrencyGained; }
        burying.ItemBuried += OnBuried;
        try
        {
            burying.BuryItem(item, stats, (int)Math.Min(qty, int.MaxValue));
        }
        catch (Exception ex)
        {
            _ctx.Log($"Could not bury {item.Id}: {ex.Message}");
        }
        finally
        {
            burying.ItemBuried -= OnBuried;
            stats.Destroy();
        }
        if (buried <= 0) return;
        Currency? currency = gained?.Currency;
        long points = gained?.Quantity ?? 0;
        if (!_offline) { Notify(item, buried, currency, points); return; }
        var total = _offlineBuried.GetValueOrDefault(item);
        _offlineBuried[item] = (total.qty + buried, total.currency ?? currency, total.points + points);
    }

    bool IsSelected(Item item) => _selected.Contains(item.Id);

    // Call after any change to _settings.Items: refreshes the set IsSelected reads.
    void SelectionChanged() => _selected = new HashSet<string>(_settings.Items);

    // Queue every selected item for a look (after loading, closing the window, turning auto bury back on).
    void QueueSelected()
    {
        foreach (Item item in _buryables) if (IsSelected(item)) _pending.Add(item);
    }

    Texture2D? FirstIcon() => _buryables.Select(i => i.Icon).FirstOrDefault(t => t != null);

    void SaveSettings()
    {
        if (_game != null) _store.Save(_game, _settings);
    }

    // ================= notifications =================
    // "Buried 12x Bones for [icon] 12 PP"
    void Notify(Item item, long qty, Currency? currency, long points)
    {
        if (!_settings.ShowNotifications || _game == null) return;
        string head = $"Buried {RecentEvents.Count(item, qty)}";
        string plain = $"Buried {ItemText.Count(item, qty)}";
        if (currency != null && points > 0)
        {
            string name = currency.DisplayNameShort?.Text ?? "";
            head += $" for {RecentEvents.Icon(currency.Icon)}[b]{points:N0}[/b] {RecentEvents.Escape(name)}".TrimEnd();
            plain += $" for {points:N0} {name}".TrimEnd();
        }
        if (RecentEvents.Post(_game, Title, head, item.Icon, log: _ctx.Log)) return;
        Ui.Toast(plain, item.Icon);   // fallback
    }

    // ================= the Meow Bury window =================
    void ShowWindow()
    {
        if (_game == null) return;
        if (_win is not { Valid: true }) BuildWindow();
        _checks.Refresh();
        if (_keep != null && GodotObject.IsInstanceValid(_keep)) _keep.SetValueNoSignal(_settings.KeepAtLeast);
        RebuildGrid();
        MeowcoreApi.CloseMenu();
        _win!.Open();
    }

    // Closing (its close button, the top-bar button): save, and run a pass over everything selected.
    void OnWindowClosed()
    {
        SaveSettings();
        QueueSelected();
    }

    void BuildWindow()
    {
        IWin win = Ui.MakeWindow(Title, 0, OnWindowClosed);   // width follows the grid
        win.SetIcon(FirstIcon());
        _win = win;
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 10);

        // the two switches on the left, how many of each item to keep on the right
        _checks.Clear();
        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        body.AddChild(Ui.Indent(top, 8));
        top.AddChild(_checks.Add("Auto bury", () => _settings.Enabled, SetEnabled));
        top.AddChild(_checks.Add("Show notifications", () => _settings.ShowNotifications, v => { _settings.ShowNotifications = v; SaveSettings(); }));
        top.AddChild(Ui.Spacer());
        (Control keepRow, _keep) = Ui.KeepAtLeast(_settings.KeepAtLeast, v => { _settings.KeepAtLeast = v; SaveSettings(); });
        top.AddChild(keepRow);

        // the grid sits straight in the body: no scrolling, the window fits it
        _grid = new ItemGrid(GridColumns, IsSelected, OnTileToggled, tooltip: TileTooltip);
        _gridGame = null;
        body.AddChild(_grid.Root);

        var actions = new HBoxContainer();
        actions.AddThemeConstantOverride("separation", 6);
        body.AddChild(actions);
        actions.AddChild(Ui.Btn("Select all", () => SetAll(true)));
        actions.AddChild(Ui.Btn("Clear", () => SetAll(false)));
        Label note = Ui.Dim("Locked items are skipped.");
        note.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        note.HorizontalAlignment = HorizontalAlignment.Right;
        actions.AddChild(note);
    }

    // A tile's tooltip: the item and how many are in the bank, like Meow Open's tiles.
    static string TileTooltip(Item item)
    {
        string text = ItemText.Tooltip(item);
        if (GameBank.IsLocked(item)) text += "\nLocked: not buried";
        return text;
    }

    // The "Auto bury" switch. Off: nothing is buried and the grid is dimmed. On again: bury what is waiting.
    void SetEnabled(bool on)
    {
        _settings.Enabled = on;
        SaveSettings();
        UpdateDim();
        if (on) QueueSelected();
    }

    void UpdateDim()
    {
        if (_grid != null) _grid.Dimmed = !_settings.Enabled;
    }

    // Bring the tiles up to date (built once per character; after that only their state changes).
    void RebuildGrid()
    {
        _gridDirty = false;
        if (_grid == null || _game == null) return;
        if (!ReferenceEquals(_gridGame, _game))
        {
            _gridGame = _game;
            _grid.SetItems(_buryables);
        }
        else _grid.Refresh();
        UpdateDim();
    }

    // A locked item can't be ticked (the game won't bury it either); one already ticked can still be unticked.
    void OnTileToggled(Item item, bool on)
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
            _pending.Add(item);   // bury what is already in the bank right away
        }
        else
        {
            _settings.Items.Remove(item.Id);
            SelectionChanged();
        }
    }

    void SetAll(bool on)
    {
        if (_game == null) return;
        // "Select all" skips locked items (keeping any that were ticked before they were locked)
        HashSet<Item> locked = GameBank.LockedItems();
        _settings.Items = on ? _buryables.Where(i => !locked.Contains(i) || IsSelected(i)).Select(i => i.Id).ToList() : new List<string>();
        SelectionChanged();
        if (on) QueueSelected();
        RebuildGrid();
    }
}
