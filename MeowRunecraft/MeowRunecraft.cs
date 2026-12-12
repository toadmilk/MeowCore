using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;          // ActionEventArgs
using GamesByMalcs.Melvor2.Components.ArtisanAction;    // ArtisanRecipe, ActiveArtisanRecipe
using GamesByMalcs.Melvor2.Components.CraftingAction;   // CraftingRecipeCreatedEventArgs, CraftingRecipeSelect
using GamesByMalcs.Melvor2.Components.RareEvents;       // IRareEventsEntity, ActiveRareBonusesEvent
using GamesByMalcs.Melvor2.Core;                        // ValueChangedEventArgs
using GamesByMalcs.Melvor2.Data.Items;                  // Item
using GamesByMalcs.Melvor2.Entities.Combat;             // CombatEntity
using GamesByMalcs.Melvor2.Entities.Mining;             // MiningEntity, MiningRock
using GamesByMalcs.Melvor2.Entities.Runecrafting;       // RunecraftingEntity
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowRunecraft;

/// <summary>
/// Meow Runecraft: once you start crafting a rune (or a rune pack), it keeps crafting runes at the ratios you set
/// (Air 2, Chaos 1: two Air Runes for every Chaos Rune). After each craft, the rune furthest behind its ratio is made
/// next: with its own recipe, or (Craft rune packs) with an unlocked pack that gives it, whichever gives the most of
/// the runes you want per craft. The game's own numbers for each recipe are used (its Stats.Products and
/// DoublingChance), so your potion and gear count. Lives in the MeowCore menu (needs mods\MeowCore).
/// Runes are picked and started with the calls the runecrafting page's buttons make: a recipe button calls
/// CraftingActionComponent.SelectRecipe, the Create button CraftingActionComponent.StartCreating. Only recipes the
/// game would let you start are picked (level met, ingredients in the bank).
/// With Mine Essence on, running out of the essence the next rune needs mines more (MiningActionComponent.SelectRock,
/// what a rock's Mine button calls) with the best Essence Imbued Pickaxe you have in the Mining toolbelt
/// (ToolbeltEquippingComponent.EquipItem, the toolbelt's equip button), then goes back to crafting.
/// Stopping the craft yourself, or starting anything else, ends it until you craft a rune again.
/// The toolbelt panel keeps runecrafting's Potion and Utility slots filled (Meow Core's ToolbeltLists), and the Tool
/// slot with Meteorite Runegrafters.
/// Use auroras follows the Runecrafting Aurora's own buttons in the rare events panel (ActiveRareBonusesEvent.Activate
/// and Pause): on, a paused or new aurora is activated; off, it is paused. Only while Auto runecraft is on.
/// </summary>
public partial class MeowRunecraft : IMod
{
    // ---------- settings (per character: mods\MeowRunecraft\settings.json) ----------
    public sealed class Settings
    {
        public bool Enabled { get; set; } = false;            // Auto runecraft
        public bool MineEssence { get; set; } = true;         // mine essence when it runs out
        public bool ShowNotifications { get; set; } = true;   // Recent Events notices: a rune it can't craft, or stopping
        public bool Sync { get; set; } = false;               // ratios from a loadout's spell and imbuement
        public string SyncLoadout { get; set; } = "";         // the loadout's id
        public Dictionary<string, int> Ratios { get; set; } = new();   // rune recipe id (no namespace) -> ratio
        public bool UsePacks { get; set; } = true;            // craft rune packs when they give more of what you want
        public bool Runegrafter { get; set; } = true;         // keep Meteorite Runegrafters in the Tool slot
        public bool SwapPickaxe { get; set; } = true;         // equip a pickaxe (first in PickaxeOrder you have) to mine essence
        public List<string> PickaxeOrder { get; set; } = new();      // pickaxe item ids, best first (filled on load)
        public List<string> PickaxeDisabled { get; set; } = new();   // pickaxes never equipped
        public bool UseAuroras { get; set; } = true;          // the Runecrafting Aurora on (or paused when off)
        public ToolbeltSettings Toolbelt { get; set; } = new();   // runecrafting's toolbelt potion and utility slots
    }

    const string Title = "Meow Runecraft";
    const string StandardRunes = "StandardRunes";   // the runecrafting category of single runes
    const int MineUntil = 1000;                     // essence mined before crafting again

    ModContext _ctx = null!;
    CharacterSettings<Settings> _store = null!;
    Settings _settings = new();
    Game? _game;
    RunecraftingEntity? _rc;
    MiningEntity? _mining;
    CombatEntity? _combat;
    List<ActiveArtisanRecipe> _runes = new();   // the standard rune recipes, in the game's order
    List<ActiveArtisanRecipe> _packs = new();   // the rune pack recipes
    Dictionary<Item, ActiveArtisanRecipe> _runeOf = new(ReferenceEqualityComparer.Instance);   // rune item -> its recipe
    Texture2D? _icon;
    readonly List<Action> _unhook = new();

    // Set by the game's events (they may come off the main thread) and acted on next frame.
    volatile bool _check;                     // pick what to craft next
    volatile bool _rcStopped, _mineStopped;   // an action stopped, not by Meow Runecraft
    volatile bool _resync;                    // the synced loadout's spells may have changed
    volatile ActiveArtisanRecipe? _picked;    // a recipe you started crafting
    volatile bool _switching;                 // Meow Runecraft is starting something: its own events are ignored
    volatile bool _checkTools;                // a toolbelt slot emptied, or a toolbelt item arrived
    volatile bool _checkAurora;               // a Runecrafting Aurora turned up, a run started, or Use auroras changed

    bool _active;                    // running: you started a rune and haven't stopped since
    bool _isMining;                  // ... and it is mining essence
    Item? _mineItem;
    ActiveArtisanRecipe? _current;   // the recipe it is crafting
    readonly Once _warned = new();   // runes already noticed as uncraftable this run

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        _store = new CharacterSettings<Settings>(ctx.Directory);
        ctx.Frame += OnFrame;
        GameSession.Opened += OnCharacterOpened;
        GameSession.Closed += OnCharacterClosed;
        GameSession.OfflineTick += OfflineTick;
        // right of the chosen category's name above the recipes, in the look of the category buttons
        _page = new PageButton<CraftingRecipeSelect>("MeowRunecraft", () => _icon, () => _win is { Valid: true, Visible: true },
            () => Ui.Toggle(_win, ShowWindow), ctx.Log)
        {
            Accept = PageFinder<CraftingRecipeSelect>.Inside<RunecraftingActiveView>,
            Beside = s => Hidden.Get(s, "CategoryHeader") as Control,
            Right = true,
            Looks = CategoryButtons,
            Text = Title,
            // On (green) while it is crafting for you, Off (grey) otherwise
            Status = () => _active && _settings.Enabled ? ("On", new Color(0.45f, 0.85f, 0.45f)) : ("Off", new Color(0.6f, 0.6f, 0.6f)),
        };
        GameBank.ItemGained += item =>
        {
            if (_isMining && ReferenceEquals(item, _mineItem)) _check = true;
            if (ReferenceEquals(item, _runegrafter)) _checkTools = true;
        };

        MeowcoreApi.RegisterFeature("meowrunecraft", Title, "Crafts runes at the ratios you set or sync from a loadout.",
            icon: () => _icon,
            open: ShowWindow,
            enabled: () => _settings.Enabled);
        MeowcoreApi.AddKey(ctx, Title, ShowWindow, Key.F6);   // F6 opens and closes the window (changeable in F1)
    }

    void OnCharacterOpened(Game game)
    {
        _game = game;
        _settings = _store.Load(game);
        var entities = game.Entities.GetAllObjects().ToList();
        _rc = entities.OfType<RunecraftingEntity>().FirstOrDefault();
        _mining = entities.OfType<MiningEntity>().FirstOrDefault();
        _combat = entities.OfType<CombatEntity>().FirstOrDefault();
        if (_rc == null) { _ctx.Log("Runecrafting not found (game updated?)."); return; }
        _icon = Ui.LoadTexture(_rc.IconPath);
        _runes = _rc.Action.ActiveRecipes.Values.Where(IsStandard).ToList();
        _runeOf = new(ReferenceEqualityComparer.Instance);
        foreach (ActiveArtisanRecipe r in _runes) _runeOf[Product(r)] = r;
        // a rune pack: any other runecrafting recipe that makes only standard runes (wherever the game files it)
        _packs = _rc.Action.ActiveRecipes.Values
            .Where(r => !IsStandard(r) && r.Recipe.Products.Count > 0 && r.Recipe.Products.All(p => _runeOf.ContainsKey(p.Item)))
            .ToList();
        ToolbeltOpened();
        Hook();
        Resume();
        _resync = true;
        _page?.Search();   // the runecrafting page may already be there
    }

    // Already crafting a rune (a save left crafting, or Auto runecraft just turned on): carry on from it.
    void Resume()
    {
        _active = _settings.Enabled && _rc?.Action.CreatingRecipe is { } creating && IsRune(creating);
        _current = _active ? _rc!.Action.CreatingRecipe : null;
        _check = _active;
        _checkAurora = true;
        RefreshPage();   // On / Off
    }

    void OnCharacterClosed(Game game)
    {
        if (_win is { Valid: true, Visible: true }) _win.Close();
        _page?.Remove();
        Unhook();
        _game = null;
        _rc = null;
        _mining = null;
        _combat = null;
        _runes = new();
        _packs = new();
        _runeOf = new(ReferenceEqualityComparer.Instance);
        _toolbelt?.Clear();
        _active = _isMining = false;
        _current = null;
    }

    // The runecrafting page's category buttons (the page's CategorySelect, beside its recipe list).
    static Control? CategoryButtons(Node recipes)
    {
        for (Node? n = recipes.GetParent(); n != null; n = n.GetParent())
            if (Hidden.Get(n, "CategorySelect") is Node bar) return PageButton<CraftingRecipeSelect>.Categories(bar);
        return null;
    }

    static bool IsStandard(ActiveArtisanRecipe r) => Ids.Local(r.Category.Id) == StandardRunes;
    bool IsRune(ActiveArtisanRecipe r) => IsStandard(r) || _packs.Contains(r);

    // ================= the game's events =================
    void Hook()
    {
        Unhook();
        if (_rc == null) return;
        var action = _rc.Action;
        EventHandler<ValueChangedEventArgs<ActiveArtisanRecipe>> creating = (_, e) =>
        {
            if (_switching) return;
            if (e.NewValue is { } r) _picked = r;
        };
        EventHandler<CraftingRecipeCreatedEventArgs<ActiveArtisanRecipe>> created = (_, _) => _check = true;
        EventHandler<ActionEventArgs> rcStopped = (_, _) => { if (!_switching) _rcStopped = true; };
        action.CreatingRecipeChanged += creating;
        action.RecipeCreated += created;
        action.Stopped += rcStopped;
        _unhook.Add(() =>
        {
            action.CreatingRecipeChanged -= creating;
            action.RecipeCreated -= created;
            action.Stopped -= rcStopped;
        });

        if (_mining?.Action is { } mine)
        {
            EventHandler<ActionEventArgs> mineStopped = (_, _) => { if (!_switching) _mineStopped = true; };
            mine.Stopped += mineStopped;
            _unhook.Add(() => mine.Stopped -= mineStopped);
        }
        _unhook.Add(Toolbelt.Watch(() => _checkTools = true));   // a toolbelt slot emptied, or a list's item arrived
        if ((_rc as IRareEventsEntity)?.RareEvents is { } rare)
        {
            EventHandler<ValueChangedEventArgs<ActiveRareBonusesEvent>> aurora = (_, _) => _checkAurora = true;
            rare.ActiveBonusesChanged += aurora;
            _unhook.Add(() => rare.ActiveBonusesChanged -= aurora);
        }
        _checkTools = true;
        HookSync();
    }

    void Unhook()
    {
        foreach (Action undo in _unhook) undo();
        _unhook.Clear();
    }

    // ================= frame loop =================
    // Runs every frame, but only acts on flags the game's events set; otherwise it returns straight away.
    void OnFrame()
    {
        if (_game == null || _rc == null || GameAccess.IsComputingOffline) return;   // flags kept until offline catch-up ends
        if (_resync) { _resync = false; Sync(); }
        Work(settingsOpen: _win is { Valid: true, Visible: true });
    }

    // During the game's offline catch-up: the same, on the game's thread, at each tick. Bank changes reach Meow Core
    // only once the catch-up ends, so while mining essence the count is read here.
    void OfflineTick(Game game)
    {
        if (_rc == null) return;
        if (_active && _isMining && _mineItem != null && GameBank.Quantity(_mineItem) >= MineUntil) _check = true;
        Work(settingsOpen: false);
    }

    // Acts on the flags the game's events set. While the window is open, the toolbelt waits for it to close.
    void Work(bool settingsOpen)
    {
        if (_checkTools && !settingsOpen)
        {
            _checkTools = false;
            if (_settings.Enabled) FillToolbelt();
        }

        // stops first: a stop and a start in the same frame is you switching to something else
        if (_rcStopped)
        {
            _rcStopped = false;
            // out of what the rune needs: pick another (or mine); stopped while it could go on: you stopped it
            if (_active && !_isMining)
            {
                if (_current != null && _rc?.Action.CanCreateRecipe(_current) == true) End();
                else _check = true;
            }
        }
        if (_mineStopped)
        {
            _mineStopped = false;
            if (_active && _isMining)
            {
                // the game stops mining when the bank has no room for it; otherwise you stopped it or started something else
                if (_mineItem != null && !GameBank.HasRoomFor(_mineItem))
                    Notify($"Bank full: can't mine {ItemText.Name(_mineItem, 2)}.", _mineItem.Icon);
                End();
            }
        }
        if (_picked is { } picked)   // you started a recipe: a rune or rune pack starts Meow Runecraft, anything else ends it
        {
            _picked = null;
            _active = _settings.Enabled && IsRune(picked);
            _isMining = false;
            _current = _active ? picked : null;
            _check = _active;
            _checkAurora = true;
            _warned.Clear();
            RefreshPage();   // On / Off
        }
        if (_checkAurora) { _checkAurora = false; FollowAurora(); }

        if (!_check) return;
        _check = false;
        if (!_active || !_settings.Enabled) return;
        try { Step(); }
        catch (Exception ex) { _ctx.Log($"Runecrafting failed: {ex.Message}"); End(); }
    }

    // The page button's On / Off (after the offline catch-up, when it comes from the game's thread).
    void RefreshPage()
    {
        if (MainThread.IsCurrent) _page?.Refresh();
        else MainThread.Post(() => _page?.Refresh());
    }

    void End()
    {
        _active = _isMining = false;
        _current = null;
        _mineItem = null;
        RefreshPage();   // On / Off
    }

    // ---------- Use auroras ----------
    // The Runecrafting Aurora follows the checkbox while Auto runecraft is on: on, a paused or new one is activated
    // (its Activate button; it is only used up while runecrafting); off, it is paused (its Pause Event button).
    void FollowAurora()
    {
        if (!_settings.Enabled || (_rc as IRareEventsEntity)?.RareEvents?.ActiveBonuses is not { } aurora) return;
        try
        {
            if (_settings.UseAuroras && !aurora.IsActivated && aurora.ChargesLeft > 0) aurora.Activate();
            else if (!_settings.UseAuroras && aurora.IsActivated) aurora.Pause();
        }
        catch (Exception ex) { _ctx.Log($"Could not activate or pause the aurora: {ex.Message}"); }
    }

    // ================= what to do next =================
    void Step()
    {
        if (_rc == null) return;
        // mining: carry on until there is enough essence again
        if (_isMining)
        {
            if (_mineItem != null && GameBank.Quantity(_mineItem) < MineUntil && _mining?.Action.IsStarted == true) return;
            _isMining = false;
            _mineItem = null;
        }

        foreach (ActiveArtisanRecipe locked in _runes.Where(r => Ratio(r) > 0 && r.Requirements?.AreMet == false))
            Warn(locked, $"Can't craft {Name(locked)}: level too low.");
        List<ActiveArtisanRecipe> ranked = Ranked();
        if (ranked.Count == 0) { End(); return; }   // no ratios set: you're crafting by hand
        for (int i = 0; i < ranked.Count; i++)
        {
            ActiveArtisanRecipe rune = ranked[i];
            List<ActiveArtisanRecipe> ways = Ways(rune);
            ActiveArtisanRecipe? can = ways.FirstOrDefault(_rc.Action.CanCreateRecipe);
            // the rune furthest behind: a better way to make it that is only out of essence is mined for first
            // (when allowed and possible), rather than taking a worse one or skipping the rune
            if (i == 0 && _settings.MineEssence)
                foreach (ActiveArtisanRecipe way in ways)
                {
                    if (way == can) break;
                    if (MissingEssence(way) is { } essence && Rock(essence) is { } rock) { Mine(essence, rock); return; }
                }
            if (can != null)
            {
                _warned.Resolved(rune);
                Craft(can);
                return;
            }
            Warn(rune, !GameBank.HasRoomFor(Product(rune)) ? $"Bank full: can't craft {Name(rune)}."
                : Missing(rune) is { } item ? $"Can't craft {Name(rune)}: not enough {ItemText.Name(item, 2)}."
                : $"Can't craft {Name(rune)}.");
        }
        Stop("nothing can be crafted (out of essence?).");
    }

    // The ways to make a rune: its own recipe and (Craft rune packs) the unlocked packs that give it, the one that gives
    // the most of the runes you want per craft first. Ties keep the rune's own recipe first (Rune Essence, not Pure).
    List<ActiveArtisanRecipe> Ways(ActiveArtisanRecipe rune)
    {
        var ways = new List<ActiveArtisanRecipe> { rune };
        if (_settings.UsePacks)
        {
            Item item = Product(rune);
            ways.AddRange(_packs.Where(p => p.Requirements?.AreMet != false && Gives(p).Any(g => ReferenceEquals(g.item, item))));
        }
        return ways.OrderByDescending(w => Math.Round(Wanted(w), 3)).ToList();   // stable: the rune's own first on ties
    }

    // How many runes you want (a ratio above 0) one craft gives on average.
    double Wanted(ActiveArtisanRecipe recipe) =>
        Gives(recipe).Where(g => _runeOf.TryGetValue(g.item, out ActiveArtisanRecipe? r) && Ratio(r) > 0).Sum(g => g.avg);

    // What one craft gives on average, with your bonuses: each product's chance x quantity (potions and gear add to
    // the quantity, and to every rune a pack rolls), x2 on a doubling roll. The game's own numbers (Stats.Products,
    // DoublingChance); the recipe's base products if those can't be read.
    static List<(Item item, double avg)> Gives(ActiveArtisanRecipe recipe)
    {
        try
        {
            double doubling = Convert.ToDouble((object)recipe.Stats.DoublingChance.Total.Value);
            return recipe.Stats.Products.Values
                .Select(v => (v.Value.Item, v.Value.Chance * v.Value.Quantity * (1 + Math.Clamp(doubling, 0, 1))))
                .ToList();
        }
        catch
        {
            return recipe.Recipe.Products.Select(p => (p.Item, p.Chance * p.Quantity)).ToList();
        }
    }

    // The standard runes with a ratio that you can craft, the one furthest behind its ratio first
    // (bank / ratio, the casts it allows); ties keep the rune being crafted, then the game's order.
    List<ActiveArtisanRecipe> Ranked() =>
        _runes.Where(r => Ratio(r) > 0 && r.Requirements?.AreMet != false)
            .OrderBy(r => (double)GameBank.Quantity(Product(r)) / Ratio(r))
            .ThenBy(r => r == _current ? 0 : 1)
            .ToList();

    int Ratio(ActiveArtisanRecipe r) => _settings.Ratios.GetValueOrDefault(Ids.Local(r.Recipe.Id));

    static Item Product(ActiveArtisanRecipe r) => r.Recipe.Products[0].Item;

    // An ingredient the rune needs more of than the bank has.
    static Item? Missing(ActiveArtisanRecipe rune) =>
        rune.Recipe.Ingredients.Items.FirstOrDefault(i => GameBank.Quantity(i.Item) < i.Quantity)?.Item;

    static string Name(ActiveArtisanRecipe rune) => rune.Recipe.DisplayName.Text;

    // A rune with a ratio can't be crafted: say so once (again only after it has been crafted).
    void Warn(ActiveArtisanRecipe rune, string text)
    {
        if (_warned.First(rune)) Notify(text, rune.Icon);
    }

    // The rune's Select and Create buttons.
    void Craft(ActiveArtisanRecipe rune)
    {
        var action = _rc!.Action;
        _current = rune;
        if (action.CreatingRecipe == rune) return;   // already on it (Create on the same rune would stop it)
        _switching = true;
        try
        {
            if (action.SelectedRecipe != rune) action.SelectRecipe(rune);
            action.StartCreating();
        }
        finally { _switching = false; }
    }

    // ---------- Mine Essence ----------
    static readonly string[] Pickaxes = { "EssenceImbuedPickaxe", "EssenceImbuedPickaxeDamaged" };   // best first (the default order)
    List<Item> _pickaxes = new();   // the pickaxe items, in the default order

    // The pickaxes, and your order for them (best first unless you changed it).
    void LoadPickaxes()
    {
        var items = _game?.Data.GetDataRegistryOutput<Item>().GetAllObjects();
        _pickaxes = items == null ? new() : Pickaxes.Select(id => items.FirstOrDefault(i => Ids.Local(i.Id) == id)).OfType<Item>().ToList();
        var order = _settings.PickaxeOrder;
        order.RemoveAll(id => _pickaxes.All(p => p.Id != id));
        foreach (Item p in _pickaxes) if (!order.Contains(p.Id)) order.Add(p.Id);
    }

    // An essence the rune needs more of than the bank has, if it is one a rock gives.
    Item? MissingEssence(ActiveArtisanRecipe rune) =>
        rune.Recipe.Ingredients.Items.Where(i => GameBank.Quantity(i.Item) < i.Quantity).Select(i => i.Item)
            .FirstOrDefault(item => Rock(item) != null);

    // The rock that gives the item, if you can mine it (and the bank has room for it).
    MiningRock? Rock(Item item) => !GameBank.HasRoomFor(item) ? null :
        _mining?.Action.Rocks.Values.FirstOrDefault(r => ReferenceEquals(r.Recipe.Product?.Item, item) && r.Recipe.Requirements?.AreMet != false);

    void Mine(Item essence, MiningRock rock)
    {
        if (_mining == null || _game == null) return;
        if (_settings.SwapPickaxe)
        {
            var pickaxes = _settings.PickaxeOrder.Where(id => !_settings.PickaxeDisabled.Contains(id))
                .Select(id => _pickaxes.FirstOrDefault(p => p.Id == id)).OfType<Item>();
            try { ToolbeltLists.EquipFirst(_mining, "MiningTool", pickaxes); }
            catch (Exception ex) { _ctx.Log($"Could not equip a pickaxe: {ex.Message}"); }
        }

        _isMining = true;
        _mineItem = essence;
        _current = null;
        if (_mining.Action.IsStarted && _mining.Action.CurrentRock == rock) return;   // the Mine button on the same rock stops it
        _switching = true;
        try { _mining.Action.SelectRock(rock); }
        finally { _switching = false; }
        if (!_mining.Action.IsStarted) Stop($"couldn't mine {ItemText.Name(essence, 2)}.");
    }

    // Nothing more to do: stop and say why.
    void Stop(string why)
    {
        End();
        Notify($"Stopped: {why}");
    }

    // A Recent Events notice (a toast if that fails), when Show notifications is on.
    void Notify(string text, Texture2D? icon = null)
    {
        if (_settings.ShowNotifications && _game != null) RecentEvents.Notice(_game, Title, text, icon ?? _icon, _ctx.Log);
    }

    void SaveSettings()
    {
        _check = _checkTools = true;   // ratios or switches changed: maybe another rune now, or other toolbelt items
        if (_game != null) _store.Save(_game, _settings);
    }
}
