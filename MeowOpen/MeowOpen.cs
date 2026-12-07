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
/// Meow Open: inspired by "SEMI Auto Open". Selected openable items are opened automatically as they reach the bank
/// (and when their stack is unlocked); locked stacks never are. Lives in the MeowCore menu (needs mods\MeowCore).
/// The character lifecycle, the bank and its events, and item wording come from MeowCore
/// (GameSession, GameBank, MainThread, ItemText, DropTables).
/// </summary>
public class MeowOpen : IMod
{
    // ---------- settings (per character: mods\MeowOpen\settings.json) ----------
    public sealed class Settings
    {
        public bool Enabled { get; set; } = true;          // master switch: off = nothing is opened
        public bool KeepOne { get; set; } = true;         // keep one of each opened item (on by default)
        public bool ShowNotifications { get; set; } = true;
        public List<string> Items { get; set; } = new();  // item ids selected for auto open (= "enabled")
    }

    const string Title = "Meow Open";
    const int GridColumns = 10, TileSize = 64, TileGap = 6;
    const int MaxShown = 5;   // rarest items listed in a notification

    ModContext _ctx = null!;
    CharacterSettings<Settings> _store = null!;
    Settings _settings = new();
    Game? _game;
    int _frame;

    // items to look at (deduplicated), opened in one pass every 6 frames; all on the main thread
    readonly HashSet<Item> _pending = new(ReferenceEqualityComparer.Instance);
    bool _gridDirty;

    // the selected item ids as a set, for quick lookups; _settings.Items stays the saved list
    HashSet<string> _selected = new();

    // the openable items of the open character, cheapest first (the game's data doesn't change while playing)
    List<Item> _openables = new();

    // ui
    IWin? _win;
    GridContainer? _grid;
    readonly List<(BaseButton box, Func<bool> get)> _checks = new();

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
        GameBank.StacksChanged += () => _gridDirty = true;

        MeowcoreApi.RegisterFeature("meowopen", Title, "Automatically open chests and other openable items.",
            icon: FirstOpenableIcon,
            open: ShowWindow,
            status: () => _game == null ? "" : _settings.Enabled ? "Auto open is on." : "Auto open is off.");
    }

    // ================= frame loop =================
    void OnFrame()
    {
        if (++_frame % 6 != 0 || _game == null || GameAccess.IsComputingOffline) return;
        if (_pending.Count > 0) DrainPending();
        if (_gridDirty && _win is { Valid: true, Visible: true }) RebuildGrid();   // a stack was (un)locked
    }

    void OnCharacterOpened(Game game)
    {
        _game = game;
        _pending.Clear();
        _settings = _store.Load(game);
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
        _gridDirty = false;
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
        if (GameBank.IsFull) return;

        int qty = GameBank.Quantity(item);
        if (_settings.KeepOne) qty--;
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
            Notify(item, result.Count > 0 ? result.Count : qty, gained);
        }
        catch (Exception ex)
        {
            _ctx.Log($"Could not open {item.Id}: {ex.Message}");
        }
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
        foreach (var (box, get) in _checks) if (GodotObject.IsInstanceValid(box)) box.SetPressedNoSignal(get());
        RebuildGrid();
        MeowcoreApi.CloseMenu();
        _win!.Open();   // MeowCore centres it when it is opened from the menu
    }

    // Closing (its Close button, Back, the top-bar button): save, and run a pass over everything selected.
    void OnWindowClosed()
    {
        SaveSettings();
        QueueSelected();
    }

    void BuildWindow()
    {
        IWin win = Ui.MakeWindow(Title, 0, OnWindowClosed);   // width follows the grid
        _win = win;
        Button back = Ui.Btn("Back", MeowcoreApi.ShowMenu);
        win.Header.AddChild(back);
        win.Header.MoveChild(back, 0);
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 10);

        // the three settings, all the same kind of check box
        _checks.Clear();
        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        body.AddChild(Ui.Indent(top, 8));   // a little in from the window's left edge
        top.AddChild(MakeCheck("Auto open", () => _settings.Enabled, SetEnabled));
        top.AddChild(MakeCheck("Keep one of each", () => _settings.KeepOne, v => { _settings.KeepOne = v; SaveSettings(); }));
        top.AddChild(MakeCheck("Show open notifications", () => _settings.ShowNotifications, v => { _settings.ShowNotifications = v; SaveSettings(); }));


        // the grid sits straight in the body: no scrolling, the window fits it
        _grid = new GridContainer { Columns = GridColumns, SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin };
        _grid.AddThemeConstantOverride("h_separation", TileGap);
        _grid.AddThemeConstantOverride("v_separation", TileGap);
        body.AddChild(_grid);

        var actions = new HBoxContainer();
        actions.AddThemeConstantOverride("separation", 6);
        body.AddChild(actions);
        actions.AddChild(Ui.Btn("Select all", () => SetAll(true)));
        actions.AddChild(Ui.Btn("Clear", () => SetAll(false)));
        Label note = Ui.Dim("Locked items are never opened.");
        note.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        note.HorizontalAlignment = HorizontalAlignment.Right;
        actions.AddChild(note);
    }

    Control MakeCheck(string label, Func<bool> get, Action<bool> changed)
    {
        BaseButton box = Ui.Check(label, get(), changed);
        box.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _checks.Add((box, get));
        return box;
    }

    // The "Auto open" switch. Off: nothing is opened and the grid is dimmed. On again: open what is waiting.
    void SetEnabled(bool on)
    {
        _settings.Enabled = on;
        SaveSettings();
        UpdateDim();
        if (on) QueueSelected();
    }

    void UpdateDim()
    {
        if (_grid != null && GodotObject.IsInstanceValid(_grid))
            _grid.Modulate = new Color(1, 1, 1, _settings.Enabled ? 1f : 0.6f);
    }

    void RebuildGrid()
    {
        _gridDirty = false;
        if (_grid == null || !GodotObject.IsInstanceValid(_grid)) return;
        // take the old tiles out now (not only at the end of the frame), so the window fits the new ones
        foreach (Node old in _grid.GetChildren()) { _grid.RemoveChild(old); old.QueueFree(); }
        UpdateDim();
        if (_game == null) return;

        HashSet<Item> lockedItems = GameBank.LockedItems();   // one pass over the bank, not one per tile

        foreach (Item item in _openables)
        {
            Item captured = item;
            bool locked = lockedItems.Contains(item);

            var tile = new Button
            {
                Icon = item.Icon, ExpandIcon = true, IconAlignment = HorizontalAlignment.Center,
                ToggleMode = true, ButtonPressed = IsSelected(item),
                CustomMinimumSize = new Vector2(TileSize, TileSize),
            };
            tile.AddThemeConstantOverride("icon_max_width", 44);
            Ui.StyleToggle(tile);
            if (locked) tile.Modulate = new Color(0.85f, 0.85f, 0.85f);

            tile.Toggled += on =>
            {
                if (on)
                {
                    if (!_settings.Items.Contains(captured.Id)) _settings.Items.Add(captured.Id);
                    SelectionChanged();
                    _pending.Add(captured);   // open what is already in the bank right away
                }
                else
                {
                    _settings.Items.Remove(captured.Id);
                    SelectionChanged();
                }
            };

            if (locked) tile.AddChild(Ui.LockBadge());
            _grid.AddChild(tile);
        }
    }

    void SetAll(bool on)
    {
        if (_game == null) return;
        _settings.Items = on ? _openables.Select(i => i.Id).ToList() : new List<string>();
        SelectionChanged();
        if (on) QueueSelected();
        RebuildGrid();
    }
}
