using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Inventories;   // IReadonlyItemStack
using GamesByMalcs.Melvor2.Data.Items;               // Item, OpenableCapability
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowOpen;

/// <summary>
/// Meow Open: selected openable items are opened automatically as they reach the bank
/// (and when their stack is unlocked); locked stacks never are. Lives in the MeowCore menu (needs mods\MeowCore).
/// The character lifecycle, the bank and its events, and item wording come from MeowCore
/// (GameSession, GameBank, MainThread, ItemText, DropTables), and the tile grid from MeowCore's ItemGrid.
/// Items are opened with the bank's own ItemOpeningComponent.OpenItem, the call the game's Open button makes.
/// </summary>
public class MeowOpen : IMod
{
    // ---------- settings (per character: mods\MeowOpen\settings.json) ----------
    public sealed class Settings
    {
        public bool Enabled { get; set; } = false;         // master switch: off = nothing is opened
        public int KeepAtLeast { get; set; } = 1;          // never open the last N of an item
        public bool? KeepOne { get; set; }                 // the old on/off setting: read once, then dropped
        public bool ShowNotifications { get; set; } = true;
        public List<string> Items { get; set; } = new();  // item ids selected for auto open (= "enabled")
    }

    const string Title = "Meow Open";
    const int GridColumns = 10;
    const int MaxShown = 5;   // rarest items listed in a notification

    ModContext _ctx = null!;
    CharacterSettings<Settings> _store = null!;
    Settings _settings = new();
    Game? _game;

    // items the bank's events flagged (deduplicated), opened in one pass on the next frame; all on the main thread
    readonly HashSet<Item> _pending = new(ReferenceEqualityComparer.Instance);
    readonly Once _once = new();   // problems already reported (bank full)
    bool _offline;   // opening during the offline catch-up: one notice per item for all of it, when it ends
    readonly Dictionary<Item, (long qty, Dictionary<Item, long> gained)> _offlineOpened = new(ReferenceEqualityComparer.Instance);
    const string BankFull = "full";
    bool _gridDirty;

    // the selected item ids as a set, for quick lookups; _settings.Items stays the saved list
    HashSet<string> _selected = new();

    // the openable items of the open character, cheapest first (the game's data doesn't change while playing)
    List<Item> _openables = new();

    // ui
    IWin? _win;
    ItemGrid? _grid;
    Game? _gridGame;   // the character the grid's tiles were built for
    readonly CheckBoxes _checks = new();
    SpinBox? _keep;

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        _store = new CharacterSettings<Settings>(ctx.Directory);   // the same settings.json as before the split
        ctx.Frame += OnFrame;

        // MeowCore tells us when a character opens or closes, and hands the bank's events over on the main thread
        GameSession.Opened += OnCharacterOpened;
        GameSession.Closed += OnCharacterClosed;
        GameBank.ItemGained += item => { if (IsSelected(item)) _pending.Add(item); };
        GameBank.LockChanged += stack =>
        {
            _gridDirty = true;   // redraw the lock badges
            // unlocking a selected item's stack opens it right away
            if (!stack.IsLocked && !stack.IsPlaceholder && IsSelected(stack.Item)) _pending.Add(stack.Item);
        };
        GameBank.StacksChanged += () =>
        {
            _gridDirty = true;
            if (!GameBank.IsFull && _once.Resolved(BankFull)) QueueSelected();   // room again: open what waited
        };
        GameBank.OfflineGained += OfflineGained;
        GameSession.OfflineEnded += _ => OfflineEnded();

        MeowcoreApi.RegisterFeature("meowopen", Title, "Opens chests and other openables.",
            icon: FirstOpenableIcon,
            open: ShowWindow,
            enabled: () => _settings.Enabled);   // the menu entry is green while auto open is on, grey while off
        MeowcoreApi.AddKey(ctx, Title, ShowWindow, Key.F7);   // F7 opens and closes the window (changeable in F1)
    }

    // ================= frame loop =================
    // Runs every frame, but only acts on flags the game's events set; otherwise it returns straight away.
    void OnFrame()
    {
        if (_game == null || GameAccess.IsComputingOffline) return;   // flags kept until offline catch-up ends
        if (_pending.Count > 0) DrainPending();
        if (_gridDirty && _win is { Valid: true, Visible: true }) RebuildGrid();   // a stack was (un)locked
    }

    void OnCharacterOpened(Game game)
    {
        _game = game;
        _pending.Clear();
        _settings = _store.Load(game);
        if (_settings.KeepOne is bool keepOne) { _settings.KeepAtLeast = keepOne ? 1 : 0; _settings.KeepOne = null; }
        if (_settings.KeepAtLeast < 0) _settings.KeepAtLeast = 0;
        SelectionChanged();
        _openables = game.Data.GetDataRegistryOutput<Item>().GetAllObjects()
            .Where(i => i.Capabilities.TryGet<OpenableCapability>(out _))
            .OrderBy(i => i.SellsFor.Quantity)   // same order as the original
            .ToList();
        QueueSelected();   // open what is already waiting in the bank
    }

    void OnCharacterClosed(Game game)
    {
        if (_win is { Valid: true, Visible: true }) _win.Close();   // saves under the character it belongs to
        _game = null;
        _openables = new();
        _pending.Clear();
        _once.Clear();
        _offline = false;
        _offlineOpened.Clear();
        _gridDirty = false;
        _gridGame = null;
    }

    // During the offline catch-up, a few times (MeowCore's chunks): open what came in since the last time.
    void OfflineGained(IReadOnlyCollection<Item> items)
    {
        if (_game == null) return;
        _offline = true;
        foreach (Item item in items) if (IsSelected(item)) _pending.Add(item);
        DrainPending();
    }

    // The catch-up ended: one notice per item for everything opened during it.
    void OfflineEnded()
    {
        if (!_offline) return;
        _offline = false;
        var opened = _offlineOpened.ToList();
        _offlineOpened.Clear();
        foreach (var (item, (qty, gained)) in opened)
            Notify(item, qty, gained.Select(g => (g.Key, g.Value)).ToList());
    }

    // ================= core: open items =================
    void DrainPending()
    {
        var items = _pending.ToList();
        _pending.Clear();
        foreach (Item item in items) ProcessItem(item);
    }

    void ProcessItem(Item item)
    {
        if (GameBank.Entity is not { } bank || !_settings.Enabled || !IsSelected(item)) return;
        if (GameBank.IsLocked(item)) return;      // locked stacks are never opened
        if (GameBank.IsFull)
        {
            if (_once.First(BankFull) && _settings.ShowNotifications && _game != null)
                RecentEvents.Notice(_game, Title, $"Bank full: can't open {ItemText.Name(item, 2)}.", item.Icon, _ctx.Log);
            return;
        }

        int qty = GameBank.Quantity(item) - _settings.KeepAtLeast;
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
            if (_offline) AddOffline(item, count, gained);
            else Notify(item, count, gained);
        }
        catch (Exception ex)
        {
            _ctx.Log($"Could not open {item.Id}: {ex.Message}");
        }
    }

    void AddOffline(Item item, long qty, List<(Item item, long qty)> gained)
    {
        if (!_offlineOpened.TryGetValue(item, out var total)) total = (0, new Dictionary<Item, long>(ReferenceEqualityComparer.Instance));
        foreach (var (g, q) in gained) total.gained[g] = total.gained.GetValueOrDefault(g) + q;
        _offlineOpened[item] = (total.qty + qty, total.gained);
    }

    bool IsSelected(Item item) => _selected.Contains(item.Id);

    // Call after any change to _settings.Items: refreshes the set IsSelected reads.
    void SelectionChanged() => _selected = new HashSet<string>(_settings.Items);

    // Queue every selected item for a look (after loading, closing the window, turning auto open back on).
    void QueueSelected()
    {
        foreach (Item item in _openables) if (IsSelected(item)) _pending.Add(item);
    }

    Texture2D? FirstOpenableIcon() => _openables.Select(i => i.Icon).FirstOrDefault(t => t != null);

    void SaveSettings()
    {
        if (_game != null) _store.Save(_game, _settings);
    }

    // ================= notifications =================
    void Notify(Item item, long qty, List<(Item item, long qty)> gained)
    {
        if (!_settings.ShowNotifications) return;

        // rarest first by the chest's own drop chances (DropTables), then fewest, then most valuable
        var ordered = ItemText.RarestFirst(gained, reward => DropTables.ShareOf(item, reward));
        var top = ordered.Take(MaxShown).ToList();
        int more = ordered.Count - top.Count;

        string head = $"{ItemText.Count(item, qty)} opened";

        // the game's Recent Events list: "5x Bird Nest opened" and the rarest finds with their icons
        if (_game != null && RecentEvents.Post(_game, Title, $"{RecentEvents.Count(item, qty)} opened", item.Icon, top, more, _ctx.Log)) return;
        Ui.Toast(head + (top.Count > 0 ? " and found:" : ""), item.Icon, top, more);   // fallback
    }

    // ================= the Meow Open window =================
    void ShowWindow()
    {
        if (_game == null) return;
        if (_win is not { Valid: true }) BuildWindow();
        _checks.Refresh();
        if (_keep != null && GodotObject.IsInstanceValid(_keep)) _keep.SetValueNoSignal(_settings.KeepAtLeast);
        RebuildGrid();
        MeowcoreApi.CloseMenu();
        _win!.Open();   // MeowCore centres it when it is opened from the menu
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
        win.SetIcon(FirstOpenableIcon());
        _win = win;
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 10);

        // the two switches on the left, how many of each item to keep on the right
        _checks.Clear();
        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        body.AddChild(Ui.Indent(top, 8));   // a little in from the window's left edge
        top.AddChild(_checks.Add("Auto open", () => _settings.Enabled, SetEnabled));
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


    // The "Auto open" switch. Off: nothing is opened and the grid is dimmed. On again: open what is waiting.
    // A tile's tooltip: the item, how many are in the bank, and how many different things it can give.
    static string TileTooltip(Item item)
    {
        string text = ItemText.Tooltip(item);
        int rewards = DropTables.GetShares(item).Count;
        if (rewards > 0) text += $"\nCan give {rewards} different item" + (rewards == 1 ? "" : "s");
        if (GameBank.IsLocked(item)) text += "\nLocked: not opened";
        return text;
    }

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
            _grid.SetItems(_openables);
        }
        else _grid.Refresh();
        UpdateDim();
    }

    // A locked item can't be ticked (the game won't open it either); one already ticked can still be unticked.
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
            _pending.Add(item);   // open what is already in the bank right away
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
        _settings.Items = on ? _openables.Where(i => !locked.Contains(i) || IsSelected(i)).Select(i => i.Id).ToList() : new List<string>();
        SelectionChanged();
        if (on) QueueSelected();
        RebuildGrid();
    }
}
