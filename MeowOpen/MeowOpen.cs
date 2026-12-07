using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Inventories;   // IReadonlyItemStack, ItemQuantityChangedEventArgs
using LockChangedArgs = GamesByMalcs.Melvor2.Core.ValueChangedEventArgs<bool>;
using StacksChangedArgs = GamesByMalcs.Melvor2.DataStructures.CollectionChangedEventArgs<GamesByMalcs.Melvor2.Components.Inventories.IReadonlyItemStack>;
using GamesByMalcs.Melvor2.Data.Items;               // Item, OpenableCapability
using GamesByMalcs.Melvor2.Entities;                 // GameEntity
using GamesByMalcs.Melvor2.Entities.Bank;            // BankEntity
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowOpen;

/// <summary>
/// Meow Open: a port of "SEMI Auto Open". Selected openable items are opened automatically as they reach the bank
/// (and when their stack is unlocked); locked stacks never are. Lives in the Meowcore menu (needs mods\Meowcore).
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
    BankEntity? _bank;
    int _frame;

    // items to look at; filled by the game's events (maybe on a background thread), drained in Frame
    readonly ConcurrentQueue<Item> _pending = new();

    // bank stacks whose lock we watch, and flags set by the game's events for the next frame
    // (each with the handler we added, so it can be taken off again)
    readonly Dictionary<IReadonlyItemStack, EventHandler<LockChangedArgs>> _watched = new(ReferenceEqualityComparer.Instance);
    volatile bool _stacksDirty, _gridDirty;

    // the game's bank events we listen to, kept so they can be removed when the character closes
    EventHandler<ItemQuantityChangedEventArgs>? _onQuantity;
    EventHandler<StacksChangedArgs>? _onStacks;

    // The selected item ids as a set, read by the game's events (maybe on another thread): replaced whole, never
    // changed in place, so a reader always sees a complete set. _settings.Items stays the saved list.
    volatile HashSet<string> _selected = new();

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

        MeowcoreApi.RegisterFeature("meowopen", Title, "Automatically open chests and other openable items.",
            icon: FirstOpenableIcon,
            open: ShowWindow,
            status: () => _game == null ? "" : _settings.Enabled ? "Auto open is on." : "Auto open is off.");
    }

    // ================= frame loop =================
    void OnFrame()
    {
        _frame++;

        if (_frame % 6 == 0 && _bank != null && !GameAccess.IsComputingOffline)
        {
            if (_stacksDirty) WatchStacks();
            if (!_pending.IsEmpty) DrainPending();
            if (_gridDirty && _win is { Valid: true, Visible: true }) RebuildGrid();   // a stack was (un)locked
        }

        if (_frame % 30 != 0) return;

        Game? now = GameAccess.CurrentGame;
        if (now is not { IsSaveLoaded: true }) now = null;
        if (!ReferenceEquals(now, _game))
        {
            if (_win is { Valid: true, Visible: true }) _win.Close();   // saves under the character it belongs to
            OnCharacterClosed();                      // unhook the previous character first (also on a direct switch)
            _game = now;
            if (now != null) OnCharacterOpened(now);
        }
    }

    void OnCharacterOpened(Game game)
    {
        while (_pending.TryDequeue(out _)) { }
        _dropShares.Clear();
        _settings = _store.Load(game);
        SelectionChanged();
        _openables = game.Data.GetDataRegistryOutput<Item>().GetAllObjects()
            .Where(i => i.Capabilities.TryGet<OpenableCapability>(out _))
            .OrderBy(i => i.SellsFor.Quantity)   // same order as the original
            .ToList();
        _bank = game.Entities.TryGetObjectById("MelvorBase:Bank", out GameEntity? e) ? e as BankEntity : null;
        if (_bank == null) { _ctx.Log("Bank entity not found (game updated?)."); return; }

        // Fires for every change, possibly on the game's background thread: only remember, never act here.
        _onQuantity = (_, args) =>
        {
            if (args.QuantityChange > 0 && IsSelected(args.Item)) _pending.Enqueue(args.Item);
        };
        _bank.Inventory.ItemQuantityChanged += _onQuantity;

        // Unlocking a stack does not change its quantity, so watch each stack's lock as well.
        _onStacks = (_, _) => { _stacksDirty = true; _gridDirty = true; };   // hook new stacks next frame
        _bank.Inventory.StacksChanged += _onStacks;
        WatchStacks();

        QueueSelected();
    }

    void OnCharacterClosed()
    {
        // take our handlers off the game's objects, so nothing of ours keeps running for a closed character
        if (_bank != null)
        {
            if (_onQuantity != null) _bank.Inventory.ItemQuantityChanged -= _onQuantity;
            if (_onStacks != null) _bank.Inventory.StacksChanged -= _onStacks;
        }
        foreach (var (stack, handler) in _watched) stack.IsLockedChanged -= handler;
        _watched.Clear();
        _onQuantity = null;
        _onStacks = null;
        _bank = null;
        _openables = new();
        _stacksDirty = _gridDirty = false;
        while (_pending.TryDequeue(out _)) { }
    }

    // ---- unlocking a selected item's stack opens it right away ----
    // ItemStack.IsLockedChanged fires when a stack is locked or unlocked (maybe on the game's background thread):
    // only remember the item and that the grid needs redrawing; Frame does the rest.
    void WatchStacks()
    {
        _stacksDirty = false;
        if (_bank == null) return;
        var current = new HashSet<IReadonlyItemStack>(_bank.Inventory.Stacks, ReferenceEqualityComparer.Instance);
        foreach (var stack in current)
        {
            if (_watched.ContainsKey(stack)) continue;
            IReadonlyItemStack st = stack;
            EventHandler<LockChangedArgs> handler = (_, _) =>
            {
                _gridDirty = true;
                if (!st.IsLocked && !st.IsPlaceholder && IsSelected(st.Item)) _pending.Enqueue(st.Item);
            };
            st.IsLockedChanged += handler;
            _watched[st] = handler;
        }
        // stacks that are gone: unhook and forget them
        foreach (var gone in _watched.Keys.Where(k => !current.Contains(k)).ToList())
        {
            gone.IsLockedChanged -= _watched[gone];
            _watched.Remove(gone);
        }
    }

    // ================= core: open items =================
    void DrainPending()
    {
        var items = new HashSet<Item>();
        while (_pending.TryDequeue(out Item? it)) items.Add(it);
        foreach (Item item in items) ProcessItem(item);
    }

    void ProcessItem(Item item)
    {
        if (_bank == null || !_settings.Enabled || !IsSelected(item)) return;
        if (IsLocked(item)) return;               // locked stacks are never opened
        if (BankIsFull()) return;

        int qty = _bank.Inventory.GetQuantity(item);
        if (_settings.KeepOne) qty--;
        if (qty <= 0) return;

        try
        {
            Dictionary<Item, long> before = Snapshot();
            _bank.ItemOpening.OpenItem(item, qty);
            Dictionary<Item, long> after = Snapshot();

            var gained = new List<(Item item, long qty)>();
            foreach (var (it, q) in after)
            {
                if (ReferenceEquals(it, item)) continue;
                before.TryGetValue(it, out long b);
                if (q > b) gained.Add((it, q - b));
            }
            Notify(item, qty, gained);
        }
        catch (Exception ex)
        {
            _ctx.Log($"Could not open {item.Id}: {ex.Message}");
        }
    }

    Dictionary<Item, long> Snapshot()
    {
        var d = new Dictionary<Item, long>();
        foreach (var s in _bank!.Inventory.Stacks)
        {
            if (s.IsPlaceholder) continue;
            d.TryGetValue(s.Item, out long cur);
            d[s.Item] = cur + (long)s.Quantity;
        }
        return d;
    }

    bool IsLocked(Item item) => _bank != null && _bank.Inventory.Stacks.Any(s => s.IsLocked && ReferenceEquals(s.Item, item));
    bool BankIsFull() => _bank != null && _bank.Inventory.Stacks.Count >= _bank.Inventory.MaxStacks;
    bool IsSelected(Item item) => _selected.Contains(item.Id);

    // Call after any change to _settings.Items: publishes a fresh set for IsSelected.
    void SelectionChanged() => _selected = new HashSet<string>(_settings.Items);

    // Queue every selected item for a look (after loading, closing the window, turning auto open back on).
    void QueueSelected()
    {
        foreach (Item item in _openables) if (IsSelected(item)) _pending.Enqueue(item);
    }

    Texture2D? FirstOpenableIcon() => _openables.Select(i => i.Icon).FirstOrDefault(t => t != null);

    void SaveSettings()
    {
        if (_game != null) _store.Save(_game, _settings);
    }

    // ================= drop tables (found by reflection on OpenableCapability) =================
    // For each openable item: reward item -> its share of the table (smaller = rarer). The loot table is located
    // at runtime: any collection whose rows carry an Item and a weight/chance number. Nested tables multiply.
    readonly Dictionary<Item, Dictionary<Item, double>> _dropShares = new();

    sealed class WalkState
    {
        public int Budget = 4000;
        public readonly HashSet<object> Seen = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<Item, double> Result = new();
    }

    Dictionary<Item, double> GetDropShares(Item opened)
    {
        if (_dropShares.TryGetValue(opened, out var cached)) return cached;
        var state = new WalkState();
        try
        {
            if (opened.Capabilities.TryGet<OpenableCapability>(out var cap))
            {
                object? root = cap;
                if (root != null)
                {
                    Walk(root, 1.0, 0, state);
                    string top = string.Join(", ", state.Result.OrderBy(kv => kv.Value).Take(5).Select(kv => $"{kv.Key.Id} {kv.Value:P4}"));
                    _ctx.Log($"Drop table of {opened.Id}: {state.Result.Count} rewards found; rarest: {top}");
                    if (state.Result.Count == 0)
                        _ctx.Log("No loot table recognised in OpenableCapability. Its shape:\n" + Shape(root));
                }
            }
        }
        catch (Exception ex) { _ctx.Log($"Could not read the drop table of {opened.Id}: {ex.Message}"); }
        _dropShares[opened] = state.Result;
        return state.Result;
    }

    static readonly string[] WeightNames = { "weight", "chance", "prob", "rate", "odds" };

    static bool IsSkippedType(Type t) =>
        t == typeof(string) || t.IsPrimitive || t.IsEnum || t == typeof(Type)
        || typeof(Delegate).IsAssignableFrom(t) || typeof(Game).IsAssignableFrom(t) || typeof(GameEntity).IsAssignableFrom(t)
        || (t.Namespace != null && (t.Namespace.StartsWith("Godot") || t.Namespace.StartsWith("System.Reflection")
                                    || t.Namespace.StartsWith("GamesByMalcs.Melvor2.Localization")));

    static IEnumerable<(string name, object? value)> Members(object o)
    {
        Type t = o.GetType();
        foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;
            object? v;
            try { v = p.GetValue(o); } catch { continue; }
            yield return (p.Name, v);
        }
        foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            object? v;
            try { v = f.GetValue(o); } catch { continue; }
            yield return (f.Name, v);
        }
    }

    static double? ToNumber(object? v) => v switch
    {
        int i => i, long l => l, short s => s, byte b => b, uint u => u, ulong ul => ul,
        float f => f, double d => d, decimal m => (double)m,
        _ => null,
    };

    static double? FindWeight(object e)
    {
        Type t = e.GetType();
        var members = Members(e).ToList();
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            foreach (var (n, v) in members) if (n == "Value" && ToNumber(v) is double kv) return kv;
        foreach (string key in WeightNames)
            foreach (var (n, v) in members)
                if (n.Contains(key, StringComparison.OrdinalIgnoreCase) && ToNumber(v) is double w) return w;
        return null;
    }

    static Item? FindItem(object e, int depth = 0)
    {
        if (e is Item direct) return direct;
        if (depth > 2) return null;
        var members = Members(e).ToList();
        foreach (var (_, v) in members) if (v is Item it) return it;
        if (depth < 2)
            foreach (var (_, v) in members)
                if (v != null && v is not System.Collections.IEnumerable && !IsSkippedType(v.GetType()))
                {
                    Item? found = FindItem(v, depth + 1);
                    if (found != null) return found;
                }
        return null;
    }

    static void Walk(object node, double share, int depth, WalkState st)
    {
        if (depth > 6 || st.Budget-- <= 0) return;
        Type t = node.GetType();
        if (node is Item || IsSkippedType(t)) return;
        if (!t.IsValueType && !st.Seen.Add(node)) return;

        if (node is System.Collections.IEnumerable seq)
        {
            var elems = new List<object>();
            foreach (object? e in seq) { if (e != null) elems.Add(e); if (elems.Count >= 500) break; }

            var rows = elems.Select(e => (elem: e, item: FindItem(e), weight: FindWeight(e))).ToList();
            if (rows.Any(r => r.item != null))
            {
                double total = rows.Sum(r => r.weight ?? 0);
                foreach (var r in rows)
                {
                    double s = total > 0 ? share * (r.weight ?? 0) / total : share;   // no weights: guaranteed rewards
                    if (r.item != null) st.Result[r.item] = st.Result.GetValueOrDefault(r.item) + s;
                    else Walk(r.elem, s, depth + 1, st);
                }
                return;
            }
            foreach (object e in elems) Walk(e, share, depth + 1, st);
            return;
        }

        foreach (var (_, v) in Members(node)) if (v != null) Walk(v, share, depth + 1, st);
    }

    // For the log when no table is recognised: member names and types of the capability, three levels deep.
    static string Shape(object root)
    {
        var sb = new StringBuilder();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        int lines = 0;
        void Go(object o, int depth)
        {
            if (depth > 3 || lines > 120 || IsSkippedType(o.GetType()) || (!o.GetType().IsValueType && !seen.Add(o))) return;
            foreach (var (n, v) in Members(o))
            {
                if (n.Contains("BackingField")) continue;
                lines++;
                sb.Append(' ', depth * 2 + 2).Append(n).Append(": ").Append(v?.GetType().Name ?? "null");
                if (v is System.Collections.IEnumerable en && v is not string)
                {
                    int count = 0; object? first = null;
                    foreach (object? e in en) { first ??= e; count++; if (count > 999) break; }
                    sb.Append($" [{count} items, first: {first?.GetType().Name ?? "-"}]");
                    sb.Append('\n');
                    if (first != null) Go(first, depth + 1);
                }
                else
                {
                    sb.Append('\n');
                    if (v != null && !v.GetType().IsPrimitive && v is not string) Go(v, depth + 1);
                }
            }
        }
        sb.Append(root.GetType().FullName).Append('\n');
        Go(root, 0);
        return sb.ToString();
    }

    // ================= notifications =================
    void Notify(Item item, long qty, List<(Item item, long qty)> gained)
    {
        if (!_settings.ShowNotifications) return;

        // Rarest first: smallest share of the drop table first; rewards not found in the table go last,
        // then fewest dropped, then most valuable.
        Dictionary<Item, double> shares = GetDropShares(item);
        var ordered = gained
            .OrderBy(g => shares.TryGetValue(g.item, out double s) ? s : double.MaxValue)
            .ThenBy(g => g.qty)
            .ThenByDescending(g => g.item.SellsFor.Quantity)
            .ThenBy(g => g.item.Id)
            .ToList();

        var top = ordered.Take(MaxShown).ToList();
        int more = ordered.Count - top.Count;

        static string Name(Item it, long q) => $"{q:N0}x {it.DisplayName.GetPluralText((int)q)}";
        string head = $"{Name(item, qty)} opened";

        // the game's Recent Events list: "5x Bird Nest opened" and the rarest finds with their icons
        if (_game != null && RecentEvents.Post(_game, Title, RecentEvents.Escape(head), item.Icon, top, more, _ctx.Log)) return;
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
        if (_game == null || _bank == null) return;

        // the locked items, in one pass over the bank (not one pass per tile)
        var lockedItems = new HashSet<Item>(ReferenceEqualityComparer.Instance);
        foreach (var st in _bank.Inventory.Stacks) if (st.IsLocked) lockedItems.Add(st.Item);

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
                    _pending.Enqueue(captured);   // open what is already in the bank right away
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
