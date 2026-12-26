using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;          // ActiveActionManager, ActionStoppedEventArgs, GainItemGoal
using GamesByMalcs.Melvor2.Components.MasteryGuild;     // MasteryGuildComponent
using GamesByMalcs.Melvor2.Components.Statistics;       // ItemStatisticCondition
using GamesByMalcs.Melvor2.Core;                        // ValueChangedEventArgs
using GamesByMalcs.Melvor2.Data.Items;                  // Item
using GamesByMalcs.Melvor2.Stats.Nodes;                 // ValuesStatNode
using GamesByMalcs.Melvor2.Conditions;                  // ConditionGroup
using GamesByMalcs.Melvor2.Components.Experience;       // LevelCondition
using GamesByMalcs.Melvor2.Components.Toolbelt;              // ToolbeltCapability
using GamesByMalcs.Melvor2.Components.Toolbelt.Conditions;   // ToolbeltItemEquippedCondition (sightings logs)
using GamesByMalcs.Melvor2.Entities;                    // GameEntity
using GamesByMalcs.Melvor2.Entities.Astrology;          // AstrologyEntity, ActiveAstrologyConstellation
using GamesByMalcs.Melvor2.Entities.Astrology.Conditions;   // ConstellationKnowledgeCondition
using GamesByMalcs.Melvor2.Entities.Astrology.Goals;    // StudyConstellationGoal
using GamesByMalcs.Melvor2.Entities.Astrology.Statistics;   // AstrologyEventStatisticCondition
using GamesByMalcs.Melvor2.Entities.Fishing;            // FishingEntity, ActiveFishingRecipe, FishRecipeGoal
using GamesByMalcs.Melvor2.Entities.Hunting;            // HuntingEntity, ActiveHuntingAnimal
using GamesByMalcs.Melvor2.Entities.Mining;             // MiningEntity, MiningRock
using GamesByMalcs.Melvor2.Entities.Mining.Goals;       // MineRockGoal
using GamesByMalcs.Melvor2.Entities.Woodcutting;        // WoodcuttingEntity, WoodcuttingTree
using GamesByMalcs.Melvor2.Entities.Woodcutting.Goals;  // CutTreeGoal and the other tree goals
using GamesByMalcs.Melvor2.GameMenus;                   // GameView
using GamesByMalcs.Melvor2.GameMenus.PauseOverlay;      // PauseMenuOptions
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowIdle;

/// <summary>
/// Meow Idle: two things for when your character is doing nothing (no skill or combat running; passive skills
/// like Farming don't count, the game's own ActionManager.HasActiveAction).
/// <para>Ask before exiting: the pause menu's Main Menu and Quit to Desktop buttons ask "are you sure?" first.
/// The buttons' events (PauseMenuOptions.MainMenuPressed / QuitToDesktopPressed) get a check in front of the
/// game's own handler; "Exit" then runs that handler, so saving is exactly the game's. Fail-safe: if anything is
/// missing or throws (a game update), the button simply works as normal.</para>
/// <para>Train when idle: when the last action stops and nothing else starts, the first activity on your chosen skill's
/// priority list that you have unlocked (custom order, XP / hour, GP / hour, fewest in bank or Mastery tasks) is
/// started with the same call its button makes (SelectTree, SelectRock, SetCurrentLocation + SelectRecipe, StudyConstellation).
/// Only skills that need no materials. Also when a character opens (before offline progress is worked out), and
/// once during the offline catch-up if the action stops there.</para>
/// </summary>
public partial class MeowIdle : IMod
{
    // ---------- settings (per character: mods\MeowIdle\settings.json) ----------
    public sealed class Settings
    {
        public bool ConfirmExit { get; set; } = true;     // ask before Main Menu / Quit to Desktop while idle
        public bool TrainWhenIdle { get; set; } = false;  // start the chosen activity when nothing is running
        public string Skill { get; set; } = "";           // entity id, e.g. MelvorBase:Woodcutting
        public Dictionary<string, Prefs> Skills { get; set; } = new();   // skill id -> its priority list
        public bool ShowNotifications { get; set; } = true;
        public bool UseBait { get; set; } = false;   // Hunting: the animal's Use bait checkbox, set this way at each start
        public bool FishingBait { get; set; } = false;   // old "Use bait" checkbox: off turns every bait off once (BaitsMoved)
        public List<string> BaitsOff { get; set; } = new();   // Fishing: bait item ids never picked (all off: no bait)
        public bool BaitsMoved { get; set; } = false;
        public bool UseAuroras { get; set; } = true;     // the chosen skill's Aurora on (or paused when off)
        public bool UnlimitedOffline { get; set; } = false;   // no 24 hour limit on offline progress (MeowIdle.Offline.cs)
    }

    public sealed class Prefs
    {
        public string Priority { get; set; } = PriorityCustom;
        public List<string> Order { get; set; } = new();       // activity ids, first = highest
        public List<string> Disabled { get; set; } = new();
    }

    const string PriorityCustom = "custom", PriorityXp = "xp", PriorityGp = "gp", PriorityLowest = "lowest", PriorityMastery = "mastery",
        PriorityMajors = "majors";
    static readonly (string id, string label)[] Priorities =
    {
        (PriorityCustom, "Custom order"),
        (PriorityXp, "XP / hour"),
        (PriorityGp, "GP / hour"),
        (PriorityLowest, "Fewest in bank"),
        (PriorityMastery, "Mastery tasks"),
        (PriorityMajors, "Least majors"),   // Astrology only
    };

    const string Title = "Meow Idle";
    const ulong RetryMs = 2000;   // an activity that stops by itself within this is not started again straight away

    // one thing you can train. Source: the game's recipe or constellation (what Mastery tasks name). Xp and Gp: per hour,
    // for ranking only. Products: what it gets you (none for Astrology). Start: what the skill's own button does.
    // Majors: a constellation's major nodes reached, and how many it has (Astrology only). Running: it is the action now.
    sealed record Activity(string Id, string Name, Texture2D? Icon, object Source, IReadOnlyList<Item> Products,
        Func<double> Xp, Func<double> Gp, Func<bool> Unlocked, Action Start,
        Func<(int reached, int total)>? Majors = null, Func<bool>? Running = null)
    {
        // Shown: the game shows it on the skill's page (hidden ones, like an area you haven't found, are left out).
        public Func<bool> Shown { get; init; } = () => true;
        // Level: the skill level it needs, for the default order. Extra: special items it can also get (treasure,
        // gems, bird nests...), for Mastery tasks only.
        public int Level { get; init; }
        public IReadOnlyList<Item> Extra { get; init; } = Array.Empty<Item>();
        // PerHour: how many of an item it gets you an hour, to pick between activities that give the same item
        // (fishing spots that share a fish).
        public Func<Item, double> PerHour { get; init; } = _ => 0;
        // Note: a second line for its icon's tooltip (why it's locked), or null.
        public Func<string?> Note { get; init; } = () => null;
    }
    // Complete: nothing left to reach (Astrology: every constellation's minor and major nodes). Grayed out, then skipped.
    sealed record Skill(string Id, string Name, Texture2D? Icon, MasteryGuildComponent? Guild, List<Activity> Activities,
        Func<bool>? Complete = null);

    ModContext _ctx = null!;
    CharacterSettings<Settings> _store = null!;
    Settings _settings = new();
    Game? _game;
    ActiveActionManager? _actions;
    EventHandler<ActionStoppedEventArgs>? _stoppedHandler;
    List<Skill> _skills = new();
    Texture2D? _icon;

    volatile bool _idleCheck;        // an action stopped: look on the next frame (or offline tick)
    volatile bool _idleSoon;         // ...and look again one frame later, so other mods (Meow Runecraft moving
                                     // on to its next rune or to mining) go first
    volatile bool _checkAurora;      // an aurora turned up, training started, or a setting it follows changed
    readonly Dictionary<string, object> _entities = new();   // skill id -> its game entity, for its aurora
    volatile bool _majorCheck;       // a constellation reached a major node: maybe study the next one
    Activity? _started;              // what we last started (switched only while it is still what's running)
    string? _notified;               // the last activity a notice named: the same one again is not posted
    readonly List<Action> _unhook = new();
    bool _offlineRetried;            // during the catch-up, started again at most once
    ulong _lastStart;                // when we last started the activity (Time.GetTicksMsec)

    // the pause menu buttons we put a check in front of
    sealed class Hooked { public PauseMenuOptions Options = null!; public FieldInfo Field = null!; public EventHandler? Original; public EventHandler Wrapper = null!; }
    readonly List<Hooked> _hooked = new();
    PauseMenuOptions? _watched;
    Action? _unwatch;

    // ui
    IWin? _win;
    IWin? _confirm;
    Action? _proceed;                // what "Exit" runs: the game's own handler
    OptionButton? _skillBox;
    VBoxContainer? _list;            // the chosen skill's priority row and icons
    readonly CheckBoxes _checks = new();

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        _store = new CharacterSettings<Settings>(ctx.Directory);
        ctx.Frame += OnFrame;
        GameSession.Opened += OnCharacterOpened;
        GameSession.Closed += OnCharacterClosed;
        GameSession.OfflineStarted += OnOfflineStarted;
        GameSession.OfflineTick += OfflineTick;
        GameSession.OfflineEnded += _ => { _offlineRetried = false; _notified = null; OnOfflineEnded(); };

        MeowcoreApi.RegisterFeature("meowidle", Title, "Asks before exiting while idle, and trains a skill when you're doing nothing.",
            icon: () => _icon,
            open: ShowWindow,
            enabled: () => _settings.ConfirmExit || _settings.TrainWhenIdle);
        // while fishing is the skill it trains, it picks the bait (or none) itself
        ToolbeltLists.Manage(Title, () => ChosenSkill() is { } s && _entities.TryGetValue(s.Id, out object? e) ? e as FishingEntity : null,
            ToolbeltLists.Bait, () => _settings.TrainWhenIdle);
        MeowcoreApi.AddKey(ctx, Title, ShowWindow, Key.F6);   // F6 opens and closes the window (changeable in F1)
    }

    // ================= frame loop =================
    // Runs every frame, but only acts on the flag the game's ActionStopped event sets.
    void OnFrame()
    {
        if (_game == null || GameAccess.IsComputingOffline) return;
        if (_idleSoon) { _idleSoon = false; TryTrain(); }
        if (_idleCheck) { _idleCheck = false; _idleSoon = Idle; }   // still nothing running: train next frame
        if (_majorCheck) { _majorCheck = false; NextMajor(); }
        if (_checkAurora) { _checkAurora = false; FollowAurora(); }
    }

    // The chosen skill's Aurora follows "Use auroras" while Train when idle is on.
    void FollowAurora()
    {
        if (!_settings.TrainWhenIdle || ChosenSkill() is not { } skill || !_entities.TryGetValue(skill.Id, out object? entity)) return;
        Auroras.Follow(entity, _settings.UseAuroras, _ctx.Log);
    }

    // During the offline catch-up (game thread): if the action stopped, start the activity again, once.
    void OfflineTick(Game game)
    {
        if (_majorCheck) { _majorCheck = false; NextMajor(); }
        if (_checkAurora) { _checkAurora = false; FollowAurora(); }
        if (_idleSoon && !_offlineRetried)
        {
            _idleSoon = false;
            if (!Idle) return;   // something else started it again (Meow Runecraft, say)
            _offlineRetried = true;
            TryTrain(offline: true);
            return;
        }
        if (!_idleCheck || _offlineRetried) return;
        _idleCheck = false;
        _idleSoon = Idle;    // switched to something else (a stop then a start): not a real stop
    }

    void OnCharacterOpened(Game game)
    {
        _game = game;
        _settings = _store.Load(game);
        try
        {
            _actions = game.ActionManager;
            _stoppedHandler = (_, _) => _idleCheck = true;
            _actions.ActionStopped += _stoppedHandler;
        }
        catch (Exception ex) { _ctx.Log($"Could not watch your actions (game updated?): {ex.Message}"); _actions = null; }
        _skills = LoadSkills(game);
        _checkAurora = true;
        _icon ??= Ui.LoadTexture("res://Assets/Items/SandsofTime.png");   // an hourglass
        HookPauseMenu();
        HookSleep();
        TryTrain();   // opened before offline progress: train through it
    }

    void OnCharacterClosed(Game game)
    {
        if (_win is { Valid: true, Visible: true }) _win.Close();
        if (_confirm is { Valid: true, Visible: true }) _confirm.Close();
        _proceed = null;
        if (_actions != null && _stoppedHandler != null) _actions.ActionStopped -= _stoppedHandler;
        _actions = null;
        _stoppedHandler = null;
        UnhookPauseMenu();
        _game = null;
        foreach (Action undo in _unhook) undo();
        _unhook.Clear();
        _started = null;
        _majorCheck = _checkAurora = false;
        _skills = new();
        _entities.Clear();
        _idleCheck = _idleSoon = false;
        _offlineRetried = false;
        _notified = null;
    }

    void SaveSettings()
    {
        if (_game != null) _store.Save(_game, _settings);
    }

    bool Idle => _actions is { } a && !a.HasActiveAction;

    // ================= train when idle =================
    // The skills that need no materials, and what each one's own button calls to start an activity.
    List<Skill> LoadSkills(Game game)
    {
        var skills = new List<Skill>();
        List<object> entities;
        try { entities = game.Entities.GetAllObjects().Cast<object>().ToList(); }
        catch (Exception ex) { _ctx.Log($"Could not read the skills: {ex.Message}"); return skills; }

        void Add(string what, Func<Skill?> make)
        {
            try { if (make() is { Activities.Count: > 0 } s) skills.Add(s); }
            catch (Exception ex) { _ctx.Log($"Could not read {what} (game updated?): {ex.Message}"); }
        }

        Add("Woodcutting", () => entities.OfType<WoodcuttingEntity>().FirstOrDefault() is not { } wc ? null
            : new Skill(wc.Id, wc.DisplayName.Text, Ui.LoadTexture(wc.IconPath), wc.MasteryGuild,
                // the game lists them lowest level first: reversed, so the default order is highest first
                MainPage(wc.Action.Trees.Values, t => t.Category).Reverse().Select(t =>
                {
                    // XP and logs come when the tree falls, after about one hit per health point
                    double Falls() => 3_600_000.0 / (t.Stats.Interval.Value * Math.Max(1, t.Stats.MaxHealth.Value));
                    return new Activity(t.Recipe.Id, t.Recipe.DisplayName.Text, t.Recipe.Icon, t.Recipe, Made(t.Recipe.Product?.Item),
                        () => t.Stats.Experience.XpToAdd.Value * Falls(),
                        () => t.Stats.ProductQuantity.Value * Price(t.Recipe.Product?.Item) * Falls(),
                        () => t.Recipe.Requirements?.AreMet != false,
                        () => wc.Action.SelectTree(t))       // the tree's button
                    {
                        Shown = () => Met(t.Recipe.DisplayRequirements),
                        PerHour = i => ReferenceEquals(i, t.Recipe.Product?.Item) ? t.Stats.ProductQuantity.Value * Falls() : 0,
                        Level = Level(t.Recipe.Requirements),
                        Extra = Items(t.Stats.OnHitItemChances).Concat(Items(t.Stats.OnCutItemChances)).ToList(),
                    };
                }).ToList()));

        Add("Mining", () => entities.OfType<MiningEntity>().FirstOrDefault() is not { } mine ? null
            : new Skill(mine.Id, mine.DisplayName.Text, Ui.LoadTexture(mine.IconPath), mine.MasteryGuild,
                MainPage(mine.Action.Rocks.Values, r => r.Category).Reverse().Select(r =>
                {
                    double Hits() => 3_600_000.0 / r.Stats.Interval.Value;
                    return new Activity(r.Recipe.Id, r.Recipe.DisplayName.Text, r.Recipe.Icon, r.Recipe, Made(r.Recipe.Product?.Item),
                        () => r.Stats.Experience.XpToAdd.Value * Hits(),
                        () => r.Stats.ProductQuantity.Value * Price(r.Recipe.Product?.Item) * Hits(),
                        () => RockUnlocked(r),
                        () => { EquipLogs(mine, r); mine.Action.SelectRock(r); })     // the log's equip button, then the rock's
                    {
                        Shown = () => Met(r.Recipe.DisplayRequirements),
                        PerHour = i => ReferenceEquals(i, r.Recipe.Product?.Item) ? r.Stats.ProductQuantity.Value * Hits() : 0,
                        Level = Level(r.Recipe.Requirements),
                        Extra = Items(r.Stats.OnHitItemChances).ToList(),
                    };
                }).ToList()));

        Add("Fishing", () => entities.OfType<FishingEntity>().FirstOrDefault() is not { } fish ? null
            : new Skill(fish.Id, fish.DisplayName.Text, Ui.LoadTexture(fish.IconPath), fish.MasteryGuild,
                fish.Action.Recipes.Values.Reverse().Select(r =>
                {
                    var table = r.Recipe.RandomProducts;
                    double Casts()
                    {
                        var (min, max) = r.Stats.Interval.Value;
                        return 3_600_000.0 / ((min + max) / 2);
                    }
                    // the spot's most valuable fish as its icon
                    Texture2D? icon = table.Items.Where(x => x.Item != null).OrderByDescending(x => Price(x.Item))
                        .FirstOrDefault()?.Item.Icon ?? r.Recipe.Icon;
                    return new Activity(r.Recipe.Id, r.Recipe.DisplayName.Text, icon, r.Recipe,
                        table.Items.Select(p => p.Item).ToList(),
                        () => r.Stats.Experience.XpToAdd.Value * Casts(),
                        // fish (with the best priority fish, if unlocked here) plus special items, per cast
                        () => (FishGp(r, BestPriority(r)) + SpecialGp(r, BaitChange(fish, r))) * Casts(),
                        () => r.Recipe.Requirements?.AreMet != false,
                        () =>
                        {
                            // the location's button, the spot's Start button, then its priority fish and the bait menu
                            if (fish.Action.CurrentLocation != r.ActiveLocation) fish.Action.SetCurrentLocation(r.ActiveLocation);
                            fish.Action.SelectRecipe(r);
                            PickPriorityFish(fish, r);
                            PickBait(fish, r);
                        })
                    {
                        Shown = () => Met(r.Recipe.DisplayRequirements) && Met(r.ActiveLocation?.Location?.DisplayRequirements),
                        PerHour = i => ItemPerCast(r, i) * Casts(),
                        Level = Level(r.Recipe.Requirements),
                        Extra = r.Recipe.SpecialProducts.Select(x => x.Item).Where(i => i != null).ToList(),
                    };
                }).ToList()));

        // Hunting: only animals that can be hunted trapless (no traps used up), once trapless is unlocked for them
        Add("Hunting", () => entities.OfType<HuntingEntity>().FirstOrDefault() is not { } hunt ? null
            : new Skill(hunt.Id, hunt.DisplayName.Text, Ui.LoadTexture(hunt.IconPath), hunt.MasteryGuild,
                hunt.Action.Animals.Values.Where(a => a.Animal.EnableTrapless).Reverse().Select(a =>
                {
                    // one catch: the tracking steps (each may fail and be tried again), then the trap attempt
                    double Catches()
                    {
                        HuntingActionStats st = a.Stats;
                        var (minSteps, maxSteps) = st.TrackingSteps.Value;
                        var (minTrack, maxTrack) = st.TrackingInterval.Value;
                        var (minTrap, maxTrap) = st.TrappingInterval.Value;
                        double ms = (minSteps + maxSteps) / 2.0 * (minTrack + maxTrack) / 2 / Math.Max(0.01, st.TrackingSuccessChance.Value)
                            + (minTrap + maxTrap) / 2 / Math.Max(0.01, st.TrappingSuccessChance.Value);
                        return 3_600_000.0 / ms;
                    }
                    return new Activity(a.Animal.Id, a.Animal.DisplayName.Text, a.Animal.Icon, a.Animal,
                        a.Animal.Products.Select(x => x.Item).Where(i => i != null).ToList(),
                        () => a.Stats.Experience.XpToAdd.Value * Catches(),
                        () => a.Stats.Products.Values.Select(n => n.Value).Sum(x => x.Chance * x.Quantity * Price(x.Item)) * Catches(),
                        () => HuntingActionComponent.AreLocationRequirementsMet(a.Location)
                              && HuntingActionComponent.AreAnimalRequirementsMet(a)
                              && a.Animal.TraplessRequirements?.AreMet != false,
                        () =>
                        {
                            // the location's button, the animal's button, its Trapless checkbox, then Start Tracking
                            if (hunt.Action.SelectedLocation != a.Location) hunt.Action.SelectLocation(a.Location);
                            if (hunt.Action.SelectedAnimal != a) hunt.Action.SelectAnimal(a);
                            if (!a.TraplessEnabled) a.EnableTrapless();
                            if (a.UseBait != _settings.UseBait) a.ToggleBaitUsage(_settings.UseBait);   // its Use bait checkbox
                            hunt.Action.StartTracking();
                        })
                    {
                        Shown = () => Met(a.Animal.DisplayRequirements) && Met(a.Location?.Location?.DisplayRequirements),
                        Note = () => Met(a.Animal.TraplessRequirements) ? null : "Trapless hunting not unlocked",
                        PerHour = i => a.Stats.Products.Values.Select(n => n.Value).Where(x => ReferenceEquals(x.Item, i))
                            .Sum(x => x.Chance * x.Quantity) * Catches(),
                        Level = Level(a.Animal.Requirements),
                        Extra = a.Animal.SurveyingProducts.Select(x => x.Item).Where(i => i != null).ToList(),
                    };
                }).ToList()));

        Add("Astrology", () => entities.OfType<AstrologyEntity>().FirstOrDefault() is not { } astro ? null
            : WatchTasks(astro.MasteryGuild) ?? new Skill(astro.Id, astro.DisplayName.Text, Ui.LoadTexture(astro.IconPath), astro.MasteryGuild,
                astro.Action.ActiveConstellations.Values.Reverse().Select(c =>
                {
                    // reaching a major node: for "Least majors", maybe on to the next constellation
                    EventHandler<ValueChangedEventArgs<int>> major = (_, _) => _majorCheck = true;
                    c.AvailableMajorNodeCountChanged += major;
                    c.AvailableMinorNodeCountChanged += major;
                    _unhook.Add(() => { c.AvailableMajorNodeCountChanged -= major; c.AvailableMinorNodeCountChanged -= major; });
                    return new Activity(c.Constellation.Id, c.Constellation.DisplayName.Text, c.Constellation.Icon, c.Constellation,
                        Array.Empty<Item>(),
                        () => c.Stats.Experience.XpToAdd.Value * 3_600_000.0 / c.Stats.Interval.Value,
                        () => 0,
                        () => AstrologyActionComponent.AreConstellationRequirementsMet(c),
                        () => astro.Action.StudyConstellation(c),   // the Study button
                        () => (MajorsReached(c), c.Constellation.MajorNodes.Count),
                        () => astro.Action.IsStarted && astro.Action.StudiedConstellation == c)
                    {
                        Shown = () => Met(c.Constellation.DisplayRequirements),
                        Level = Level(c.Constellation.Requirements),
                    };
                }).ToList(),
                () => astro.Action.ActiveConstellations.Values.All(c => c.AvailableMinorNodeCount >= c.Constellation.MinorNodes.Count)));

        foreach (GameEntity entity in entities.OfType<GameEntity>().Where(e => skills.Any(s => s.Id == e.Id)))
        {
            _entities[entity.Id] = entity;
            _unhook.Add(Auroras.Watch(entity, () => _checkAurora = true));
        }
        return skills;
    }

    // Only the trees or rocks of the page's main list (the category with the most of them): quest targets and the
    // like, in their own categories, are never trained.
    static IEnumerable<T> MainPage<T, TCategory>(IEnumerable<T> all, Func<T, TCategory?> category) where TCategory : class
    {
        List<T> list = all.ToList();
        TCategory? main = list.Select(category).Where(c => c != null).GroupBy(c => c).OrderByDescending(g => g.Count())
            .FirstOrDefault()?.Key;
        return main == null ? list : list.Where(x => ReferenceEquals(category(x), main));
    }

    // A star or meteorite rock needs its Sightings Log equipped in Mining's toolbelt. A log in the bank counts too:
    // it's equipped when the rock is started.
    static bool RockUnlocked(MiningRock r) =>
        r.Recipe.Requirements is not { } req || req.AreMet
        || req.Conditions.All(c => c.IsMet || (c is ToolbeltItemEquippedCondition log && GameBank.Quantity(log.Item) > 0));

    // The rock's Sightings Log, all of it from the bank, into its toolbelt slot (the same as the toolbelt's equip button).
    static void EquipLogs(MiningEntity mine, MiningRock r)
    {
        if (r.Recipe.Requirements is not { } req) return;
        foreach (ToolbeltItemEquippedCondition log in req.Conditions.OfType<ToolbeltItemEquippedCondition>())
        {
            if (log.IsMet || GameBank.Quantity(log.Item) <= 0) continue;
            try
            {
                if (!log.Item.Capabilities.TryGet<ToolbeltCapability>(out ToolbeltCapability? cap) || cap == null) continue;
                if (mine.Toolbelt?.Config.ToolbeltSlots.FirstOrDefault(sl => ReferenceEquals(sl.FitsType, cap.FitsInSlot)) is not { } slot) continue;
                ToolbeltLists.EquipFirst(mine, Ids.Local(slot.Id), new[] { log.Item }, all: true);
            }
            catch { }
        }
    }

    static bool Met(ConditionGroup? group)
    {
        try { return group?.AreMet != false; } catch { return true; }
    }

    // the highest skill level among the requirements (0: none)
    static int Level(ConditionGroup? group)
    {
        try { return group?.Conditions.OfType<LevelCondition>().Select(c => c.Level).DefaultIfEmpty(0).Max() ?? 0; }
        catch { return 0; }
    }

    static IEnumerable<Item> Items(ValuesStatNode<ItemQuantityChance>? node)
    {
        try { return node?.Values.Select(v => v.Value?.Item).OfType<Item>().ToList() ?? new List<Item>(); }
        catch { return Array.Empty<Item>(); }
    }

    // ---------- Fishing: priority fish and bait ----------
    // Gold per cast from fish. A priority fish gets an extra roll first: the table is rolled once more, and if it
    // lands on the priority fish you get that; otherwise the normal roll happens.
    static double FishGp(ActiveFishingRecipe r, Item? priority)
    {
        var table = r.Recipe.RandomProducts;
        double total = Math.Max(1, table.TotalWeight), fishChance = r.Stats.FishChance.Value;
        double normal = table.Items.Sum(p => p.Weight / total * (p.MinQuantity + p.MaxQuantity) / 2.0 * Price(p.Item));
        if (priority == null || table.Items.FirstOrDefault(p => ReferenceEquals(p.Item, priority)) is not { } prio)
            return fishChance * normal;
        double first = fishChance * prio.Weight / total;
        return first * (prio.MinQuantity + prio.MaxQuantity) / 2.0 * Price(prio.Item) + (1 - first) * fishChance * normal;
    }

    // How many of an item one cast gets you on average: a fish (made the priority fish here if you can), or a
    // special item.
    static double ItemPerCast(ActiveFishingRecipe r, Item item)
    {
        var table = r.Recipe.RandomProducts;
        double total = Math.Max(1, table.TotalWeight), fishChance = r.Stats.FishChance.Value;
        if (table.Items.FirstOrDefault(p => ReferenceEquals(p.Item, item)) is { } fish)
        {
            double each = fish.Weight / total, quantity = (fish.MinQuantity + fish.MaxQuantity) / 2.0;
            double first = CanPrioritise(r) ? fishChance * each : 0;   // the priority fish's extra roll
            return (first + (1 - first) * fishChance * each) * quantity;
        }
        try
        {
            return r.Stats.SpecialProductChances.Values.Select(n => n.Value)
                .Where(x => ReferenceEquals(x.Item, item)).Sum(x => x.Chance * x.Quantity);
        }
        catch { return 0; }
    }

    // Gold per cast from special items (treasure and the like). extra: more "increased special item chance" than
    // now (the game adds base chance x increased, as in FishingActionStats.ModifySpecialProductChances).
    static double SpecialGp(ActiveFishingRecipe r, double extra = 0)
    {
        try
        {
            double gp = r.Stats.SpecialProductChances.Values.Select(n => n.Value).Sum(x => x.Chance * x.Quantity * Price(x.Item));
            if (extra != 0) gp += r.Recipe.SpecialProducts.Sum(x => x.Chance * extra * x.Quantity * Price(x.Item));
            return Math.Max(0, gp);
        }
        catch { return 0; }
    }

    // A bait's "increased special item chance" (Glowfin bait: 0.2).
    static double SpecialBonus(Item? bait) =>
        bait != null && bait.Capabilities.TryGet<FishingBaitCapability>(out FishingBaitCapability? cap) && cap?.Bonuses != null
            ? cap.Bonuses.Component.Where(b => b.Stat?.Name == "IncreasedSpecialProductChance").Sum(b => b.Value) : 0;

    // The bait this spot would get at its start (as PickBait chooses it), not the one selected now.
    Item? BaitFor(FishingEntity fish, ActiveFishingRecipe r)
    {
        MoveBaits(fish);
        static string Key(Item i) => new string(i.DisplayName.Singular.Where(char.IsLetter).ToArray()).ToLowerInvariant();
        List<Item> owned = fish.BaitComponent.BaitItems.Where(i => GameBank.Quantity(i) > 0 && !_settings.BaitsOff.Contains(i.Id)).ToList();
        Item? Find(string name) => owned.FirstOrDefault(i => Key(i).Contains(name));
        if (Find("glowfin") is { } glowfin)
        {
            // counted with the Glowfin bait on: special items worth at least a quarter of the gold
            double special = SpecialGp(r, SpecialBonus(glowfin) - SpecialBonus(fish.BaitComponent.SelectedBait));
            double all = special + FishGp(r, BestPriority(r));
            if (all > 0 && special / all >= 0.25) return glowfin;
        }
        return Find("giant") ?? Find("basic") ?? Find("mackerel");
    }

    // The "Use bait" checkbox became the bait icons: if it was off, every bait starts off.
    void MoveBaits(FishingEntity fish)
    {
        if (_settings.BaitsMoved) return;
        _settings.BaitsMoved = true;
        if (!_settings.FishingBait)
            _settings.BaitsOff = fish.BaitComponent.BaitItems.Where(i => i != null).Select(i => i.Id).ToList();
        SaveSettings();
    }

    // How much the special item chance would change with that spot's own bait instead of the one selected now.
    double BaitChange(FishingEntity fish, ActiveFishingRecipe r)
    {
        try { return SpecialBonus(BaitFor(fish, r)) - SpecialBonus(fish.BaitComponent.SelectedBait); }
        catch { return 0; }
    }

    static bool CanPrioritise(ActiveFishingRecipe r) => Met(r.Recipe.Location?.PriorityRequirements);

    // The priority fish worth the most gold per cast (null: priority fish not unlocked at this spot).
    static Item? BestPriority(ActiveFishingRecipe r) => !CanPrioritise(r) ? null
        : r.Recipe.RandomProducts.Items.Select(p => p.Item).Where(i => i != null)
            .OrderByDescending(i => FishGp(r, i)).FirstOrDefault();

    // The spot's priority fish button, by your sort: fewest in bank, a Mastery task's fish, else the most gold.
    void PickPriorityFish(FishingEntity fish, ActiveFishingRecipe r)
    {
        try
        {
            if (!CanPrioritise(r)) return;
            List<Item> fishes = r.Recipe.RandomProducts.Items.Select(p => p.Item).Where(i => i != null).ToList();
            string sort = _settings.Skills.TryGetValue(fish.Id, out Prefs? p) ? p.Priority : PriorityCustom;
            Item? pick = null;
            if (sort == PriorityLowest) pick = fishes.OrderBy(i => GameBank.Quantity(i)).FirstOrDefault();
            else if (sort == PriorityMastery)
                pick = Wants(fish.MasteryGuild).Where(w => w.named is Item i && fishes.Contains(i))
                    .OrderBy(w => w.tier).ThenBy(w => w.left).Select(w => (Item)w.named).FirstOrDefault();
            pick ??= BestPriority(r);
            if (pick != null && !ReferenceEquals(r.PriorityProduct, pick)) r.SetPriorityProduct(pick);
        }
        catch (Exception ex) { _ctx.Log($"Could not set the priority fish: {ex.Message}"); }
    }

    // The bait menu. Off: no bait. On: Glowfin bait when special items are at least a quarter of the gold, otherwise
    // the first you have of Giant, Basic, Mackerel.
    void PickBait(FishingEntity fish, ActiveFishingRecipe r)
    {
        try
        {
            FishingBaitComponent baits = fish.BaitComponent;
            Item? pick = BaitFor(fish, r);
            if (!ReferenceEquals(baits.SelectedBait, pick)) baits.SelectBait(pick!);
        }
        catch (Exception ex) { _ctx.Log($"Could not pick the bait: {ex.Message}"); }
    }

    static Item[] Made(Item? item) => item == null ? Array.Empty<Item>() : new[] { item };
    static double Price(Item? item) => item?.SellsFor?.Quantity ?? 0;

    // ---------- the priority list ----------
    // Your pick (Astrology to start with).
    Skill? ChosenSkill() =>
        _skills.FirstOrDefault(s => s.Id == _settings.Skill)
        ?? _skills.FirstOrDefault(s => Ids.Local(s.Id) == "Astrology") ?? _skills.FirstOrDefault();

    // Astrology's order moves on by itself, with a notice: all nodes reached, Least majors becomes Mastery tasks (some
    // ask to observe one constellation's own events); none of those left, Custom order (highest level first).
    bool NextOrder(Skill skill)
    {
        if (Ids.Local(skill.Id) != "Astrology" || !IsComplete(skill)) return false;
        Prefs p = PrefsFor(skill);
        string? to = null, why = null;
        bool tasks = MasteryTasks(skill).Count > 0;
        if (p.Priority == PriorityMajors) { to = tasks ? PriorityMastery : PriorityCustom; why = "All Astrology nodes are unlocked"; }
        else if (p.Priority == PriorityMastery && !tasks) { to = PriorityCustom; why = "No Astrology Mastery tasks are left for a constellation"; }
        if (to == null) return false;
        p.Priority = to;
        SaveSettings();
        if (_game != null && _settings.ShowNotifications)
            RecentEvents.Notice(_game, Title, $"{why}, so Meow Idle now studies by {SortName(to)}.", skill.Icon, _ctx.Log);
        if (MainThread.IsCurrent) ShowList(); else MainThread.Post(ShowList);   // the open window's dropdown
        return true;
    }

    // A Mastery task done: under "Mastery tasks", maybe on to another constellation (or to Custom order). Returns null.
    Skill? WatchTasks(MasteryGuildComponent? guild)
    {
        if (guild == null) return null;
        EventHandler<MasteryGuildTaskEventArgs> done = (_, _) => _majorCheck = true;
        guild.TaskCompleted += done;
        _unhook.Add(() => guild.TaskCompleted -= done);
        return null;
    }

    static string SortName(string id) => Priorities.FirstOrDefault(x => x.id == id).label ?? id;

    static bool IsComplete(Skill skill)
    {
        try { return skill.Complete?.Invoke() == true; } catch { return false; }
    }

    // A skill's saved list, with every activity on it (new ones are added at the end).
    Prefs PrefsFor(Skill skill)
    {
        if (!_settings.Skills.TryGetValue(skill.Id, out Prefs? p))
            _settings.Skills[skill.Id] = p = new Prefs { Priority = DefaultPriority(skill), Order = DefaultOrder(skill), Disabled = DefaultOff(skill) };
        var known = new HashSet<string>(p.Order);
        foreach (Activity a in skill.Activities) if (!known.Contains(a.Id)) p.Order.Add(a.Id);
        return p;
    }

    // Starting choices: Fishing by GP / hour, Woodcutting and Mining fewest in bank, Astrology least majors,
    // Hunting XP / hour, Mining custom order.
    static string DefaultPriority(Skill skill) => Ids.Local(skill.Id) switch
    {
        "Fishing" => PriorityGp,
        "Woodcutting" or "Mining" => PriorityLowest,
        "Astrology" => PriorityMajors,
        "Hunting" => PriorityXp,
        _ => PriorityCustom,
    };

    // Highest level first; for Mining, Dense Coal then Coal at the top.
    static List<string> DefaultOrder(Skill skill)
    {
        // highest level first (stable: same level keeps the game's order, reversed)
        List<string> ids = skill.Activities.OrderByDescending(a => a.Level).Select(a => a.Id).ToList();
        if (Ids.Local(skill.Id) != "Mining") return ids;
        // matched by id or name ("DenseCoal", "Dense Coal Ore"...), so a small rename in the game still finds them
        static string Key(string text) => new string(text.Where(char.IsLetter).ToArray()).ToLowerInvariant().Replace("ore", "");
        bool Is(Activity a, string key) => Key(Ids.Local(a.Id)) == key || Key(a.Name) == key;
        string? dense = skill.Activities.FirstOrDefault(a => Is(a, "densecoal"))?.Id;
        string? coal = skill.Activities.FirstOrDefault(a => Is(a, "coal"))?.Id;
        foreach (string? id in new[] { coal, dense }) if (id != null) { ids.Remove(id); ids.Insert(0, id); }
        return ids;
    }

    // Off to start with: Mining's star and meteorite rocks (Golden Star, Meteorite, Star), which need sightings.
    static List<string> DefaultOff(Skill skill)
    {
        if (Ids.Local(skill.Id) != "Mining") return new();
        static string Key(string text) => new string(text.Where(char.IsLetter).ToArray()).ToLowerInvariant();
        return skill.Activities.Where(a => Key(a.Name).Contains("star") || Key(a.Name).Contains("meteor")
            || Key(Ids.Local(a.Id)).Contains("star") || Key(Ids.Local(a.Id)).Contains("meteor")).Select(a => a.Id).ToList();
    }

    // The activities that are switched on, in the order they should be tried. Sorting is stable: ties keep your order.
    List<Activity> Ranked(Skill skill)
    {
        Prefs p = PrefsFor(skill);
        var off = new HashSet<string>(p.Disabled);
        var byId = skill.Activities.ToDictionary(a => a.Id);
        List<Activity> list = p.Order.Where(id => !off.Contains(id) && byId.ContainsKey(id)).Select(id => byId[id])
            .Where(SafeShown).ToList();
        switch (p.Priority)
        {
            case PriorityXp: return list.OrderByDescending(a => Safe(a.Xp)).ToList();
            case PriorityGp: return list.OrderByDescending(a => Safe(a.Gp)).ToList();
            case PriorityLowest:
            {
                // what each one gets you that you have the fewest of; the same item from two (fishing spots that
                // share a fish): the one that gets the most of it an hour
                var fewest = list.ToDictionary(a => a, a => a.Products.OrderBy(i => GameBank.Quantity(i)).FirstOrDefault());
                return list.OrderBy(a => fewest[a] is { } i ? (long)GameBank.Quantity(i) : long.MaxValue)
                    .ThenByDescending(a => fewest[a] is { } i ? Safe(() => a.PerHour(i)) : 0).ToList();
            }
            case PriorityMajors:
                // the fewest majors first, then the most XP / hour; all majors reached: last
                return list.OrderBy(a => Majors(a) is { } m && m.reached < m.total ? m.reached : int.MaxValue)
                    .ThenByDescending(a => Safe(a.Xp)).ToList();
            case PriorityMastery:
                var tasks = MasteryTasks(skill);
                return list.OrderBy(a => tasks.TryGetValue(a.Id, out var t) ? t.tier : int.MaxValue)
                    .ThenBy(a => tasks.TryGetValue(a.Id, out var t) ? t.left : double.MaxValue)
                    .ThenByDescending(a => tasks.TryGetValue(a.Id, out var t) && t.item is { } i ? Safe(() => a.PerHour(i)) : 0).ToList();
            default: return list;
        }
    }

    // The majors a constellation's knowledge has reached. The game's own count (AvailableMajorNodeCount) only goes up
    // as you unlock minor nodes by hand, so offline or while you leave them, it would never move on.
    static int MajorsReached(ActiveAstrologyConstellation c) =>
        Math.Min(c.Constellation.MajorNodes.Count, c.AvailableMinorNodeCount / Math.Max(1, c.Constellation.MinorNodesPerMajorNode));

    static (int reached, int total)? Majors(Activity a)
    {
        try { return a.Majors?.Invoke(); } catch { return null; }
    }

    // A constellation reached a major node. With "Least majors", if what we started is still being studied, move on
    // to the one now first on the list (its Study button stops this one and starts that one).
    void NextMajor()
    {
        if (_game == null || !_settings.TrainWhenIdle || _started?.Running is not { } running || ChosenSkill() is not { } skill) return;
        if (!skill.Activities.Contains(_started)) return;
        bool changed = NextOrder(skill);
        string order = PrefsFor(skill).Priority;
        if (!changed && order != PriorityMajors && order != PriorityMastery) return;
        try
        {
            if (!running()) { _started = null; return; }   // you picked something else since: leave it
            Activity? next = Ranked(skill).FirstOrDefault(a => a.Unlocked());
            if (next == null || ReferenceEquals(next, _started)) return;
            AutoStart.Run(next.Start);
            _started = next;
            if (Notify(next))
                RecentEvents.Post(_game, Title, (order == PriorityMajors ? "Now studying for its next major:\n" : order == PriorityMastery ? "Now studying for a Mastery task:\n" : "Now studying:\n")
                    + $"{RecentEvents.Icon(next.Icon)}{RecentEvents.Escape(next.Name)}", next.Icon, log: _ctx.Log);
        }
        catch (Exception ex) { _ctx.Log($"Could not move to the next constellation: {ex.Message}"); }
    }

    static double Safe(Func<double> rate)
    {
        try { double v = rate(); return double.IsFinite(v) ? v : 0; } catch { return 0; }
    }

    // ---------- Mastery tasks ----------
    // Each activity's easiest unfinished Mastery Guild task that names it (its tree, rock, fishing spot or constellation,
    // or an item it gets you), and how much that task still needs.
    // Item: the item the task wants (null when it names the activity itself), so that between activities giving the
    // same item (fishing spots that share a fish) the one getting the most of it an hour goes first.
    // The event can be observed while studying this constellation: one of its events, or in one of its event tables
    // (its Observation table holds its numbered observations).
    static bool Observes(AstrologyConstellation c, AstrologyEvent e) =>
        c.Events.Any(x => ReferenceEquals(x, e)
            || (x is AstrologyTableEvent table && table.Events.Items.Any(w => ReferenceEquals(w.Event, e))));

    static Dictionary<string, (int tier, double left, Item? item)> MasteryTasks(Skill skill)
    {
        var best = new Dictionary<string, (int tier, double left, Item? item)>();
        foreach (var (named, tier, left) in Wants(skill.Guild))
            foreach (Activity a in skill.Activities)
            {
                if (!ReferenceEquals(a.Source, named) && !(named is Item i && (a.Products.Contains(i) || a.Extra.Contains(i)))
                    && !(named is AstrologyEvent e && a.Source is AstrologyConstellation c && Observes(c, e))) continue;
                if (!best.TryGetValue(a.Id, out var cur) || MasteryTiers.Easier(tier, left, cur.tier, cur.left))
                    best[a.Id] = (tier, left, named as Item);
            }
        return best;
    }

    // What each unfinished Mastery Guild task names (a recipe, constellation or item), its tier and how much is left.
    static List<(object named, int tier, double left)> Wants(MasteryGuildComponent? guild)
    {
        var wants = new List<(object, int, double)>();
        MasteryTiers.Each(guild, (t, tier) =>
        {
            object? goal = t.Task.Goal, condition = t.Task.ConditionGoal;
            object? named = goal switch
            {
                CutTreeGoal g => g.Recipe,
                DamageTreeGoal g => g.Recipe,
                DealDoubleDamageGoal g => g.Recipe,
                InstantCutGoal g => g.Recipe,
                MineRockGoal g => g.Recipe,
                EarlyBreakGoal g => g.Recipe,
                FishRecipeGoal g => g.Recipe,
                StudyConstellationGoal g => g.Constellation,
                GainItemGoal g => g.Item,
                _ => null,
            };
            double left = MasteryTiers.Left(t);
            if (named == null && condition is ItemStatisticCondition { Item: { } item, Statistic: { } stat } gain)
            {
                named = item;
                left = Math.Max(0, gain.Value - stat.GetValue(item));
            }
            else if (named == null && condition is ConstellationKnowledgeCondition know)
            {
                named = know.Constellation;
                left = know.Knowledge * (1 - Math.Clamp(know.ProgressPercent, 0, 1));
            }
            else if (named == null && condition is AstrologyEventStatisticCondition seen && seen.Event is { } ev)
            {
                named = ev;   // observe an event: a constellation's own observation (see Observes); global ones match none
                left = seen.Value * (1 - Math.Clamp(seen.ProgressPercent, 0, 1));
            }
            if (named != null) wants.Add((named, tier, left));   // a level task names nothing: left out
        });
        return wants;
    }

    // ================= train when idle =================
    // Nothing running: start the chosen activity (only if you could start it by hand).
    void TryTrain(bool offline = false)
    {
        if (_game == null || !_settings.TrainWhenIdle || !Idle || ChosenSkill() is not { } skill) return;
        NextOrder(skill);
        ulong now = Time.GetTicksMsec();
        // it stopped by itself right away: don't loop (offline, the once-only rule does that instead)
        if (!offline && _lastStart != 0 && now - _lastStart < RetryMs) return;
        Activity? activity = null;
        try
        {
            activity = Ranked(skill).FirstOrDefault(a => a.Unlocked());
            if (activity == null) return;
            _lastStart = now;
            AutoStart.Run(activity.Start);
            _started = activity;
            _checkAurora = true;
        }
        catch (Exception ex) { _ctx.Log($"Could not start {activity?.Name ?? skill.Name}: {ex.Message}"); return; }
        if (Idle || !Notify(activity, offline)) return;
        // the activity on its own line: the label can wrap right after an inline icon, splitting it from the name
        string text = $"Nothing was running, so started:\n{RecentEvents.Icon(activity.Icon)}{RecentEvents.Escape(activity.Name)} ({RecentEvents.Escape(skill.Name)}).";
        if (!RecentEvents.Post(_game, Title, text, activity.Icon ?? skill.Icon, log: _ctx.Log))
            Ui.Toast($"Started {activity.Name} ({skill.Name})", activity.Icon);
    }

    // A notice only when it names a different activity than the last one, or during the offline catch-up
    // (posted when you're back). Coming back from offline or reopening the character starts afresh.
    bool Notify(Activity activity, bool offline = false)
    {
        if (!_settings.ShowNotifications || (!offline && _notified == activity.Id)) return false;
        _notified = activity.Id;
        return true;
    }

    // ================= ask before exiting =================
    // Put a check in front of the game's handler on the pause menu's Main Menu and Quit to Desktop buttons. Each
    // step is optional: anything not found is left as the game made it.
    void HookPauseMenu()
    {
        try
        {
            if (GameAccess.FindNode<GameView>(Ui.Tree.Root) is not { } view) return;
            if (GameAccess.FindNode<PauseMenuOptions>(view) is not { } options) return;
            if (!ReferenceEquals(options, _watched))
            {
                _unwatch?.Invoke();
                _watched = options;
                Action visible = () => { if (GodotObject.IsInstanceValid(options) && options.Visible) Wrap(options); };
                options.VisibilityChanged += visible;   // the menu opened: make sure the check is in place
                _unwatch = () => { if (GodotObject.IsInstanceValid(options)) options.VisibilityChanged -= visible; };
            }
            Wrap(options);
        }
        catch (Exception ex) { _ctx.Log($"Could not find the pause menu (game updated?): {ex.Message}"); }
    }

    void Wrap(PauseMenuOptions options)
    {
        Wrap(options, "MainMenuPressed", "Main Menu");
        Wrap(options, "QuitToDesktopPressed", "Quit to Desktop");
    }

    void Wrap(PauseMenuOptions options, string eventName, string button)
    {
        try
        {
            if (_hooked.Any(h => ReferenceEquals(h.Options, options) && h.Field.Name == eventName)) return;
            FieldInfo? field = typeof(PauseMenuOptions).GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field?.GetValue(options) is not EventHandler original) return;   // not there yet, or changed: leave it
            var hooked = new Hooked { Options = options, Field = field, Original = original };
            hooked.Wrapper = (sender, e) =>
            {
                bool asked = false;
                try { asked = _settings.ConfirmExit && _game != null && Idle && Ask(button, () => original(sender, e)); }
                catch (Exception ex) { _ctx.Log($"Exit check failed, exiting as normal: {ex.Message}"); asked = false; }
                if (!asked) original(sender, e);   // not idle, turned off, or anything went wrong: the game's button
            };
            field.SetValue(options, hooked.Wrapper);
            _hooked.Add(hooked);
        }
        catch (Exception ex) { _ctx.Log($"Could not add the exit check to {button}: {ex.Message}"); }
    }

    // Put the game's own handlers back (only where ours is still the one in place).
    void UnhookPauseMenu()
    {
        foreach (Hooked h in _hooked)
        {
            try
            {
                if (GodotObject.IsInstanceValid(h.Options) && ReferenceEquals(h.Field.GetValue(h.Options), h.Wrapper))
                    h.Field.SetValue(h.Options, h.Original);
            }
            catch { /* the menu is gone with the game screen */ }
        }
        _hooked.Clear();
        _unwatch?.Invoke();
        _unwatch = null;
        _watched = null;
    }

    // The "are you sure?" window. True only if it is showing: otherwise the caller exits as normal.
    bool Ask(string button, Action proceed)
    {
        if (_confirm is not { Valid: true }) BuildConfirm();
        _proceed = proceed;
        _confirm!.Open();
        if (_confirm.Visible) return true;
        _proceed = null;
        return false;
    }

    void BuildConfirm()
    {
        IWin win = Ui.MakeWindow(Title, 340, () => _proceed = null);
        win.SetIcon(_icon);
        _confirm = win;
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 12);
        Label text = Ui.Dim("Nothing is running. Exit anyway?");
        text.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        body.AddChild(text);
        var buttons = new HBoxContainer();
        buttons.AddThemeConstantOverride("separation", 8);
        buttons.Alignment = BoxContainer.AlignmentMode.End;
        body.AddChild(buttons);
        buttons.AddChild(Ui.Btn("Cancel", () => win.Close()));
        buttons.AddChild(Ui.Btn("Exit", () =>
        {
            Action? go = _proceed;
            _proceed = null;
            win.Close();
            go?.Invoke();   // the game's own Main Menu / Quit to Desktop: it saves first
        }, action: true));
    }

    // ================= the Meow Idle window =================
    void ShowWindow()
    {
        if (_game == null) return;
        if (_win is not { Valid: true }) BuildWindow();
        _checks.Refresh();
        DimTraining();
        FillSkills();
        ShowList();
        MeowcoreApi.CloseMenu();
        _win!.Open();
    }

    // Closing: save, and start the activity now if nothing is running.
    void OnWindowClosed()
    {
        SaveSettings();
        _lastStart = 0;
        TryTrain();
    }

    void BuildWindow()
    {
        IWin win = Ui.MakeWindow(Title, 0, OnWindowClosed);   // width follows the icons
        win.SetIcon(_icon);
        _win = win;
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 10);

        _checks.Clear();
        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        body.AddChild(Ui.Indent(top, 8));
        top.AddChild(_checks.Add("Train when idle", () => _settings.TrainWhenIdle, v => { _settings.TrainWhenIdle = v; _checkAurora = true; SaveSettings(); DimTraining(); }));
        Control auroras = _checks.Add("Use auroras", () => _settings.UseAuroras, v => { _settings.UseAuroras = v; _checkAurora = true; SaveSettings(); });
        top.AddChild(auroras);
        top.AddChild(_checks.Add("Show notifications", () => _settings.ShowNotifications, v => { _settings.ShowNotifications = v; SaveSettings(); }));

        PanelContainer panel = Ui.CardPanel();
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 8);
        box.CustomMinimumSize = new Vector2(440, 0);
        panel.AddChild(Ui.Indent(box, 8, 6, 8, 8));
        body.AddChild(panel);
        _trainParts.Clear();
        _trainParts.Add(panel);
        _trainParts.Add(auroras);
        _skillBox = Ui.Dropdown();
        _skillBox.ItemSelected += i => SkillPicked((int)i);
        box.AddChild(_skillBox);
        _list = new VBoxContainer();
        _list.AddThemeConstantOverride("separation", 6);
        box.AddChild(_list);
        Label how = Ui.Dim(PriorityIcons.HowTo);
        how.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        how.CustomMinimumSize = new Vector2(200, 0);
        box.AddChild(how);

        body.AddChild(_checks.Add("Ask before exiting while idle", () => _settings.ConfirmExit, v => { _settings.ConfirmExit = v; SaveSettings(); }));
        body.AddChild(_checks.Add("Unlimited offline time", () => _settings.UnlimitedOffline, v => { _settings.UnlimitedOffline = v; SaveSettings(); }));
        Label note = Ui.Dim("Idle means no skill or combat running.");
        note.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        note.CustomMinimumSize = new Vector2(200, 0);
        body.AddChild(note);
    }

    static readonly Dictionary<string, string> SortHelp = new()
    {
        [PriorityCustom] = "Custom order: the first one you have unlocked.",
        [PriorityXp] = "XP / hour: the most XP per hour, with your bonuses.",
        [PriorityGp] = "GP / hour: the most gold per hour from selling what you get.",
        [PriorityLowest] = "Fewest in bank: what you have the fewest of.",
        [PriorityMastery] = "Mastery tasks: easiest unfinished Mastery Guild task first, then the one closest to done.",
        [PriorityMajors] = "Least majors first, starting at highest XP / hour",
    };

    readonly List<Control> _trainParts = new();   // everything under "Train when idle"

    // Train when idle off: what's under it is grayed out (still changeable, for when it's turned on).
    void DimTraining()
    {
        foreach (Control c in _trainParts)
            if (GodotObject.IsInstanceValid(c)) c.Modulate = new Color(1, 1, 1, _settings.TrainWhenIdle ? 1f : 0.45f);
    }


    void FillSkills()
    {
        if (_skillBox == null) return;
        _skillBox.Clear();
        foreach (Skill s in _skills)
        {
            _skillBox.AddIconItem(s.Icon ?? new PlaceholderTexture2D(), s.Name);
        }
        if (ChosenSkill() is { } chosen) _skillBox.Select(_skills.IndexOf(chosen));
    }

    void SkillPicked(int index)
    {
        if (index < 0 || index >= _skills.Count) return;
        _settings.Skill = _skills[index].Id;
        _checkAurora = true;
        SaveSettings();
        ShowList();
    }

    // The chosen skill's priority row (how to sort, Reset) and its drag-to-order icons.
    void ShowList()
    {
        if (_list == null || !GodotObject.IsInstanceValid(_list)) return;
        foreach (Node old in _list.GetChildren()) { _list.RemoveChild(old); old.QueueFree(); }
        if (ChosenSkill() is not { } skill) { _list.AddChild(Ui.Dim("No skills to train on this character.")); return; }
        Prefs p = PrefsFor(skill);

        // Astrology gets you no items: no GP / hour or fewest in bank. Mastery tasks only where a task names something.
        bool items = skill.Activities.Any(a => a.Products.Count > 0), tasks = MasteryTasks(skill).Count > 0;
        var sorts = Priorities.Where(x => (items || (x.id != PriorityGp && x.id != PriorityLowest))
            && (x.id != PriorityMastery || tasks || p.Priority == PriorityMastery)
            && (x.id != PriorityMajors || skill.Activities.Any(a => a.Majors != null))).ToList();

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        _list.AddChild(row);
        var priority = new OptionButton().Tip(string.Join("\n", sorts.Select(x => SortHelp[x.id])));
        foreach (var (_, label) in sorts) priority.AddItem(label);
        priority.Selected = Math.Max(0, sorts.FindIndex(x => x.id == p.Priority));
        priority.ItemSelected += i => { p.Priority = sorts[(int)i].id; SaveSettings(); };
        row.AddChild(priority);
        row.AddChild(Ui.ResetBtn(() =>   // back to the starting order and sort, all on
        {
            p.Order = DefaultOrder(skill);
            p.Priority = DefaultPriority(skill);
            p.Disabled = DefaultOff(skill);
            SaveSettings();
            Callable.From(ShowList).CallDeferred();
        }));

        var byId = skill.Activities.ToDictionary(a => a.Id);
        _list.AddChild(new PriorityIcons(p.Order, p.Disabled, id =>
            byId.TryGetValue(id, out Activity? a) && SafeShown(a) ? new PriorityIcons.Entry(id, a.Icon, Tooltip(a), Dim: !SafeUnlocked(a)) : null,
            SaveSettings, columns: TileColumns()).Root);
        if (Ids.Local(skill.Id) == "Hunting")
            _list.AddChild(Ui.Check("Use bait", _settings.UseBait, v => { _settings.UseBait = v; SaveSettings(); }));
        if (Ids.Local(skill.Id) == "Fishing")
        {
            // click a bait to turn it off (never picked; all off: no bait); faded: none in the bank
            if (_entities.TryGetValue(skill.Id, out object? e) && e is FishingEntity fish)
            {
                MoveBaits(fish);
                var baits = fish.BaitComponent.BaitItems.Where(i => i != null).ToDictionary(i => i.Id);
                Control icons = new PriorityIcons(baits.Keys.ToList(), _settings.BaitsOff,
                    id => baits.TryGetValue(id, out Item? i) ? new PriorityIcons.Entry(id, i.Icon, ItemText.Tooltip(i), Dim: GameBank.Quantity(i) <= 0) : null,
                    SaveSettings, columns: TileColumns(), reorder: false).Root;
                _list.AddChild(Ui.Text("Bait"));
                _list.AddChild(icons);
            }
        }
        _win?.Fit();
    }

    // as many tiles a row as Astrology has constellations, so that list fits on one line
    int TileColumns() => _skills.FirstOrDefault(s => Ids.Local(s.Id) == "Astrology")?.Activities.Count is int n and > 0 ? n : 12;

    static string Tooltip(Activity a)
    {
        string text = a.Name;
        try { text += $"\n{a.Xp():N0} XP / hour\n{a.Gp():N0} GP / hour"; } catch { }
        string? note = null;
        try { note = a.Note(); } catch { }
        return note == null ? text : text + "\n" + note;
    }

    static bool SafeShown(Activity a)
    {
        try { return a.Shown(); } catch { return true; }
    }

    static bool SafeUnlocked(Activity a)
    {
        try { return a.Unlocked(); } catch { return false; }
    }
}
