using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Toolbelt;            // ToolbeltComponent, ToolbeltCapability, ToolbeltSlot, IActiveToolbeltSlot
using GamesByMalcs.Melvor2.Components.ToolbeltEquipping;   // IToolbeltEntity
using GamesByMalcs.Melvor2.Data.Items;                     // Item
using Godot;

namespace Meowcore;

/// <summary>A skill's toolbelt lists, saved with a mod's settings (see <see cref="ToolbeltLists"/>).</summary>
public sealed class ToolbeltSettings
{
    public bool PotionsEnabled { get; set; } = true;
    public string PotionPriority { get; set; } = ToolbeltLists.Custom;
    public List<string> PotionOrder { get; set; } = new();      // item ids, first = most wanted
    public List<string> PotionDisabled { get; set; } = new();
    public bool UtilityEnabled { get; set; } = false;
    public string UtilityPriority { get; set; } = ToolbeltLists.Custom;
    public List<string> UtilityOrder { get; set; } = new();
    public List<string> UtilityDisabled { get; set; } = new();
    public int Defaults { get; set; } = 0;                      // which default orders have been applied (a mod's own)
}

/// <summary>
/// Keeps a skill's toolbelt Potion slot and Utility slots filled by a priority you set (Meow Farm, Meow Ranch).
/// Items go in with ToolbeltEquippingComponent.EquipItem, what the toolbelt's equip button calls: it moves them from
/// the bank into the slot (a different item already there goes back to the bank). The game uses them up and empties
/// the slot when it runs out; the next item on the list goes in then. The game puts an item in one slot only, so the
/// Utility slots get the first different items on the list. An item is only taken out of a slot to put a higher
/// item from the list in, or when you switch it off (ToolbeltEquippingComponent.UnequipSlot, the slot's unequip
/// button, sends it back to the bank).
/// </summary>
public sealed class ToolbeltLists
{
    public const string Custom = "custom";

    /// <summary>A priority: the custom order (<paramref name="Stat"/> null), or one of the items' bonuses in the
    /// game's data (the stat's name), highest first; ties keep the custom order.</summary>
    public sealed record Sort(string Id, string Label, string? Stat, bool Lower = false,   // Lower: the smallest value first (an interval)
        string? Help = null);   // its line in the dropdown's tooltip (null: said from the label)

    /// <summary>One list: its name, the toolbelt slot category it fills ("Potion" or "UtilityItem"), its priorities,
    /// how its default order ranks items (highest first), and which items start off or go last.</summary>
    public sealed record ListDef(string Name, string SlotCategory, Sort[] Sorts, Func<Item, double> DefaultRank,
        Func<Item, bool>? StartsOff = null, Func<Item, bool>? GoesLast = null,
        // for the priority with the id "auto": picks what goes in, from the items you may use and the number of slots
        Func<List<Item>, int, List<Item>>? Auto = null);

    readonly ListDef _potion, _utility;
    readonly Func<Game?> _game;
    readonly Func<IToolbeltEntity?> _entity;
    readonly Func<ToolbeltSettings> _settings;
    readonly Action<string> _log;

    public List<Item> Potions { get; private set; } = new();
    public List<Item> Utilities { get; private set; } = new();
    public IEnumerable<Item> Items => Potions.Concat(Utilities);

    // ---------- which mod fills which slots ----------
    static readonly List<(string mod, Func<IToolbeltEntity?> entity, string category, Func<bool> on)> s_managed = new();

    /// <summary>The category of fishing bait, which isn't in the toolbelt, for <see cref="Manage"/>.</summary>
    public const string Bait = "Bait";

    /// <summary>Says that a mod fills a skill's toolbelt slots of one category while <paramref name="on"/> is true, so
    /// other mods (Meow Remind) leave them to it. Call it once per mod and category.</summary>
    public static void Manage(string mod, Func<IToolbeltEntity?> entity, string category, Func<bool> on) =>
        s_managed.Add((mod, entity, category, on));

    /// <summary>The mod that fills this skill's slots of one category now ("Meow Farm"), or null.</summary>
    public static string? ManagedBy(object skill, string category) =>
        s_managed.FirstOrDefault(m => m.category == category && ReferenceEquals(m.entity(), skill) && m.on()).mod;

    // mod: the mod's name, and on: whether it is switched on (see ManagedBy). Null: other mods don't leave the slots to it.
    public ToolbeltLists(string mod, Func<bool>? on, ListDef potion, ListDef utility, Func<Game?> game, Func<IToolbeltEntity?> entity,
        Func<ToolbeltSettings> settings, Action<string> log)
    {
        if (on != null)
        {
            Manage(mod, entity, potion.SlotCategory, () => on() && settings().PotionsEnabled);
            Manage(mod, entity, utility.SlotCategory, () => on() && settings().UtilityEnabled);
        }
        _potion = potion;
        _utility = utility;
        _game = game;
        _entity = entity;
        _settings = settings;
        _log = log;
    }

    ToolbeltSettings S => _settings();

    /// <summary>On load: the items that fit the skill's Potion and Utility slots, and the settings' lists brought up
    /// to date (defaults the first time; items the game no longer has dropped; new ones added at the end, off).</summary>
    public void Opened()
    {
        Potions = ToolItems(_potion.SlotCategory);
        Utilities = ToolItems(_utility.SlotCategory);
        if (S.Defaults < 1) { ResetPotions(); ResetUtility(); S.Defaults = 1; }
        Merge(S.PotionOrder, S.PotionDisabled, Potions);
        Merge(S.UtilityOrder, S.UtilityDisabled, Utilities);
    }

    public void Clear()
    {
        Potions = new();
        Utilities = new();
    }

    public void ResetPotions() => (S.PotionOrder, S.PotionDisabled) = Defaults(_potion, Potions);
    public void ResetUtility() => (S.UtilityOrder, S.UtilityDisabled) = Defaults(_utility, Utilities);

    static (List<string> order, List<string> off) Defaults(ListDef def, List<Item> items)
    {
        List<Item> order = items.OrderByDescending(def.DefaultRank).ToList();
        if (def.GoesLast != null) order = order.Where(i => !def.GoesLast(i)).Concat(order.Where(def.GoesLast)).ToList();
        return (order.Select(i => i.Id).ToList(),
                items.Where(i => def.StartsOff?.Invoke(i) == true).Select(i => i.Id).ToList());
    }

    static void Merge(List<string> order, List<string> disabled, List<Item> items)
    {
        var ids = items.Select(i => i.Id).ToHashSet();
        order.RemoveAll(id => !ids.Contains(id));
        disabled.RemoveAll(id => !ids.Contains(id));
        foreach (Item i in items)
            if (!order.Contains(i.Id)) { order.Add(i.Id); disabled.Add(i.Id); }
    }

    // the skill's toolbelt slots of one category, in the game's order
    IEnumerable<ToolbeltSlot> Slots(string category) =>
        _entity()?.Toolbelt?.Config.ToolbeltSlots.Where(s => s.FitsType?.Category != null && Ids.Local(s.FitsType.Category.Id) == category)
        ?? Enumerable.Empty<ToolbeltSlot>();

    List<Item> ToolItems(string category)
    {
        if (_game() is not { } game) return new();
        var types = Slots(category).Select(s => s.FitsType).ToHashSet();
        return game.Data.GetDataRegistryOutput<Item>().GetAllObjects()
            .Where(i => Tool(i) is { } cap && types.Contains(cap.FitsInSlot)).ToList();
    }

    static ToolbeltCapability? Tool(Item item) =>
        item.Capabilities.TryGet<ToolbeltCapability>(out ToolbeltCapability? cap) ? cap : null;

    /// <summary>The total of one of the item's toolbelt bonuses (by the stat's name in the game's data), 0 if none.</summary>
    public static double Bonus(Item item, string stat) =>
        Tool(item)?.Bonuses?.Component.Where(c => c.Stat?.Name == stat).Sum(c => c.Value) ?? 0;

    // the skill's unlocked toolbelt slots of one category
    List<IActiveToolbeltSlot> OpenSlots(string category)
    {
        var slots = new List<IActiveToolbeltSlot>();
        if (_entity()?.Toolbelt is not { } belt) return slots;
        foreach (ToolbeltSlot slot in Slots(category))
            if (slot.UnlockRequirements?.AreMet != false && belt.TryGetActiveSlot(slot, out IActiveToolbeltSlot? active) && active != null)
                slots.Add(active);
        return slots;
    }

    /// <summary>How many Utility slots are unlocked.</summary>
    public int UtilitySlots => OpenSlots(_utility.SlotCategory).Count;

    /// <summary>What is in the Utility slots now.</summary>
    public IEnumerable<Item> EquippedUtility => OpenSlots(_utility.SlotCategory).Select(s => s.Equipped?.Item).OfType<Item>();

    /// <summary>The Utility items you have (equipped or in the bank) and may use.</summary>
    /// <param name="switchedOn">Only the ones switched on in the list.</param>
    public List<Item> OwnedUtility(bool switchedOn)
    {
        if (_entity()?.Toolbelt is not { } belt) return new();
        return Utilities.Where(i => (!switchedOn || !S.UtilityDisabled.Contains(i.Id)) && Tool(i)?.Requirements?.AreMet != false
            && (GameBank.Quantity(i) > 0 || belt.GetEquippedQuantity(i) > 0)).ToList();
    }

    static List<Item> Ordered(List<string> order, List<string> disabled, string priority, List<Item> items, Sort[] sorts)
    {
        var byId = items.ToDictionary(i => i.Id);
        var off = new HashSet<string>(disabled);
        List<Item> list = order.Where(id => !off.Contains(id) && byId.ContainsKey(id)).Select(id => byId[id]).ToList();
        Sort? sort = sorts.FirstOrDefault(p => p.Id == priority);
        if (sort?.Stat is string stat)   // stable: ties keep your order
            list = (sort.Lower ? list.OrderBy(i => Bonus(i, stat)) : list.OrderByDescending(i => Bonus(i, stat))).ToList();
        return list;
    }

    /// <summary>The items kept in the toolbelt (for the bank lock): every item switched on in a list that is on.</summary>
    public IEnumerable<Item> Needed()
    {
        if (S.PotionsEnabled) foreach (Item i in Ordered(S.PotionOrder, S.PotionDisabled, Custom, Potions, _potion.Sorts)) yield return i;
        if (S.UtilityEnabled) foreach (Item i in Ordered(S.UtilityOrder, S.UtilityDisabled, Custom, Utilities, _utility.Sorts)) yield return i;
    }

    /// <summary>Calls <paramref name="check"/> when a slot empties or one of the lists' items reaches the bank (so the
    /// next frame can call <see cref="Equip"/>), and locks needed items as they arrive. Returns the undo.</summary>
    public Action Watch(Action check)
    {
        var items = Items.ToHashSet();
        ToolbeltComponent? belt = _entity()?.Toolbelt;
        EventHandler<ToolbeltItemEventArgs> emptied = (_, _) => check();
        if (belt != null) belt.ItemUnequipped += emptied;
        Action<Item> gained = item =>
        {
            if (!items.Contains(item)) return;
            check();
            if (Needed().Contains(item)) GameBank.Lock(item);   // before Meow Sell (if installed) can sell it
        };
        GameBank.ItemGained += gained;
        return () =>
        {
            if (belt != null) belt.ItemUnequipped -= emptied;
            GameBank.ItemGained -= gained;
        };
    }

    /// <summary>Fills the slots of each list that is on, and locks the items the lists use in the bank.</summary>
    public void Equip()
    {
        if (_entity()?.Toolbelt == null) return;
        foreach (Item item in Needed()) GameBank.Lock(item);   // so Meow Sell (if installed) leaves them
        try
        {
            if (S.PotionsEnabled) Fill(_potion.SlotCategory, Ordered(S.PotionOrder, S.PotionDisabled, S.PotionPriority, Potions, _potion.Sorts));
            if (S.UtilityEnabled) Fill(_utility.SlotCategory, S.UtilityPriority == "auto" && _utility.Auto is { } auto
                ? auto(OwnedUtility(switchedOn: true), UtilitySlots)   // anything it leaves out is unequipped
                : Ordered(S.UtilityOrder, S.UtilityDisabled, S.UtilityPriority, Utilities, _utility.Sorts));
        }
        catch (Exception ex) { _log($"Could not fill the toolbelt: {ex.Message}"); }
    }

    // Fill one category's unlocked slots with the first items on the list you have (in the bank or already in a
    // slot). An item already in one of these slots stays where it is and gets the rest from the bank; the other
    // slots get the remaining items. A slot holding an item you switched off is emptied; otherwise a slot nothing
    // on the list can go in is left as it is.
    void Fill(string category, List<Item> ordered)
    {
        if (_entity() is not { } entity) return;
        ToolbeltComponent belt = entity.Toolbelt;
        List<IActiveToolbeltSlot> slots = OpenSlots(category);
        if (slots.Count == 0) return;

        List<Item> want = ordered
            .Where(i => Tool(i)?.Requirements?.AreMet != false && (GameBank.Quantity(i) > 0 || belt.GetEquippedQuantity(i) > 0))
            .Take(slots.Count).ToList();
        var free = new List<IActiveToolbeltSlot>();
        foreach (IActiveToolbeltSlot active in slots)
        {
            Item? current = active.Equipped?.Item;
            if (current != null && want.Remove(current)) Put(entity, current, active.Slot);   // tops it up from the bank
            else free.Add(active);
        }
        for (int i = 0; i < want.Count && i < free.Count; i++) Put(entity, want[i], free[i].Slot);
        for (int i = want.Count; i < free.Count; i++)
            if (free[i].Equipped?.Item is { } item && !ordered.Contains(item))
                entity.ToolbeltEquipping.UnequipSlot(free[i].Slot);   // the slot's unequip button
    }

    /// <summary>Puts the first of <paramref name="best"/> you have into one toolbelt slot (by the slot's id without
    /// its namespace, such as "MiningTool"), with the toolbelt's own equip button. Nothing happens when that item is
    /// already there or you have none of them. Returns whether the slot holds one of them afterwards.</summary>
    /// <param name="entity">The skill whose toolbelt it is.</param>
    /// <param name="slotId">The slot's id without its namespace.</param>
    /// <param name="best">The items wanted, best first.</param>
    /// <param name="all">Put in every one of the item in the bank, and top it up when it is already there (for
    /// items that are used up, like potions); otherwise one.</param>
    public static bool EquipFirst(IToolbeltEntity entity, string slotId, IEnumerable<Item> best, bool all = false)
    {
        ToolbeltSlot? slot = entity.Toolbelt?.Config.ToolbeltSlots.FirstOrDefault(s => Ids.Local(s.Id) == slotId);
        if (slot == null || slot.UnlockRequirements?.AreMet == false) return false;
        if (!entity.Toolbelt!.TryGetActiveSlot(slot, out IActiveToolbeltSlot? active) || active == null) return false;
        Item? current = active.Equipped?.Item;
        foreach (Item item in best)
        {
            if (ReferenceEquals(current, item))
            {
                if (all) Put(entity, item, slot);
                return true;
            }
            if (GameBank.Quantity(item) <= 0 || Tool(item)?.Requirements?.AreMet == false) continue;
            entity.ToolbeltEquipping.EquipItem(item, all ? GameBank.Quantity(item) : 1, slot);
            return true;
        }
        return false;
    }

    // The toolbelt's equip button, with everything of the item in the bank.
    static void Put(IToolbeltEntity entity, Item item, ToolbeltSlot slot)
    {
        int qty = GameBank.Quantity(item);
        if (qty > 0) entity.ToolbeltEquipping.EquipItem(item, qty, slot);
    }

    // ---------- the panel ----------
    /// <summary>The toolbelt lists: each with its icon, switch, priority, Reset button and icons, then a note.</summary>
    /// <param name="saved">Runs after every change.</param>
    /// <param name="redraw">Runs after a Reset.</param>
    /// <param name="columns">Icons per row.</param>
    /// <param name="tileSize">Icon size in pixels.</param>
    /// <param name="boxed">In a panel of its own (false: just the rows, for a window that has nothing else boxed).</param>
    /// <param name="sideBySide">The two lists next to each other, each under its own icon, rather than one above the
    /// other under one title.</param>
    /// <param name="utilityIcon">The utility list's icon (null: its first item's).</param>
    /// <param name="underPotions">Adds a mod's own rows under the potion list (Meow Runecraft's Runegrafter).</param>
    /// <param name="underUtility">Adds a mod's own rows under the utility list (Meow Runecraft's pickaxes).</param>
    public Control Panel(Action saved, Action redraw, int columns, int tileSize, bool boxed = true, bool sideBySide = false,
        Texture2D? utilityIcon = null, Action<VBoxContainer>? underPotions = null, Action<VBoxContainer>? underUtility = null)
    {
        ToolbeltSettings s = S;
        // only as wide as the lists, so the note under them wraps to their width and reads as theirs
        var box = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin };
        box.AddThemeConstantOverride("separation", 6);
        Control panel = box;
        if (boxed)
        {
            panel = Ui.CardPanel();
            panel.AddChild(Ui.Indent(box, 8, 6, 8, 8));
        }

        Texture2D? potionIcon = First(Potions, S.PotionOrder);
        utilityIcon ??= First(Utilities, S.UtilityOrder);
        if (!sideBySide)   // one title over both lists: [icon] Potions & [icon] Utility
        {
            var title = new HBoxContainer();
            title.AddThemeConstantOverride("separation", Ui.IconGap);
            title.AddChild(Ui.Icon(potionIcon, 32));
            title.AddChild(new Label { Text = $"{_potion.Name} &", VerticalAlignment = VerticalAlignment.Center });
            title.AddChild(Ui.Icon(utilityIcon, 32));
            title.AddChild(new Label { Text = _utility.Name, VerticalAlignment = VerticalAlignment.Center });
            box.AddChild(title);
        }

        VBoxContainer potions = box, utility = box;
        if (sideBySide)
        {
            var pair = new HBoxContainer();
            pair.AddThemeConstantOverride("separation", 24);
            box.AddChild(pair);
            potions = Column(pair);
            utility = Column(pair);
        }
        Row(potions, sideBySide ? potionIcon : null, _potion, s.PotionsEnabled, v => s.PotionsEnabled = v, s.PotionPriority, v => s.PotionPriority = v,
            s.PotionOrder, s.PotionDisabled, Potions, ResetPotions, saved, redraw, columns, tileSize);
        underPotions?.Invoke(potions);
        Row(utility, sideBySide ? utilityIcon : null, _utility, s.UtilityEnabled, v => s.UtilityEnabled = v, s.UtilityPriority, v => s.UtilityPriority = v,
            s.UtilityOrder, s.UtilityDisabled, Utilities, ResetUtility, saved, redraw, columns, tileSize);
        underUtility?.Invoke(utility);

        Label note = Ui.Dim("When no item with the chosen bonus is available, the custom order is used.");
        note.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        note.CustomMinimumSize = new Vector2(200, 0);
        box.AddChild(note);
        return panel;
    }

    static string Help(Sort s) => s.Help ?? (s.Stat == null ? $"{s.Label}: the first item you have, in the icons' order."
        : s.Lower ? $"{s.Label}: the item with the shortest interval." : $"{s.Label}: the item with the most of that bonus.");

    // The icon of a list's first item (in your order).
    static Texture2D? First(List<Item> items, List<string> order) =>
        (items.FirstOrDefault(i => i.Id == order.FirstOrDefault()) ?? items.FirstOrDefault())?.Icon;

    static VBoxContainer Column(HBoxContainer pair)
    {
        var column = new VBoxContainer();
        column.AddThemeConstantOverride("separation", 6);
        pair.AddChild(column);
        return column;
    }

    void Row(VBoxContainer box, Texture2D? icon, ListDef def, bool on, Action<bool> setOn, string priority, Action<string> setPriority,
        List<string> order, List<string> disabled, List<Item> items, Action reset, Action saved, Action redraw, int columns, int tileSize)
    {
        if (items.Count == 0) return;
        var head = new HBoxContainer();   // the list's icon (side by side), then its switch, priority and Reset
        head.AddThemeConstantOverride("separation", Ui.IconGap);
        if (icon != null) head.AddChild(Ui.Icon(icon, 32));
        box.AddChild(head);
        head.AddChild(PriorityRow.Make(def.Name, on, setOn,
            def.Sorts.Select(p => p.Label).ToList(), Array.FindIndex(def.Sorts, p => p.Id == priority),
            i => setPriority(def.Sorts[i].Id), reset, saved, redraw,
            string.Join("\n", def.Sorts.Select(Help)),
            checkWidth: 100));   // Potions and Utility line up

        var byId = items.ToDictionary(i => i.Id);
        box.AddChild(new PriorityIcons(order, disabled, id =>
            byId.TryGetValue(id, out Item? item) ? new PriorityIcons.Entry(id, item.Icon, Tooltip(item)) : null,
            saved, columns, tileSize).Root);
    }

    // An item's tooltip: its name, how many are in the bank, and how many are equipped.
    string Tooltip(Item item)
    {
        string text = ItemText.Tooltip(item);
        int equipped = _entity()?.Toolbelt?.GetEquippedQuantity(item) ?? 0;
        if (equipped > 0) text += $"\n{equipped:N0} equipped";
        return text;
    }
}
