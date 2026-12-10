using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Inventories;   // IReadonlyItemStack, ItemQuantityChangedEventArgs
using GamesByMalcs.Melvor2.Data.Items;               // Item
using GamesByMalcs.Melvor2.Entities;                 // GameEntity
using BankEntity = GamesByMalcs.Melvor2.Entities.Bank.BankEntity;
using LockChangedArgs = GamesByMalcs.Melvor2.Core.ValueChangedEventArgs<bool>;
using StacksChangedArgs = GamesByMalcs.Melvor2.DataStructures.CollectionChangedEventArgs<GamesByMalcs.Melvor2.Components.Inventories.IReadonlyItemStack>;

namespace Meowcore;

/// <summary>
/// The open character's bank, and its changes as events on the main thread. MeowCore attaches it when a character
/// opens and takes every hook off when it closes (<see cref="GameSession"/>), so mods subscribe once in OnLoad:
/// <code>
/// GameBank.ItemGained += item => ...;          // an item's quantity went up
/// GameBank.LockChanged += stack => ...;        // a stack was locked or unlocked
/// GameBank.StacksChanged += () => ...;         // stacks were added or removed
/// if (!GameBank.IsLocked(item) &amp;&amp; !GameBank.IsFull) ...
/// var before = GameBank.Snapshot(); ...; var gained = GameBank.Gained(before, GameBank.Snapshot());
/// </code>
/// The game raises the underlying events possibly on a background thread; these are handed over with
/// <see cref="MainThread"/>, so handlers may touch the game and the UI. Nothing is posted for an event nobody
/// listens to. Everything returns a safe empty answer while no character is open.
/// </summary>
public static class GameBank
{
    /// <summary>The bank entity (game 0.11.8: "MelvorBase:Bank"), or null while no character is open.</summary>
    public static BankEntity? Entity { get; private set; }

    /// <summary>An item's quantity in the bank went up (on the main thread).</summary>
    public static event Action<Item>? ItemGained;

    /// <summary>A bank stack was locked or unlocked (on the main thread). Unlocking doesn't change a
    /// quantity, so <see cref="ItemGained"/> doesn't fire for it.</summary>
    public static event Action<IReadonlyItemStack>? LockChanged;

    /// <summary>Bank stacks were added or removed (on the main thread). New stacks are already watched for
    /// <see cref="LockChanged"/> when this runs.</summary>
    public static event Action? StacksChanged;

    // ---- reading the bank ----

    /// <summary>How many of <paramref name="item"/> the bank holds.</summary>
    public static int Quantity(Item item) => Entity?.Inventory.GetQuantity(item) ?? 0;

    /// <summary>Whether a stack of <paramref name="item"/> is locked.</summary>
    public static bool IsLocked(Item item) => Entity != null && Entity.Inventory.Stacks.Any(s => s.IsLocked && ReferenceEquals(s.Item, item));

    /// <summary>The items whose stacks are locked, in one pass over the bank.</summary>
    public static HashSet<Item> LockedItems()
    {
        var set = new HashSet<Item>(ReferenceEqualityComparer.Instance);
        if (Entity != null) foreach (var s in Entity.Inventory.Stacks) if (s.IsLocked) set.Add(s.Item);
        return set;
    }

    /// <summary>Whether every bank slot is taken (a new kind of item would not fit).</summary>
    public static bool IsFull => Entity != null && Entity.Inventory.Stacks.Count >= Entity.Inventory.MaxStacks;

    /// <summary>Whether <paramref name="item"/> fits: it already has a stack (or placeholder), or a slot is free.</summary>
    public static bool HasRoomFor(Item item) =>
        Entity != null && (!IsFull || Entity.Inventory.Stacks.Any(s => ReferenceEquals(s.Item, item)));

    /// <summary>Every item in the bank with its total quantity (placeholders left out).</summary>
    public static Dictionary<Item, long> Snapshot()
    {
        var d = new Dictionary<Item, long>(ReferenceEqualityComparer.Instance);
        if (Entity == null) return d;
        foreach (var s in Entity.Inventory.Stacks)
        {
            if (s.IsPlaceholder) continue;
            d.TryGetValue(s.Item, out long cur);
            d[s.Item] = cur + (long)s.Quantity;
        }
        return d;
    }

    /// <summary>What went up between two snapshots, and by how much (<paramref name="except"/> left out).</summary>
    public static List<(Item item, long qty)> Gained(Dictionary<Item, long> before, Dictionary<Item, long> after, Item? except = null)
    {
        var gained = new List<(Item, long)>();
        foreach (var (it, q) in after)
        {
            if (ReferenceEquals(it, except)) continue;
            before.TryGetValue(it, out long b);
            if (q > b) gained.Add((it, q - b));
        }
        return gained;
    }

    // ---- changing the bank ----

    /// <summary>Locks the stack of <paramref name="item"/>, as the lock toggle in the bank's item panel does
    /// (BankInventoryComponent.SetItemLocked). Does nothing if the item has no stack or is already locked.</summary>
    public static void Lock(Item item)
    {
        if (Entity == null || IsLocked(item) || !Entity.Inventory.Stacks.Any(s => ReferenceEquals(s.Item, item))) return;
        Entity.Inventory.SetItemLocked(item, true);
    }

    // ---- hooks on the game's bank (attached per character by GameSession) ----

    static EventHandler<ItemQuantityChangedEventArgs>? s_onQuantity;
    static EventHandler<StacksChangedArgs>? s_onStacks;
    static readonly Dictionary<IReadonlyItemStack, EventHandler<LockChangedArgs>> s_watched = new(ReferenceEqualityComparer.Instance);
    // during the offline catch-up: each item gained once, and whether the stacks changed, passed on when it ends
    static readonly HashSet<Item> s_offlineGained = new(ReferenceEqualityComparer.Instance);
    static volatile bool s_offlineStacks;

    internal static void Attach(Game game)
    {
        Detach();
        Entity = game.Entities.TryGetObjectById("MelvorBase:Bank", out GameEntity? e) ? e as BankEntity : null;
        if (Entity == null) { MeowcoreApi.Log("Bank entity not found (game updated?)."); return; }

        s_onQuantity = (_, args) =>
        {
            if (args.QuantityChange <= 0 || ItemGained == null) return;
            Item item = args.Item;
            if (GameSession.Offline) { lock (s_offlineGained) s_offlineGained.Add(item); return; }
            MainThread.Post(() => ItemGained?.Invoke(item));
        };
        Entity.Inventory.ItemQuantityChanged += s_onQuantity;

        s_onStacks = (_, _) =>
        {
            if (GameSession.Offline) { s_offlineStacks = true; return; }
            MainThread.Post(() => { WatchStacks(); StacksChanged?.Invoke(); });
        };
        Entity.Inventory.StacksChanged += s_onStacks;
        WatchStacks();
    }

    // The offline catch-up ended (main thread): what it gained and changed, once each.
    internal static void OfflineDone()
    {
        List<Item> gained;
        lock (s_offlineGained) { gained = s_offlineGained.ToList(); s_offlineGained.Clear(); }
        foreach (Item item in gained) MainThread.Post(() => ItemGained?.Invoke(item));
        if (s_offlineStacks) { s_offlineStacks = false; MainThread.Post(() => { WatchStacks(); StacksChanged?.Invoke(); }); }
    }

    internal static void Detach()
    {
        if (Entity != null)
        {
            if (s_onQuantity != null) Entity.Inventory.ItemQuantityChanged -= s_onQuantity;
            if (s_onStacks != null) Entity.Inventory.StacksChanged -= s_onStacks;
        }
        foreach (var (stack, handler) in s_watched) stack.IsLockedChanged -= handler;
        s_watched.Clear();
        s_onQuantity = null;
        s_onStacks = null;
        lock (s_offlineGained) s_offlineGained.Clear();
        s_offlineStacks = false;
        Entity = null;
    }

    // Hook each stack's lock (new ones), and unhook stacks that are gone. Main thread only.
    static void WatchStacks()
    {
        if (Entity == null) return;
        var current = new HashSet<IReadonlyItemStack>(Entity.Inventory.Stacks, ReferenceEqualityComparer.Instance);
        foreach (var stack in current)
        {
            if (s_watched.ContainsKey(stack)) continue;
            IReadonlyItemStack st = stack;
            EventHandler<LockChangedArgs> handler = (_, _) =>
            {
                if (LockChanged != null) MainThread.Post(() => LockChanged?.Invoke(st));
            };
            st.IsLockedChanged += handler;
            s_watched[st] = handler;
        }
        foreach (var gone in s_watched.Keys.Where(k => !current.Contains(k)).ToList())
        {
            gone.IsLockedChanged -= s_watched[gone];
            s_watched.Remove(gone);
        }
    }
}
