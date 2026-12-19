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

    /// <summary>
    /// During the offline catch-up: the items whose quantity went up since the last call, about every
    /// <see cref="OfflineChunkMinutes"/> of offline time (on the game's thread, between ticks), and once more when the
    /// catch-up ends (on the main thread, before <see cref="GameSession.OfflineEnded"/>). The place to act on bank
    /// gains offline, a few times rather than every tick. <see cref="ItemGained"/> still fires for them at the end.
    /// A handler that throws is removed.
    /// </summary>
    public static event Action<IReadOnlyCollection<Item>>? OfflineGained;

    /// <summary>The offline time between two <see cref="OfflineGained"/> calls.</summary>
    public const int OfflineChunkMinutes = 10;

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

    /// <summary>Whether you have ever found <paramref name="item"/> (the game's own count, as in its Completion Log).</summary>
    public static bool IsFound(Item item) => Entity != null && Entity.Statistics.ItemFound.GetValue(item) > 0;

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
    static readonly HashSet<Item> s_chunkGained = new(ReferenceEqualityComparer.Instance);   // since the last OfflineGained
    static int s_chunkTicks, s_ticksPerChunk;

    internal static void Attach(Game game)
    {
        Detach();
        Entity = game.Entities.TryGetObjectById("MelvorBase:Bank", out GameEntity? e) ? e as BankEntity : null;
        if (Entity == null) { MeowcoreApi.Log("Bank entity not found (game updated?)."); return; }

        s_onQuantity = (_, args) =>
        {
            if (args.QuantityChange <= 0 || (ItemGained == null && OfflineGained == null)) return;
            Item item = args.Item;
            if (GameSession.Offline)
            {
                lock (s_offlineGained) { s_offlineGained.Add(item); s_chunkGained.Add(item); }
                return;
            }
            if (ItemGained == null) return;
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

    // The offline catch-up is starting (main thread): count ticks from zero.
    internal static void OfflineStarting()
    {
        s_chunkTicks = 0;
        s_ticksPerChunk = Math.Max(1, Godot.Engine.PhysicsTicksPerSecond * 60 * OfflineChunkMinutes);   // a game tick is a physics tick
        lock (s_offlineGained) s_chunkGained.Clear();
    }

    // One offline tick (the game's thread): every chunk, what came in since the last one.
    internal static void OfflineTicked()
    {
        if (OfflineGained == null || ++s_chunkTicks < s_ticksPerChunk) return;
        s_chunkTicks = 0;
        RaiseChunk();
    }

    static void RaiseChunk()
    {
        List<Item> items;
        lock (s_offlineGained) { items = s_chunkGained.ToList(); s_chunkGained.Clear(); }
        if (items.Count == 0 || OfflineGained is not { } handlers) return;
        foreach (Action<IReadOnlyCollection<Item>> h in handlers.GetInvocationList())
        {
            try { h(items); }
            catch (Exception ex)
            {
                OfflineGained -= h;   // once, not every chunk
                MeowcoreApi.Log($"An offline bank handler failed and was removed: {ex.GetBaseException().Message}");
            }
        }
    }

    // The offline catch-up ended (main thread): the last chunk, then what it gained and changed, once each.
    internal static void OfflineDone()
    {
        RaiseChunk();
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
        lock (s_offlineGained) { s_offlineGained.Clear(); s_chunkGained.Clear(); }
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
