using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;             // ActionComponent, ActionStartedEventArgs, ActionStoppedEventArgs
using GamesByMalcs.Melvor2.Components.CombatFood;          // IFoodEntity, FoodComponent, FoodCapability, FoodItem
using GamesByMalcs.Melvor2.Components.Equipment;           // EquipmentComponent, EquipmentCapability, ItemEquippedEventArgs
using GamesByMalcs.Melvor2.Components.Inventories;         // ItemQuantityChangedEventArgs
using GamesByMalcs.Melvor2.Components.ItemEquipping;       // BaseEquippingComponent, ItemHiddenEventArgs
using GamesByMalcs.Melvor2.Components.Loadouts;            // LoadoutComponent, ActiveLoadoutSlot
using GamesByMalcs.Melvor2.Components.Toolbelt;            // ToolbeltComponent, ToolbeltCapability, ToolbeltSlotType
using GamesByMalcs.Melvor2.Components.ToolbeltEquipping;   // IToolbeltEntity
using GamesByMalcs.Melvor2.Core;                           // ValueChangedEventArgs
using GamesByMalcs.Melvor2.Data.Items;                     // Item
using GamesByMalcs.Melvor2.Entities;                       // GameEntity
using GamesByMalcs.Melvor2.Entities.Combat;                // CombatEntity
using GamesByMalcs.Melvor2.Entities.Fishing;               // FishingEntity
using GamesByMalcs.Melvor2.Entities.Mining;                // MiningActionComponent
using GamesByMalcs.Melvor2.Entities.Thieving;              // ThievingEntity
using GamesByMalcs.Melvor2.GameMenus.Pages;              // PageNavigationOption
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowRemind;

/// <summary>
/// Meow Remind: tells you when you have food, a potion or a consumable you could be using, but aren't, and when you run
/// out of one. Every skill (and every combat loadout) has its own ticks. It only tells you: nothing is equipped or
/// selected for you. The skills, their items and the loadouts are read from the game, so ones added by a game update
/// show up by themselves, ticked. Slots another Meow mod fills are left to it. The pages are marked too
/// (MeowRemind.Marks.cs). Looks only after a game event (an action started, a slot emptied, an item ran out, ...).
/// Settings per character: mods\MeowRemind\settings.json.
/// </summary>
public partial class MeowRemind : IMod
{
    const string Title = "Meow Remind", Id = "meowremind";

    public sealed class Settings
    {
        public bool Enabled { get; set; }                      // the whole mod (Auto Remind), off until you turn it on
        public bool ShowNotifications { get; set; } = true;
        public bool ShowMarks { get; set; } = true;             // on the skill's page
        public List<string> SkillsOff { get; set; } = new();   // skill ids: no notices or marks for these
        public Dictionary<string, Dictionary<string, bool>> Choices { get; set; } = new();   // page id -> item id -> ticked; only what you changed
    }

    /// <summary>Items that share the same slots: a skill's potions, one type of consumable, or food.</summary>
    /// <param name="Kind">The window's heading it goes under.</param>
    /// <param name="Slot">The toolbelt slots they go in (null: not a toolbelt item).</param>
    /// <param name="Free">How many of those slots are unlocked and empty, whatever is in the others.</param>
    /// <param name="InUse">Whether an item is in use now.</param>
    /// <param name="Usable">Whether you meet an item's requirements.</param>
    sealed record Group(string Kind, ToolbeltSlotType? Slot, List<Item> Items, Func<int> Free, Func<Item, bool> InUse, Func<Item, bool> Usable)
    {
        public string? Category { get; init; } = Slot == null ? null : MeowRemind.Category(Slot);   // what another mod says it fills
        public bool Ticked { get; init; } = true;   // how its items start out
        public Func<Item, bool> IsHidden { get; init; } = _ => false;   // hidden by you in the game's own list
    }

    /// <param name="Actions">What you start and stop; none for Farming and Ranching, which always run.</param>
    sealed record Skill(GameEntity Entity, string Id, string Name, Texture2D? Icon, List<ActionComponent> Actions, LoadoutComponent? Loadouts, List<Group> Groups);

    /// <summary>One icon of the window: a skill. Id: where its choices are kept.</summary>
    sealed record Page(string Id, string Name, Skill Skill);

    const string Potions = "Potions", Consumables = "Consumables", Food = "Food";
    static readonly (string kind, string icon)[] Kinds =
    {
        (Potions, "res://Assets/Icons/Combat/PotionEmpty.png"),
        (Consumables, "res://Assets/Icons/Combat/UtilityEmpty.png"),
        (Food, "res://Assets/Icons/Cooking.png"),
    };

    ModContext _ctx = null!;
    CharacterSettings<Settings> _store = null!;
    Settings _settings = new();
    Game? _game;
    List<Skill> _skills = new();
    Dictionary<Item, int>? _itemOrder;   // worked out once per character
    volatile HashSet<Item> _watched = new();   // every item on a page (replaced, never changed: the game's offline thread reads it)
    readonly List<Action> _unhook = new();

    /// <summary>What was seen at the last look at a running skill; forgotten when it stops or the loadout is swapped.</summary>
    sealed class Seen
    {
        public string Setup = "";   // SetupNow then
        public readonly HashSet<Group> Told = new(ReferenceEqualityComparer.Instance);   // told once, until its slots are full
        public List<(Group group, Item item)> Used = new();
    }
    readonly Dictionary<string, Seen> _seen = new();   // by skill id

    // Meow Idle and Meow Runecraft start skills again and again by themselves: what you were told the last time isn't
    // told again then, only when you start the skill.
    readonly Dictionary<string, Seen> _before = new();          // by skill id, from when it stopped
    readonly HashSet<ActionComponent> _autoStarted = new(ReferenceEqualityComparer.Instance);   // last started by a mod
    readonly List<(Skill skill, List<(Group group, Item item)> used)> _beforeOffline = new();

    // What crafting skills made (item -> the action that made it). You'll likely equip it yourself, so there is no
    // notice about it until you move on to something else.
    readonly Dictionary<Item, ActionComponent> _made = new(ReferenceEqualityComparer.Instance);

    // Set by the game's events. The look itself comes a moment later, so a mod that refills the slot or starts
    // the next action (Meow Farm, Meow Ranch, Meow Runecraft) goes first.
    const int SettleFrames = 15;
    volatile bool _check;
    bool _justOpened;   // the first look after a character opens
    int _settle;

    // ui
    IWin? _win;
    Texture2D? _icon;
    Label? _pageName;               // the shown page's name
    const int TileSize = 40;        // skills and items alike, so an item row is as many icons wide as there are skills
    HBoxContainer? _skillGrid;      // one icon per page
    readonly List<(Page page, Button tile)> _pageTiles = new();
    List<Page> _pages = new();      // as listed in the dropdown
    string? _pageId;
    VBoxContainer? _list;
    ScrollContainer? _scroll;
    readonly CheckBoxes _checks = new();

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        _store = new CharacterSettings<Settings>(ctx.Directory);
        ctx.Frame += OnFrame;
        GameSession.Opened += OnCharacterOpened;
        GameSession.Closed += OnCharacterClosed;
        GameSession.OfflineStarted += _ => BeforeOffline();
        GameSession.OfflineEnded += _ => AfterOffline();

        MeowcoreApi.RegisterFeature(Id, Title, "Reminds you to use your food, potions and consumables.",
            icon: () => _icon,
            open: ShowWindow,
            enabled: () => _settings.Enabled && (_settings.ShowNotifications || _settings.ShowMarks));
        MeowcoreApi.AddKey(ctx, Title, ShowWindow, Key.F7);   // F7 opens and closes the window (changeable in F1)
    }

    // Runs every frame, but only acts on the flag the game's events set.
    void OnFrame()
    {
        if (_game == null || _broken || GameAccess.IsComputingOffline) return;   // kept until the offline catch-up ends
        try
        {
            if (_check) { _check = false; _settle = SettleFrames; return; }
            if (_settle > 0 && --_settle == 0) CheckAll();
        }
        catch (Exception ex) { Failed("look", ex); }
    }

    // ================= staying out of the game's way =================
    // Meow Remind only reads the game; it never changes it. Whatever an update breaks only stops Meow Remind:
    // each part is tried on its own, the game's events reach it through Safe, and after MaxFailures errors it stops
    // altogether until the game restarts. Each error is logged once.
    const int MaxFailures = 20;
    int _failures;
    bool _broken;
    readonly HashSet<string> _logged = new();

    void Failed(string what, Exception ex)
    {
        try
        {
            if (_logged.Add(what)) _ctx.Log($"Could not {what} (game updated?): {ex.GetBaseException().Message}");
            if (++_failures < MaxFailures || _broken) return;
            _broken = true;
            _ctx.Log("Too many errors: Meow Remind stops until the game restarts.");
            MainThread.Post(() => { Unhook(); MeowcoreApi.SetAlert(Id, false); });
        }
        catch { }   // never into the game
    }

    // A handler for one of the game's events that never throws into the game. Its body is a method of its own, so even
    // a member an update removed only fails in here.
    EventHandler<T> Safe<T>(string what, EventHandler<T> handler) => (sender, e) =>
    {
        if (_broken) return;
        try { handler(sender, e); }
        catch (Exception ex) { Failed(what, ex); }
    };

    void Unhook()
    {
        foreach (Action undo in _unhook)
            try { undo(); } catch { }   // one that fails doesn't keep the others hooked
        _unhook.Clear();
    }

    void OnCharacterOpened(Game game)
    {
        _game = game;
        _settings = _store.Load(game);
        _settings.Choices ??= new();
        _settings.SkillsOff ??= new();
        _icon ??= Ui.LoadTexture("res://Assets/Icons/GreenTickbox_64.png");
        _skills = LoadSkills(game);
        foreach (Skill skill in _skills.Where(s => s.Loadouts != null)) MergeStyles(skill);
        _watched = _skills.SelectMany(s => s.Groups).SelectMany(g => g.Items).ToHashSet<Item>(ReferenceEqualityComparer.Instance);
        Try("watch your actions", () =>
        {
            ActiveActionManager actions = game.ActionManager;
            EventHandler<ActionStartedEventArgs> started = Safe<ActionStartedEventArgs>("see an action start", (_, e) =>
            {
                lock (_autoStarted) { if (AutoStart.Active) _autoStarted.Add(e.Action); else _autoStarted.Remove(e.Action); }
                _check = true;
            });
            EventHandler<ActionStoppedEventArgs> stopped = (_, _) => Changed();
            actions.ActionStarted += started;
            actions.ActionStopped += stopped;
            _unhook.Add(() => { actions.ActionStarted -= started; actions.ActionStopped -= stopped; });
        });
        Try("watch the bank", () =>
        {
            if (GameBank.Entity is not { } bank) return;
            // only when one of the items arrives or runs out, not for every one gained or used
            EventHandler<ItemQuantityChangedEventArgs> changed = Safe<ItemQuantityChangedEventArgs>("see the bank change", (_, e) =>
            {
                if ((e.OldValue <= 0) != (e.NewValue <= 0) && _watched.Contains(e.Item)) Changed();
                // or when there get to be too few, or enough again, of a rune your spell uses
                if (_runes.TryGetValue(e.Item, out int needed) && (e.OldValue < needed) != (e.NewValue < needed)) Changed();
            });
            bank.Inventory.ItemQuantityChanged += changed;
            _unhook.Add(() => bank.Inventory.ItemQuantityChanged -= changed);
        });
        FindPages();
        _justOpened = true;
        _check = true;
    }

    void OnCharacterClosed(Game game)
    {
        if (_win is { Valid: true, Visible: true }) _win.Close();   // saves under the character it belongs to
        Unhook();
        _seen.Clear();
        _before.Clear();
        lock (_autoStarted) _autoStarted.Clear();
        _beforeOffline.Clear();
        lock (_made) _made.Clear();
        ForgetPages();
        MeowcoreApi.SetAlert(Id, false);
        _skills = new();
        _itemOrder = null;
        _agility = null;
        _cooking = null;
        _usedIn.Clear();
        _starts.Clear();
        _pages = new();
        _check = false;
        _settle = 0;
        _game = null;
    }

    void SaveSettings()
    {
        if (_game != null) _store.Save(_game, _settings);
    }

    // A part of the game an update changed only stops what needs it.
    void Try(string what, Action action)
    {
        try { action(); }
        catch (Exception ex) { Failed(what, ex); }
    }

    // ================= what can be used where =================
    List<Skill> LoadSkills(Game game)
    {
        var skills = new List<Skill>();
        List<Item> items = game.Data.GetDataRegistryOutput<Item>().GetAllObjects().Where(i => !IsQuestOnly(i)).ToList();
        foreach (GameEntity entity in game.Entities.GetAllObjects())
        {
            var groups = new List<Group>();
            if (entity is IToolbeltEntity belt) Try($"read {entity.Id}'s toolbelt", () => AddToolbelt(groups, belt.Toolbelt, belt.ToolbeltEquipping, items, entity is ThievingEntity));
            if (entity is FishingEntity fishing) Try("read the baits", () => AddBait(groups, fishing));
            if (entity is CombatEntity fighter) Try("read the equipment", () => AddEquipment(groups, fighter.Equipment, fighter.ItemEquipping, items));
            if (entity is IFoodEntity eater) Try($"read {entity.Id}'s food", () => AddFood(groups, eater.Food, items));
            if (groups.Count == 0) continue;

            LoadoutComponent? loadouts = null;
            if (entity is CombatEntity combat) Try("read the loadouts", () =>
            {
                LoadoutComponent l = combat.Loadouts;
                EventHandler<ValueChangedEventArgs<ActiveLoadoutSlot>> swapped = (_, _) => Changed();
                WatchCombat(combat);
                l.CurrentLoadoutChanged += swapped;
                _unhook.Add(() => l.CurrentLoadoutChanged -= swapped);
                loadouts = l;
            });
            List<ActionComponent> actions = entity.Components.Values.OfType<ActionComponent>().ToList();
            if (actions.FirstOrDefault(a => IsCrafting(a) || a is MiningActionComponent) is { } used)
                foreach (Item item in groups.Where(g => g.Slot != null).SelectMany(g => g.Items)) _usedIn[item] = used;
            foreach (ActionComponent action in actions.Where(IsCrafting)) Try($"watch {entity.Id}", () => { WatchMade(action); WatchChange(action, "CreatingRecipeChanged"); });
            Try($"watch {entity.Id}'s level", () => WatchSkilling(entity));
            skills.Add(new Skill(entity, entity.Id, entity.DisplayName.Text, Ui.LoadTexture(entity.IconPath),
                actions, loadouts, groups));
        }
        return skills.OrderBy(s => s.Loadouts == null).ThenBy(s => s.Name).ToList();   // combat first
    }

    // Any skill that makes items from others (Herblore, Cooking, Crafting, ...): they share a base class.
    static bool IsCrafting(ActionComponent action)
    {
        for (Type? t = action.GetType(); t != null; t = t.BaseType)
            if (t.Name.StartsWith("CraftingActionComponent")) return true;
        return false;
    }

    void WatchMade(ActionComponent action)
    {
        EventHandler<ItemAddedEventArgs> added = Safe<ItemAddedEventArgs>("see what was made", (_, e) => { if (_watched.Contains(e.Item)) lock (_made) _made[e.Item] = action; });
        action.Inventory.ItemAdded += added;
        _unhook.Add(() => action.Inventory.ItemAdded -= added);
    }

    // The toolbelt's potions, and every other item it uses up (utilities, tools, catalysts, ...), by slot type.
    // Dying while thieving costs you some of what a slot holds, so its consumables start off. So do the sightings logs,
    // which only do something on their own rocks.
    void AddToolbelt(List<Group> groups, ToolbeltComponent belt, BaseEquippingComponent list, List<Item> items, bool thieving)
    {
        foreach (var slots in belt.Config.ToolbeltSlots.GroupBy(s => s.FitsType))
        {
            ToolbeltSlotType type = slots.Key;
            string category = Category(type);
            bool potion = category == "Potion";
            List<Item> fits = items.Where(i => Tool(i) is { } cap && ReferenceEquals(cap.FitsInSlot, type)
                                               && (potion || cap.ConsumesOn is { Count: > 0 })).ToList();
            if (fits.Count == 0) continue;
            List<ToolbeltSlot> own = slots.ToList();
            groups.Add(new Group(potion ? Potions : Consumables, type, fits,
                () => own.Count(s => s.UnlockRequirements?.AreMet != false && belt.TryGetActiveSlot(s, out IActiveToolbeltSlot? active) && active is { Equipped: null }),
                belt.IsItemEquipped,
                i => Tool(i)?.Requirements?.AreMet != false && HelpsNow(i)) { Ticked = potion || (!thieving && category != "SightingsLog"), IsHidden = list.IsItemHidden });
        }
        WatchHidden(list);
        EventHandler<ToolbeltItemEventArgs> changed = (_, _) => Changed();
        belt.ItemEquipped += changed;
        belt.ItemUnequipped += changed;
        _unhook.Add(() => { belt.ItemEquipped -= changed; belt.ItemUnequipped -= changed; });
    }

    // Combat equipment that is used up (lit lanterns).
    void AddEquipment(List<Group> groups, EquipmentComponent equipment, BaseEquippingComponent list, List<Item> items)
    {
        foreach (Item item in items)   // arrows, bolts (thrown weapons are their own ammo)
            if (Gear(item) is { AmmoType: { } ammo } gear && !item.Capabilities.TryGet<WeaponCapability>(out _)) _ammoSlots[ammo] = gear.Type;
        foreach (var fits in items.Where(i => Gear(i)?.ConsumesOn is { Count: > 0 }).GroupBy(i => Gear(i)!.Type))
        {
            EquipmentType type = fits.Key;
            groups.Add(new Group(Consumables, null, fits.ToList(),
                () => equipment.GetSlotsForType(type).Count(s => s.IsEmpty && !s.IsOccupied),   // occupied: by a two-handed weapon
                equipment.IsItemEquipped,
                i => Gear(i)?.Requirements?.AreMet != false && HelpsNow(i)) { IsHidden = list.IsItemHidden });
        }
        WatchHidden(list);
        EventHandler<ItemEquippedEventArgs> changed = (_, _) => Changed();
        equipment.ItemEquipped += changed;
        equipment.ItemUnequipped += changed;
        _unhook.Add(() => { equipment.ItemEquipped -= changed; equipment.ItemUnequipped -= changed; });
    }

    // Bait and food stay in the bank, and stay selected when they run out.
    void AddBait(List<Group> groups, FishingEntity fishing)
    {
        var bait = fishing.BaitComponent;
        groups.Add(new Group(Consumables, null, bait.BaitItems.ToList(), () => Chosen(bait.SelectedBait) ? 0 : 1,
            i => ReferenceEquals(bait.SelectedBait, i) && GameBank.Quantity(i) > 0, _ => true) { Category = ToolbeltLists.Bait });
        EventHandler<ValueChangedEventArgs<Item>> changed = (_, _) => Changed();
        bait.SelectedBaitChanged += changed;
        _unhook.Add(() => bait.SelectedBaitChanged -= changed);
    }

    void AddFood(List<Group> groups, FoodComponent food, List<Item> items)
    {
        // what has bonuses for another skill (sushi: Thieving, soup: Agility) is left out
        List<Item> foods = items.Where(i => Meal(i) is { } meal && (meal.Bonuses is not { } bonuses || ReferenceEquals(bonuses.Component, food))).OrderByDescending(i => Meal(i)!.BaseHealing).ToList();
        groups.Add(new Group(Food, null, foods, () => Chosen(food.SelectedFood?.Item) ? 0 : 1,
            i => ReferenceEquals(food.SelectedFood?.Item, i) && GameBank.Quantity(i) > 0, _ => true) { IsHidden = food.IsItemHidden });
        EventHandler<ItemHiddenEventArgs> hidden = (_, _) => Changed();
        food.ItemHidden += hidden;
        _unhook.Add(() => food.ItemHidden -= hidden);
        EventHandler<ValueChangedEventArgs<FoodItem>> changed = (_, _) => Changed();
        food.SelectedFoodChanged += changed;
        _unhook.Add(() => food.SelectedFoodChanged -= changed);
    }

    // An item hidden or shown again in the game's equip list.
    void WatchHidden(BaseEquippingComponent list)
    {
        EventHandler<ItemHiddenEventArgs> hidden = (_, _) => Changed();
        list.ItemHidden += hidden;
        _unhook.Add(() => list.ItemHidden -= hidden);
    }

    static bool Chosen(Item? item) => item is not null && GameBank.Quantity(item) > 0;

    static string Category(ToolbeltSlotType type) => type.Category != null ? Ids.Local(type.Category.Id) : "";

    static ToolbeltCapability? Tool(Item item) => item.Capabilities.TryGet<ToolbeltCapability>(out ToolbeltCapability? cap) ? cap : null;
    static EquipmentCapability? Gear(Item item) => item.Capabilities.TryGet<EquipmentCapability>(out EquipmentCapability? cap) ? cap : null;
    static FoodCapability? Meal(Item item) => item.Capabilities.TryGet<FoodCapability>(out FoodCapability? cap) ? cap : null;

    // ================= pages (one per skill) =================
    // For notices: "Combat: Ranged", from your weapon.
    string NameNow(Skill skill) => StyleNow(skill) is { } style ? $"{skill.Name}: {style}" : skill.Name;

    // What you're set up as: another loadout or attack style counts as a fresh start for the notices.
    string SetupNow(Skill skill) => $"{skill.Id}/{skill.Loadouts?.CurrentLoadout?.Data.Id}/{StyleNow(skill)}";

    // Combat's choices were once kept per attack style ("<combat id>/Ranged"): put together, on if any of them was on.
    void MergeStyles(Skill skill)
    {
        foreach (string style in Styles)
        {
            if (!_settings.Choices.Remove($"{skill.Id}/{style}", out Dictionary<string, bool>? old) || old == null) continue;
            if (!_settings.Choices.TryGetValue(skill.Id, out Dictionary<string, bool>? own) || own == null) _settings.Choices[skill.Id] = own = new();
            foreach (var (item, on) in old) own[item] = on || (own.TryGetValue(item, out bool other) && other);
        }
    }

    static bool Running(Skill skill) => skill.Actions.Count == 0 || skill.Actions.Any(a => a.IsStarted);

    // Your choice, or how the item starts out.
    bool IsTicked(string page, Group group, Item item) =>
        _settings.Choices.TryGetValue(page, out Dictionary<string, bool>? own) && own != null && own.TryGetValue(item.Id, out bool on) ? on : group.Ticked && StartsOn(item);

    bool SkillOn(Skill skill) => !_settings.SkillsOff.Contains(skill.Id);   // its own switch

    bool IsOn(Skill skill) => _settings.Enabled && SkillOn(skill);

    // Ticked, and not hidden in the game's own list.
    bool IsWanted(string page, Group group, Item item) => IsTicked(page, group, item) && !group.IsHidden(item);

    // The Meow mod that fills the group's slots by itself now ("Meow Farm"), or null.
    static string? Manager(Skill skill, Group group) =>
        group.Category == null ? null : ToolbeltLists.ManagedBy(skill.Entity, group.Category);

    // ================= the check =================
    void CheckAll()
    {
        if (_game == null) return;
        ForgetMade();
        if (_settings.ShowNotifications)
            foreach (Skill skill in _skills)
                Try($"check {skill.Name}", () => CheckSkill(skill));
        _justOpened = false;
        UpdateMarks();
    }

    // The group's ticked items you have and could be using: none while its slots are full, another mod
    // fills them, or for what you are making right now.
    List<Item> Missing(Skill skill, string page, Group group)
    {
        var none = new List<Item>();
        if (Manager(skill, group) != null) return none;
        if (group.Free() <= 0) return none;
        return group.Items.Where(i => GameBank.Quantity(i) > 0 && IsWanted(page, group, i) && !group.InUse(i) && group.Usable(i) && !BeingMade(i)).ToList();
    }

    // Nothing to remind about: the slots are full, or every ticked item is in use.
    bool IsSettled(string page, Group group) => group.Free() <= 0 || group.Items.All(i => group.InUse(i) || !IsWanted(page, group, i));

    // The ticked items in use now (leaving out what another mod keeps filled).
    List<(Group group, Item item)> Used(Skill skill, string page) =>
        skill.Groups.Where(g => Manager(skill, g) == null)
            .SelectMany(g => g.Items.Where(i => g.InUse(i) && IsWanted(page, g, i)).Select(i => (g, i))).ToList();

    // Used up, and nothing else has taken its place.
    static List<Item> RanOut(List<(Group group, Item item)> before) =>
        before.Where(u => GameBank.Quantity(u.item) <= 0 && !u.group.InUse(u.item) && u.group.Free() > 0).Select(u => u.item).Distinct().ToList();

    void CheckSkill(Skill skill)
    {
        if (!IsOn(skill)) { _seen.Remove(skill.Id); return; }
        _seen.TryGetValue(skill.Id, out Seen? seen);
        string setup = SetupNow(skill);
        if (seen != null && seen.Setup == setup) NotifyRanOut($"{NameNow(skill)} ran out of:", RanOut(seen.Used));   // also when that stopped you
        if (!Running(skill))
        {
            if (_seen.Remove(skill.Id) && seen != null) _before[skill.Id] = seen;
            return;   // told again when you start it again
        }
        if (seen == null || seen.Setup != setup)
        {
            _seen[skill.Id] = seen = new Seen { Setup = setup };
            if (StartedByMod(skill) && _before.TryGetValue(skill.Id, out Seen? last) && last.Setup == setup) seen.Told.UnionWith(last.Told);
        }
        seen.Used = Used(skill, skill.Id);

        var missing = new List<List<Item>>();
        foreach (Group group in skill.Groups)
        {
            if (IsSettled(skill.Id, group)) { seen.Told.Remove(group); continue; }
            List<Item> unused = Missing(skill, skill.Id, group).Where(i => !JustMade(i)).ToList();
            if (unused.Count > 0 && seen.Told.Add(group)) missing.Add(unused);
        }
        if (missing.Count > 0 && !_justOpened) NotifyMissing(skill, missing);   // quiet on loading in: told when you start a skill
    }

    bool StartedByMod(Skill skill)
    {
        lock (_autoStarted) return skill.Actions.Any(a => a.IsStarted && _autoStarted.Contains(a));
    }

    // ---- what you're making ----
    bool BeingMade(Item item)
    {
        lock (_made) return _made.TryGetValue(item, out ActionComponent? by) && by.IsStarted;
    }

    // Made by what you're doing, or by what you last did while you haven't started anything else.
    bool JustMade(Item item)
    {
        lock (_made) return _made.ContainsKey(item);
    }

    // Something else was started: what the last action made counts like any other item again.
    void ForgetMade()
    {
        if (_game?.ActionManager.HasActiveAction != true) return;
        lock (_made)
            foreach (Item item in _made.Where(m => !m.Value.IsStarted).Select(m => m.Key).ToList()) _made.Remove(item);
    }

    // ---- offline progress: one notice for everything that ran out ----
    void BeforeOffline()
    {
        _beforeOffline.Clear();
        if (_game == null) return;
        foreach (Skill skill in _skills.Where(s => IsOn(s) && Running(s)))
            Try($"check {skill.Name}", () =>
            {
                _beforeOffline.Add((skill, Used(skill, skill.Id)));
            });
    }

    void AfterOffline()
    {
        if (_game == null) return;
        var lines = new List<string>();
        foreach (var (skill, used) in _beforeOffline)
            Try($"check {skill.Name}", () =>
            {
                List<Item> gone = RanOut(used);
                if (gone.Count > 0) lines.Add($"{RecentEvents.Escape(skill.Name)}: {string.Join(", ", gone.Select(Named))}");
                if (_seen.TryGetValue(skill.Id, out Seen? seen)) seen.Used.RemoveAll(u => gone.Contains(u.item));   // told here
            });
        _beforeOffline.Clear();
        _check = true;
        if (lines.Count > 0 && _settings.ShowNotifications) Post("Ran out while you were away:", lines, _icon);
    }

    // ================= notifications =================
    static string Named(Item item) => RecentEvents.ItemIcon(item) + RecentEvents.Escape(ItemText.Name(item, 1));

    void NotifyRanOut(string head, List<Item> items)
    {
        if (items.Count > 0) Post(head, items.Select(Named), items[0].Icon);
    }

    // "Mining could be using:" and a few of each kind, with how many are in the bank
    void NotifyMissing(Skill skill, List<List<Item>> missing)
    {
        const int each = 2;
        List<(Item item, long qty)> shown = missing.SelectMany(g => g.Take(each)).Select(i => (i, (long)GameBank.Quantity(i))).ToList();
        int more = missing.Sum(g => g.Count) - shown.Count;
        string head = $"{NameNow(skill)} could be using:";
        if (!RecentEvents.Post(_game!, Title, RecentEvents.Escape(head), skill.Icon, shown, more, _ctx.Log))
            Ui.Toast(head, skill.Icon, shown, more);
    }

    void Post(string head, IEnumerable<string> lines, Texture2D? icon)
    {
        if (!RecentEvents.Post(_game!, Title, RecentEvents.Escape(head) + "\n" + string.Join("\n", lines), icon, log: _ctx.Log))
            Ui.Toast(head, icon);
    }

    // ================= the window =================
    void ShowWindow()
    {
        if (_game == null) return;
        if (_win is not { Valid: true }) BuildWindow();
        FillPages();
        _checks.Refresh();   // Enabled is the shown page's
        ShowPage();
        MeowcoreApi.CloseMenu();
        _win!.Open();
    }

    void OnWindowClosed()
    {
        SaveSettings();
        _check = true;
    }

    void BuildWindow()
    {
        IWin win = Ui.MakeWindow(Title, 0, OnWindowClosed);   // as wide as the row of skill icons
        win.SetIcon(_icon);
        _win = win;
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 10);

        _checks.Clear();
        // the whole mod's switches, then the skill and its own
        HBoxContainer top = Row(body);
        top.AddChild(_checks.Add("Auto Remind", () => _settings.Enabled, v => { _settings.Enabled = v; SaveSettings(); DimList(); UpdateMarks(); }));
        top.AddChild(_checks.Add("Show notifications", () => _settings.ShowNotifications, v => { _settings.ShowNotifications = v; SaveSettings(); }));
        top.AddChild(_checks.Add("Show red marks", () => _settings.ShowMarks, v => { _settings.ShowMarks = v; SaveSettings(); UpdateMarks(); })
            .Tip("Puts a red mark on empty slots, food and the Meow Core button when you have an item you could be using."));

        // pick a skill by its icon, all in one row
        _skillGrid = new HBoxContainer();
        _skillGrid.AddThemeConstantOverride("separation", 4);
        body.AddChild(Ui.Indent(_skillGrid, 8));

        HBoxContainer pick = Row(body);
        _pageName = Ui.Text("");
        pick.AddChild(_pageName);
        pick.AddChild(_checks.Add("Remind for this skill", () => ShownPage() is { } p && SkillOn(p.Skill), on =>   // all loadouts, for combat
        {
            if (ShownPage() is not { } page) return;
            _settings.SkillsOff.Remove(page.Skill.Id);
            if (!on) _settings.SkillsOff.Add(page.Skill.Id);
            SaveSettings();
            FillPages();
            DimList();
            UpdateMarks();
        }));

        // as high as its list, up to a limit, then it scrolls
        _scroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _list = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _list.AddThemeConstantOverride("separation", 8);
        MarginContainer inner = Ui.Indent(_list, 8, 0, 16, 0);
        inner.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _scroll.AddChild(inner);
        ScrollContainer scroll = _scroll;
        inner.MinimumSizeChanged += () => scroll.CustomMinimumSize = new Vector2(0, Math.Min(inner.GetCombinedMinimumSize().Y, 460));
        body.AddChild(_scroll);

        var actions = new HBoxContainer();
        actions.AddThemeConstantOverride("separation", 6);
        body.AddChild(actions);
        actions.AddChild(Ui.Btn("Select all", () => SetAll(true)));
        actions.AddChild(Ui.Btn("Clear", () => SetAll(false)));
        body.AddChild(Ui.Hint("Notifies you when an item would be useful right now but you aren't using it, or when you run out of it. Does not swap for you, only sends notifications. Items you've hidden in the game aren't shown."));
    }

    static HBoxContainer Row(VBoxContainer body)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 16);
        body.AddChild(Ui.Indent(row, 8));
        return row;
    }

    // One icon per skill, on the page last picked; the first time, on what you're doing.
    void FillPages()
    {
        if (_skillGrid == null || _pageName == null) return;
        _pages = InSidebarOrder(_skills).Select(s => new Page(s.Id, s.Name, s)).ToList();
        if (_pages.All(p => p.Id != _pageId))
        {
            Skill? doing = _skills.FirstOrDefault(s => s.Actions.Any(a => a.IsStarted));
            _pageId = doing?.Id ?? _pages.FirstOrDefault()?.Id;
        }

        // the shown one green, skills turned off faded, a red mark where something could be used
        foreach (Node old in _skillGrid.GetChildren()) { _skillGrid.RemoveChild(old); old.QueueFree(); }
        _missing.Clear();
        _pageTiles.Clear();
        foreach (Page page in _pages)
        {
            var tile = new Button { ToggleMode = true, ButtonPressed = page.Id == _pageId, CustomMinimumSize = new Vector2(TileSize, TileSize) }
                .Tip(SkillOn(page.Skill) ? page.Name : page.Name + " (off)");
            Ui.StyleToggle(tile);
            TextureRect pic = PriorityIcons.TileIcon(tile, page.Skill.Icon);
            if (!SkillOn(page.Skill)) pic.Modulate = new Color(1, 1, 1, 0.45f);
            string id = page.Id;
            tile.Pressed += () => { _pageId = id; FillPages(); _checks.Refresh(); ShowPage(); };
            _skillGrid.AddChild(tile);
            _pageTiles.Add((page, tile));
            Ui.Mark(tile, PageMissing(page));
        }
        _pageName.Text = ShownPage()?.Name ?? "";
    }

    // Combat first (it isn't in the sidebar), then as in the game's sidebar, also when you've moved skills around in it.
    List<Skill> InSidebarOrder(List<Skill> skills)
    {
        var place = new Dictionary<string, int>();
        Try("read the sidebar", () =>
        {
            foreach (PageNavigationOption option in _game!.Layout.Sidebar.Options)
                if (option.Entity is { } entity) place.TryAdd(entity.Id, place.Count);
        });
        return skills.OrderBy(s => s.Loadouts == null).ThenBy(s => place.GetValueOrDefault(s.Id, int.MaxValue)).ToList();
    }

    // The order of the game's item log, which is also the bank's default sort.
    Dictionary<Item, int> ItemOrder()
    {
        if (_itemOrder != null) return _itemOrder;
        var order = new Dictionary<Item, int>(ReferenceEqualityComparer.Instance);
        Try("read the item order", () =>
        {
            if (GameBank.Entity?.Inventory.ItemCompletion is not { } log) return;
            foreach (Item item in log.ItemDisplayOrder) order.TryAdd(item, order.Count);
        });
        return _itemOrder = order;
    }

    // Marked like the game's pages.
    bool PageMissing(Page page) => page.Skill.Groups.Any(g => IsMissing(page.Skill, g));

    Page? ShownPage() => _pages.FirstOrDefault(p => p.Id == _pageId);

    // Gray while the mod or the skill is off (the icons can still be changed).
    void DimList()
    {
        if (_list != null && ShownPage() is { } page) _list.Modulate = new Color(1, 1, 1, IsOn(page.Skill) ? 1f : 0.5f);
    }

    // The page's items you have ever found and haven't hidden in the game, as icons under Potions, Consumables and Food
    // (faded: none left). The rest show up once you find them.
    void ShowPage()
    {
        if (_list == null) return;
        foreach (Node old in _list.GetChildren()) { _list.RemoveChild(old); old.QueueFree(); }
        if (_scroll != null) _scroll.ScrollVertical = 0;
        if (_pages.FirstOrDefault(p => p.Id == _pageId) is not { } page) return;

        DimList();
        foreach (var (kind, icon) in Kinds)
        {
            var shown = page.Skill.Groups.Where(g => g.Kind == kind)
                .SelectMany(g => g.Items.Where(i => !g.IsHidden(i) && (GameBank.IsFound(i) || GameBank.Quantity(i) > 0 || g.InUse(i))).Select(i => (group: g, item: i)))
                .OrderBy(x => ItemOrder().GetValueOrDefault(x.item, int.MaxValue)).ToList();
            if (shown.Count == 0) continue;
            // potions and consumables: the section's first item as its icon
            VBoxContainer box = Ui.Section(_list, (kind == Food ? null : shown[0].item.Icon) ?? Ui.LoadTexture(icon), kind);
            // what another mod fills goes last, grayed out, under that mod's name
            foreach (var part in shown.GroupBy(x => Manager(page.Skill, x.group) ?? "").OrderBy(g => g.Key))
            {
                if (part.Key.Length > 0) box.AddChild(Ui.Dim($"Managed by {part.Key}"));
                box.AddChild(Icons(page.Id, part.ToList(), managed: part.Key.Length > 0));
            }
        }
        if (_list.GetChildCount() == 0) _list.AddChild(Ui.Dim("You haven't found anything for this yet."));
    }

    // Click an icon to turn it off (gray) or on (green).
    Control Icons(string page, List<(Group group, Item item)> shown, bool managed)
    {
        var byId = shown.ToDictionary(x => x.item.Id);
        List<string> off = shown.Where(x => !IsTicked(page, x.group, x.item)).Select(x => x.item.Id).ToList();
        Control icons = new PriorityIcons(shown.Select(x => x.item.Id).ToList(), off,
            id => new PriorityIcons.Entry(id, byId[id].item.Icon, ItemText.Tooltip(byId[id].item), Dim: !byId[id].group.InUse(byId[id].item) && GameBank.Quantity(byId[id].item) <= 0),
            () =>
            {
                foreach (var (group, item) in shown)
                    if (IsTicked(page, group, item) == off.Contains(item.Id)) SetTicked(page, item, !off.Contains(item.Id));
                SaveSettings();
            },
            columns: Math.Max(10, _pages.Count), tileSize: TileSize, reorder: false, locked: managed).Root;
        if (managed) icons.Modulate = new Color(1, 1, 1, 0.5f);
        return icons;
    }

    void SetTicked(string page, Item item, bool on)
    {
        if (!_settings.Choices.TryGetValue(page, out Dictionary<string, bool>? own) || own == null) _settings.Choices[page] = own = new();
        own[item.Id] = on;
    }

    void SetAll(bool on)
    {
        if (_pages.FirstOrDefault(p => p.Id == _pageId) is not { } page) return;
        foreach (Group group in page.Skill.Groups.Where(g => Manager(page.Skill, g) == null))
            foreach (Item item in group.Items) SetTicked(page.Id, item, on);
        ShowPage();
    }
}
