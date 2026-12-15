using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Data.Items;   // Item
using Godot;
using MelvorModLoader;

namespace Meowcore;

/// <summary>The settings Meow Sell, Open and Bury share, kept per character (a mod can add its own).</summary>
public class AutoItemsSettings
{
    public bool Enabled { get; set; } = false;         // master switch: can't be undone, so off until the player turns it on
    public int KeepAtLeast { get; set; } = 1;          // never use up the last N of an item
    public bool ShowNotifications { get; set; } = true;
    public List<string> Items { get; set; } = new();   // selected item ids
}

/// <summary>
/// A mod that does one thing (sell, open, bury) with the items the player picked, as they reach the bank and when
/// their stack is unlocked. Locked stacks are left alone and a set number of each item is kept. This class has the
/// settings, the queue, the offline catch-up and the window; the mod says which items, what to do and what to report:
/// <code>
/// public class MyMod : AutoItems&lt;AutoItemsSettings&gt;, IMod { ...the abstract members... }
/// </code>
/// Everything runs on the main thread, except <see cref="Process"/> during the offline catch-up (the game's thread).
/// </summary>
public abstract class AutoItems<T> where T : AutoItemsSettings, new()
{
    // ---------- what each mod fills in ----------
    protected abstract string Id { get; }            // "meowbury"
    protected abstract string Title { get; }         // "Meow Bury"
    protected abstract string Hint { get; }          // the menu card's line
    protected abstract string SwitchLabel { get; }   // "Auto bury"
    protected abstract Key WindowKey { get; }        // opens and closes the window (changeable in F1)
    protected abstract int Columns { get; }          // tiles per row

    /// <summary>The items to choose from, in the grid's order (a character opened).</summary>
    protected abstract List<Item> LoadItems(Game game);

    /// <summary>Act on the queued items (check each with <see cref="Allowed"/> and <see cref="Spare"/>).
    /// While <see cref="Offline"/>, add up what was done instead of reporting it.</summary>
    protected abstract void Process(List<Item> items);

    /// <summary>The offline catch-up ended: report what was added up, and forget it.</summary>
    protected abstract void ReportOffline();

    /// <summary>A tile's tooltip.</summary>
    protected abstract string TileTooltip(Item item);

    /// <summary>The icon of the menu card and the window.</summary>
    protected virtual Texture2D? Icon => _items.Select(i => i.Icon).FirstOrDefault(t => t != null);

    /// <summary>The settings were just read (to bring old ones up to date).</summary>
    protected virtual void OnSettingsLoaded() { }

    /// <summary>The character closed: forget anything kept for it.</summary>
    protected virtual void OnClosed() { }

    /// <summary>Bank stacks were added or removed.</summary>
    protected virtual void OnStacksChanged() { }

    /// <summary>Leave the queue waiting for now.</summary>
    protected virtual bool Paused => false;

    // ---------- what each mod can use ----------
    protected ModContext Ctx { get; private set; } = null!;
    protected Game? Game { get; private set; }
    protected T Options { get; private set; } = new();
    protected IReadOnlyList<Item> Items => _items;
    protected bool Offline { get; private set; }   // working during the offline catch-up
    protected ItemGrid? Grid { get; private set; }
    protected bool WindowOpen => _win is { Valid: true, Visible: true };

    CharacterSettings<T> _store = null!;
    List<Item> _items = new();
    HashSet<string> _selected = new();   // Options.Items as a set, for quick lookups
    // items the bank's events flagged (deduplicated), done in one pass on the next frame
    readonly HashSet<Item> _pending = new(ReferenceEqualityComparer.Instance);
    bool _gridDirty;
    IWin? _win;
    Game? _gridGame;   // the character the grid's tiles were built for
    SpinBox? _keep;
    readonly CheckBoxes _checks = new();

    public void OnLoad(ModContext ctx)
    {
        Ctx = ctx;
        _store = new CharacterSettings<T>(ctx.Directory);
        ctx.Frame += OnFrame;

        GameSession.Opened += OnCharacterOpened;
        GameSession.Closed += OnCharacterClosed;
        GameBank.ItemGained += Queue;
        GameBank.LockChanged += stack =>
        {
            _gridDirty = true;   // redraw the lock badges
            if (!stack.IsLocked && !stack.IsPlaceholder) Queue(stack.Item);
        };
        GameBank.StacksChanged += () => { _gridDirty = true; OnStacksChanged(); };
        GameBank.OfflineGained += OfflineGained;
        GameSession.OfflineEnded += _ => OfflineEnded();

        MeowcoreApi.RegisterFeature(Id, Title, Hint,
            icon: () => Icon,
            open: ShowWindow,
            enabled: () => Options.Enabled);   // green while on, grey while off
        MeowcoreApi.AddKey(ctx, Title, ShowWindow, WindowKey);
    }

    // ================= events =================
    // Runs every frame, but only acts on flags the game's events set; otherwise it returns straight away.
    void OnFrame()
    {
        if (Game == null || GameAccess.IsComputingOffline) return;   // flags kept until the offline catch-up ends
        if (_pending.Count > 0 && !Paused) Drain();
        if (_gridDirty && WindowOpen) RebuildGrid();
    }

    void OnCharacterOpened(Game game)
    {
        Game = game;
        _pending.Clear();
        Options = _store.Load(game);
        OnSettingsLoaded();
        if (Options.KeepAtLeast < 0) Options.KeepAtLeast = 0;
        SelectionChanged();
        _items = LoadItems(game);
        QueueSelected();   // what is already waiting in the bank
    }

    void OnCharacterClosed(Game game)
    {
        if (WindowOpen) _win!.Close();   // saves under the character it belongs to
        Game = null;
        _items = new();
        _pending.Clear();
        Offline = false;
        _gridDirty = false;
        _gridGame = null;
        OnClosed();
    }

    // During the offline catch-up, a few times (GameBank's chunks): what came in since the last time.
    void OfflineGained(IReadOnlyCollection<Item> items)
    {
        if (Game == null) return;
        Offline = true;
        foreach (Item item in items) Queue(item);
        Drain();
    }

    void OfflineEnded()
    {
        if (!Offline) return;
        Offline = false;
        ReportOffline();
    }

    // ================= the queue =================
    void Drain()
    {
        var items = _pending.ToList();
        _pending.Clear();
        Process(items);
    }

    void Queue(Item item)
    {
        if (IsSelected(item)) _pending.Add(item);
    }

    /// <summary>Queue every selected item for a look.</summary>
    protected void QueueSelected()
    {
        foreach (Item item in _items) Queue(item);
    }

    /// <summary>The mod is on, and the item is selected and not locked.</summary>
    protected bool Allowed(Item item) => Options.Enabled && IsSelected(item) && !GameBank.IsLocked(item);

    /// <summary>How many of an item are above the number to keep (0 or less: none).</summary>
    protected int Spare(Item item) => GameBank.Quantity(item) - Options.KeepAtLeast;

    protected bool IsSelected(Item item) => _selected.Contains(item.Id);

    // Call after any change to Options.Items: refreshes the set IsSelected reads.
    void SelectionChanged() => _selected = new HashSet<string>(Options.Items);

    void SaveSettings()
    {
        if (Game != null) _store.Save(Game, Options);
    }

    // ================= the window =================
    void ShowWindow()
    {
        if (Game == null) return;
        if (_win is not { Valid: true }) BuildWindow();
        _checks.Refresh();
        if (_keep != null && GodotObject.IsInstanceValid(_keep)) _keep.SetValueNoSignal(Options.KeepAtLeast);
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
        win.SetIcon(Icon);
        _win = win;
        win.Body.AddThemeConstantOverride("separation", 10);

        // the two switches on the left, how many of each item to keep on the right
        _checks.Clear();
        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        top.AddChild(_checks.Add(SwitchLabel, () => Options.Enabled, SetEnabled));
        top.AddChild(_checks.Add("Show notifications", () => Options.ShowNotifications, v => { Options.ShowNotifications = v; SaveSettings(); }));
        top.AddChild(Ui.Spacer());
        (Control keepRow, _keep) = Ui.KeepAtLeast(Options.KeepAtLeast, v => { Options.KeepAtLeast = v; SaveSettings(); });
        top.AddChild(keepRow);

        Grid = new ItemGrid(Columns, IsSelected, SetSelected, tooltip: TileTooltip);
        _gridGame = null;
        BuildBody(win.Body, top, Grid);
    }

    /// <summary>Lay the window out: the row of switches, the grid straight in the body (the window fits it), and
    /// "Select all" / "Clear".</summary>
    protected virtual void BuildBody(VBoxContainer body, Control top, ItemGrid grid)
    {
        body.AddChild(Ui.Indent(top, 8));   // a little in from the window's left edge
        body.AddChild(grid.Root);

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

    // The main switch. Off: nothing is done and the grid is dimmed. On again: do what is waiting.
    void SetEnabled(bool on)
    {
        Options.Enabled = on;
        SaveSettings();
        if (Grid != null) Grid.Dimmed = !on;
        if (on) QueueSelected();
    }

    // Bring the tiles up to date (built once per character; after that only their state changes).
    void RebuildGrid()
    {
        _gridDirty = false;
        if (Grid == null || Game == null) return;
        if (!ReferenceEquals(_gridGame, Game))
        {
            _gridGame = Game;
            Grid.SetItems(_items);
        }
        RefreshTiles();
        Grid.Dimmed = !Options.Enabled;
    }

    /// <summary>Update the tiles' state (a mod with filters applies them here).</summary>
    protected virtual void RefreshTiles() => Grid?.Refresh();

    // A locked item can't be ticked (the game won't use it either); one already ticked can still be unticked.
    void SetSelected(Item item, bool on)
    {
        if (on && GameBank.IsLocked(item))
        {
            Grid?.Refresh();   // put the tile back to off
            return;
        }
        if (!on) Options.Items.Remove(item.Id);
        else if (!Options.Items.Contains(item.Id)) Options.Items.Add(item.Id);
        SelectionChanged();
        if (on) _pending.Add(item);   // what is already in the bank
        _gridDirty = true;
    }

    void SetAll(bool on)
    {
        if (Game == null) return;
        // "Select all" skips locked items (keeping any that were ticked before they were locked)
        HashSet<Item> locked = GameBank.LockedItems();
        Options.Items = on ? _items.Where(i => !locked.Contains(i) || IsSelected(i)).Select(i => i.Id).ToList() : new List<string>();
        SelectionChanged();
        if (on) QueueSelected();
        RebuildGrid();
    }
}
