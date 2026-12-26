using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Core;                              // ValueChangedEventArgs
using GamesByMalcs.Melvor2.Components.MasteryGuild;           // MasteryGuildTaskEventArgs
using GamesByMalcs.Melvor2.Components.Statistics;             // ItemStatisticCondition
using GamesByMalcs.Melvor2.Entities.Farming.Goals;            // HarvestRecipeGoal
using GamesByMalcs.Melvor2.Core.CostTracking;                 // CostTracker
using GamesByMalcs.Melvor2.Core.InventoryWalletTransactions;  // InventoryWalletTransactionResult
using GamesByMalcs.Melvor2.Data.Currencies;                   // Currency
using GamesByMalcs.Melvor2.Data.Items;                        // Item
using GamesByMalcs.Melvor2.Entities.Farming;                  // FarmingEntity, ActiveFarmingPlot, FarmingRecipe
using GamesByMalcs.Melvor2.Entities.Shop;                     // ShopPurchase
using GamesByMalcs.Melvor2.Components.Shop;                   // ShopComponent
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowFarm;

/// <summary>
/// Meow Farm: seed priorities for farming plots. Lives in the MeowCore menu (needs mods\MeowCore).
/// Melvor Idle 2 already auto plants, harvests and waters (its own automation, with its own costs), but it
/// always replants the seed picked on the plot and stops when you run out. Meow Farm only picks the plot's seed,
/// with ActiveFarmingPlot.SelectRecipe (what the plot's seed menu calls), following a priority you set per plot type.
/// It can also pick the plot's compost the same way (ActiveFarmingPlot.SelectCompost, what the plot's compost menu
/// calls), so Auto Compost keeps going with the next compost you have.
/// A plot the game's Auto Plant left empty is planted with its own Plant button (ActiveFarmingPlot.Plant), only while you
/// could pay for an auto plant. It never harvests or composts itself.
/// The game's automation is paid in Wine (bought in the shop); Meow Farm can keep a stock of it topped up with the
/// shop's own purchase call (ShopComponent.ProcessPurchase, what the shop's Buy button calls), at the shop's price.
/// </summary>
public partial class MeowFarm : IMod
{
    // ---------- settings (per character: mods\MeowFarm\settings.json) ----------
    public sealed class Settings
    {
        public bool Enabled { get; set; } = false;                                   // master switch: off = nothing is changed
        public bool ShowNotifications { get; set; } = true;                          // the Recent Events notices
        public bool WorkOffline { get; set; } = true;                                // also during the game's offline catch-up
        public bool AutoBuyWine { get; set; } = false; 
        public int WineKeep { get; set; } = 1000;                                    // buy Wine when the bank has fewer than this
        public bool SyncWine { get; set; } = true;                                   // keep = a day's estimated use plus a quarter
        public long WineMinGold { get; set; } = 100_000;
        public int GoldDefaults { get; set; } = 0;   // 1: the old 1,000,000 GP floor default was moved to 100,000                                     // never let buying Wine take gold below this
        public Dictionary<string, CategorySettings> Farming { get; set; } = new();   // by farming category id
        public List<string> IgnoredPlots { get; set; } = new();                      // farming plot ids
        public MillSettings Mill { get; set; } = new();                              // the grain mill (MeowFarm.Mill.cs)
        public ToolbeltSettings Toolbelt { get; set; } = new();                      // farming's toolbelt (MeowFarm.Toolbelt.cs)
    }

    public sealed class CategorySettings
    {
        public bool Enabled { get; set; } = false;
        public string Priority { get; set; } = PriorityCustom;
        public List<string> Order { get; set; } = new();      // seed (recipe) ids, first = most wanted
        public List<string> Disabled { get; set; } = new();   // seeds never picked
        public bool CompostEnabled { get; set; } = true;
        public List<string> CompostOrder { get; set; } = new();      // compost item ids, first = most wanted
        public List<string> CompostDisabled { get; set; } = new();   // composts never picked
        public int CompostDefaults { get; set; } = 0;                // which compost defaults have been applied
        public int SeedDefaults { get; set; } = 0;                   // which seed defaults have been applied
        public Dictionary<string, bool> Switches { get; set; } = new();   // the automation buttons, by name (all on to start with)
    }

    const string PriorityCustom = "custom";
    const string PriorityLowest = "lowest";
    const string PriorityMastery = "mastery";
    const string PriorityXp = "xp";
    const string PriorityGp = "gp";
    static readonly (string id, string label)[] Priorities =
    {
        (PriorityCustom, "Custom order"),
        (PriorityXp, "XP / hour"),
        (PriorityGp, "GP / hour"),
        (PriorityLowest, "Fewest crops in bank"),
        (PriorityMastery, "Mastery tasks"),
    };
    // The plot types that can sort by XP / hour and GP / hour.
    static readonly HashSet<string> RateCategories = new() { "Allotments", "Herbs", "Trees", "Orchard" };
    static bool HasRates(ActiveFarmingCategory cat) => RateCategories.Contains(Ids.Local(cat.Data.Id));

    const string Title = "Meow Farm";

    ModContext _ctx = null!;
    CharacterSettings<Settings> _store = null!;
    Settings _settings = new();
    Game? _game;
    FarmingEntity? _farming;
    Texture2D? _icon;
    PageButton<FarmingCategorySelect>? _page;

    // Nothing is polled. The game's farming events (a seed planted, a crop grown or harvested, a plot composted,
    // automation costs paid, a seed unlocked, a plot bought) and bank gains of the items farming uses (seeds, crops,
    // composts, Wine) set these flags, and the next frame acts on them. Also set on load and on a setting change.
    // The flags may be set off the main thread. Wine is checked on the same events, so it is bought right after the
    // game's automations use some (or a crop grows, is planted or harvested).
    volatile bool _checkFarm, _checkWine, _checkLocks, _plotsBought;
    HashSet<Item> _needed = new();   // locked in the bank while auto farm is on
    FarmingPassiveComponent? _watched;
    readonly List<Action> _unwatch = new();
    HashSet<Item> _farmItems = new();

    // ui
    IWin? _win;
    BaseButton? _wineCheck;
    BaseButton? _wineSync;
    SpinBox? _wineKeep;
    SpinBox? _wineFloor;
    BaseButton? _master, _notifyCheck, _offlineCheck;
    GridContainer? _panels;
    List<ActiveFarmingCategory> _categories = new();

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        _store = new CharacterSettings<Settings>(ctx.Directory);
        ctx.Frame += OnFrame;
        _page = new PageButton<FarmingCategorySelect>("MeowFarm", () => _icon, () => _win is { Valid: true, Visible: true }, ToggleWindow, ctx.Log)
        {
            Shown = () => _checkFarm = true,   // the farming page opened: look for empty plots to plant
        };

        GameSession.Opened += OnCharacterOpened;
        GameSession.Closed += OnCharacterClosed;
        GameSession.OfflineTick += OfflineTick;
        GameSession.OfflineEnded += _ => { _checkFarm = _checkWine = _checkLocks = true; WineOfflineNotice(); };   // notices and locks wait for this

        MeowcoreApi.RegisterFeature("meowfarm", Title, "Picks seeds, compost and toolbelt items.",
            icon: () => _icon,
            open: ShowWindow,
            enabled: () => _settings.Enabled);   // green while auto farm is on, grey while off
        MeowcoreApi.AddKey(ctx, Title, ShowWindow, Key.F4);   // F4 opens and closes the window (changeable in F1)
    }

    void OnCharacterOpened(Game game)
    {
        _game = game;
        _settings = _store.Load(game);
        if (_settings.GoldDefaults < 1)
        {
            if (_settings.WineMinGold == 1_000_000) _settings.WineMinGold = 100_000;   // the old default, never changed
            _settings.GoldDefaults = 1;
        }
        _farming = game.Entities.GetAllObjects().OfType<FarmingEntity>().FirstOrDefault();
        if (_farming == null) _ctx.Log("Farming not found (game updated?).");
        _icon = Ui.LoadTexture(_farming?.IconPath);
        _categories = _farming?.Passive.ActiveCategories.Values.ToList() ?? new();
        foreach (var cat in _categories) Category(cat);   // fill in new categories and seeds
        _boughtPlots = BoughtPlots();
        ToolbeltOpened();
        Watch();
        _checkFarm = _checkWine = true;   // whatever is already due (during the offline catch-up when it is on)
        MillOpened();
        _page?.Search();   // the farming page may already be there
    }

    void OnCharacterClosed(Game game)
    {
        if (_win is { Valid: true, Visible: true }) _win.Close();   // saves under the character it belongs to
        _page?.Remove();
        Unwatch();
        MillClosed();
        _game = null;
        _farming = null;
        _categories = new();
        _toolbelt?.Clear();
    }

    // ================= frame loop =================
    // Runs every frame, but only acts on flags the game's events set; otherwise it returns straight away.
    void OnFrame()
    {
        if (_game != null) MillFrame();      // the grain mill panel and automation
        if (_plotsBought && _game != null && !GameAccess.IsComputingOffline) { _plotsBought = false; MatchNewPlots(); }
        if (_game == null || !_settings.Enabled || GameAccess.IsComputingOffline || _watched is not { } farm) return;   // flags kept for later
        if (_checkWine)
        {
            _checkWine = false;
            if (_settings.AutoBuyWine) WineResult(farm.Shop, BuyWine(farm.Shop));
        }
        if (_checkLocks)
        {
            _checkLocks = false;
            LockNeeded();
        }
        if (_checkFarm && _win is not { Valid: true, Visible: true })   // waits while the settings are being changed
        {
            _checkFarm = false;
            FollowSeeds();
            PickSeeds(farm);
            Toolbelt.Equip();
            PlantEmptyPlots(farm);
        }
    }

    // During the game's offline catch-up (Work while offline on): the same work, on the game's thread, at the tick
    // after one of the game's events asked for it. Notices and locks wait until it ends. The mill likewise.
    void OfflineTick(Game game)
    {
        MillOfflineTick();   // the mill has its own switches
        if (!_settings.Enabled || !_settings.WorkOffline || _watched is not { } farm) return;
        if (_checkWine)
        {
            _checkWine = false;
            if (_settings.AutoBuyWine) WineResult(farm.Shop, BuyWine(farm.Shop));
        }
        if (_checkFarm)
        {
            _checkFarm = false;
            FollowSeeds();
            PickSeeds(farm);
            Toolbelt.Equip();
            PlantEmptyPlots(farm);
        }
    }

    // ---------- plots cleared by hand ----------
    // Set by the game while its Clear Plot button (ActiveFarmingPlot.Reset) empties the plot; it then runs no automation.
    static readonly FieldInfo? s_wasCleared = typeof(ActiveFarmingPlot).GetField("_wasCleared", BindingFlags.Instance | BindingFlags.NonPublic);

    static bool WasCleared(ActiveFarmingPlot plot) => s_wasCleared?.GetValue(plot) is true;

    // A cleared plot is meant to stay empty: ignored (first, so the buttons leave it), with Auto Plant and Auto Compost off.
    void IgnoreCleared(ActiveFarmingCategory cat, ActiveFarmingPlot plot)
    {
        if (!_settings.Enabled || _settings.IgnoredPlots.Contains(plot.Plot.Id)) return;
        _settings.IgnoredPlots.Add(plot.Plot.Id);
        SaveSettings();
        try
        {
            plot.AutoPlant = false;
            if (cat.Data.CanCompost) plot.AutoCompost = false;
        }
        catch (Exception ex) { _ctx.Log($"Ignoring a cleared {cat.Data.Id} plot failed: {ex.Message}"); }
        RedrawToggles();
        if (_game == null || !_settings.ShowNotifications) return;
        int number = cat.Plots.Where(p => p.IsPurchased).ToList().IndexOf(plot) + 1;   // as numbered under "Ignore plots"
        RecentEvents.Notice(_game, Title, $"{cat.Data.DisplayName.Text} plot {number} was cleared by hand, so it's now ignored.", cat.Data.Icon, _ctx.Log);
    }

    // ---------- empty plots ----------
    // The game's Auto Plant only replants straight after a harvest (on the plot's state change). A plot that is empty
    // anyway (it couldn't pay then, you emptied it, or Auto Plant was just switched on) would stay empty until planted by
    // hand, so it is planted with the plot's Plant button: Auto Plant on, automation unlocked for its seed, not ignored,
    // and only while you could pay for an auto plant (by hand costs no Wine; out of Wine must still stop the farm).
    void PlantEmptyPlots(FarmingPassiveComponent farm)
    {
        foreach (ActiveFarmingCategory cat in _categories)
            foreach (ActiveFarmingPlot plot in cat.Plots)
            {
                if (!plot.IsPurchased || !plot.AutoPlant || !plot.CanPlant || _settings.IgnoredPlots.Contains(plot.Plot.Id)) continue;
                try
                {
                    ActiveFarmingRecipe? seed = plot.SelectedRecipe;
                    if (seed == null || !HasAutomation(seed.Recipe)) continue;
                    if (!plot.CanPlantSelectedRecipe() || !CanPayAutomation(farm, seed)) continue;
                    plot.Plant();
                }
                catch (Exception ex) { _ctx.Log($"Could not plant a {cat.Data.Id} plot: {ex.Message}"); }
            }
    }

    // Whether the automation cost of this seed (what Auto Plant pays) is in the bank: checked, not paid.
    static bool CanPayAutomation(FarmingPassiveComponent farm, ActiveFarmingRecipe seed) =>
        (seed.Stats.AutomationItemCost == null && seed.Stats.AutomationCurrencyCost == null)
        || farm.GetRecipeAutomationCostsTransaction(seed.Stats).Validate() == InventoryWalletTransactionResult.Success;

    void Watch()
    {
        Unwatch();
        if (_farming?.Passive is not { } farm) return;
        _watched = farm;
        void Both() { _checkFarm = true; _checkWine = true; }
        EventHandler<FarmingPlotRecipeEventArgs> recipe = (_, _) => Both();
        EventHandler<FarmingRecipeHarvestedEventArgs> harvested = (_, _) => Both();
        EventHandler<PlotCompostedEventArgs> composted = (_, _) => Both();
        EventHandler<FarmingAutomationEventArgs> paid = (_, _) => Both();
        EventHandler costsChanged = (_, _) => Both();
        farm.RecipePlanted += recipe; farm.RecipeGrown += recipe; farm.RecipeHarvested += harvested;
        farm.PlotComposted += composted; farm.AutomationCostsConsumed += paid; farm.AutomationCostsChanged += costsChanged;
        _unwatch.Add(() =>
        {
            farm.RecipePlanted -= recipe; farm.RecipeGrown -= recipe; farm.RecipeHarvested -= harvested;
            farm.PlotComposted -= composted; farm.AutomationCostsConsumed -= paid; farm.AutomationCostsChanged -= costsChanged;
        });
        foreach (ActiveFarmingCategory cat in _categories)
        {
            EventHandler<ValueChangedEventArgs<int>> changed = (_, _) => { Both(); _checkLocks = true; };
            EventHandler<ValueChangedEventArgs<int>> bought = (_, _) => { Both(); _checkLocks = true; _plotsBought = true; };
            cat.UnlockedRecipeCountChanged += changed; cat.PurchasedPlotCountChanged += bought;
            _unwatch.Add(() => { cat.UnlockedRecipeCountChanged -= changed; cat.PurchasedPlotCountChanged -= bought; });
            // a plot's Auto Plant or Auto Compost switched: its seed and compost are picked (or left) from now on
            EventHandler<ValueChangedEventArgs<bool>> auto = (_, _) => { Both(); _checkLocks = true; };
            foreach (ActiveFarmingPlot plot in cat.Plots)
            {
                EventHandler<ValueChangedEventArgs<IFarmingPlotState>> state = (_, _) =>
                {
                    if (WasCleared(plot)) IgnoreCleared(cat, plot);   // at once: the flag is only up during this event
                    Both();   // emptied: it may need planting
                };
                plot.AutoPlantChanged += auto; plot.AutoCompostChanged += auto; plot.StateChanged += state;
                _unwatch.Add(() => { plot.AutoPlantChanged -= auto; plot.AutoCompostChanged -= auto; plot.StateChanged -= state; });
            }
            WatchSwitches(cat);
        }
        if (_farming?.MasteryGuild is { } guild)   // a task done: the next one may want a different seed
        {
            EventHandler<MasteryGuildTaskEventArgs> done = (_, _) => Both();
            guild.TaskCompleted += done;
            _unwatch.Add(() => guild.TaskCompleted -= done);
        }

        // the items farming cares about, for the bank's ItemGained (seeds, crops, composts, Wine)
        _farmItems = new HashSet<Item>();
        foreach (ActiveFarmingCategory cat in _categories)
            foreach (FarmingRecipe r in cat.Recipes)
            {
                if (r.Product?.Item is { } crop) _farmItems.Add(crop);
                foreach (var seed in r.Ingredients?.Items ?? Enumerable.Empty<ItemQuantity>()) _farmItems.Add(seed.Item);
                foreach (var cost in r.AutomationCosts?.Items ?? Enumerable.Empty<ItemQuantity>()) _farmItems.Add(cost.Item);
            }
        foreach (Item c in CompostItems()) _farmItems.Add(c);
        foreach (Item t in Toolbelt.Items) _farmItems.Add(t);
        _unwatch.Add(Toolbelt.Watch(Both));   // a toolbelt slot emptied
        if (WinePurchase(farm.Shop)?.Provides.Items[0].Item is { } wine) _farmItems.Add(wine);
        Action<Item> gained = item =>
        {
            if (!_farmItems.Contains(item)) return;
            Both();
            if (_settings.Enabled && _needed.Contains(item)) GameBank.Lock(item);   // before Meow Sell (if installed) can sell it
        };
        GameBank.ItemGained += gained;
        _unwatch.Add(() => GameBank.ItemGained -= gained);

        Both();   // whatever is already due
        _checkLocks = true;
    }

    void Unwatch()
    {
        foreach (Action undo in _unwatch)
        {
            try { undo(); } catch { }
        }
        _unwatch.Clear();
        _watched = null;
        _needed = new HashSet<Item>();
        _wineWarned = false;
        _noSeedsWarned.Clear();
        _noFlower.Clear();
        _offlineWine = default;
    }

    // ================= Wine for the game's automation =================

    // How much Wine to keep: with Sync on, a day of the game's estimated use on every plot plus 25%, rounded up to 100.
    int WineTarget() => _settings.SyncWine ? SyncedWineKeep() : _settings.WineKeep;

    int SyncedWineKeep()
    {
        double perDay = _categories.Sum(c => c.Plots.Sum(WinePerDay));
        return (int)Math.Min(1_000_000, Math.Ceiling(perDay * 1.25 / 100) * 100);
    }

    // The keep box shows the synced amount (and can't be typed in) while Sync is on.
    void ShowWineKeep()
    {
        if (_wineKeep == null || !GodotObject.IsInstanceValid(_wineKeep)) return;
        _wineKeep.SetValueNoSignal(WineTarget());
        _wineKeep.Editable = !_settings.SyncWine;
    }

    // The shop's Wine purchase (100 GP for 1 Wine in the game's data).
    static ShopPurchase? WinePurchase(ShopComponent shop) => shop.Purchases.FirstOrDefault(p =>
        Ids.Local(p.Id) == "Wine" && p.Provides?.Items.Count == 1 && Ids.Local(p.Provides.Items[0].Item.Id) == "Wine");

    // Top the bank's Wine back up to the amount you keep, buying only what you can afford, through the shop's Buy.
    // Null when it is topped up (or nothing was needed); otherwise why it couldn't buy all it wanted.
    string? BuyWine(ShopComponent shop)
    {
        if (WinePurchase(shop) is not { } wine) return null;
        int have = GameBank.Quantity(wine.Provides.Items[0].Item);
        int perBuy = Math.Max(1, wine.Provides.Items[0].Quantity);
        int want = (WineTarget() - have + perBuy - 1) / perBuy;
        if (want <= 0) return null;
        if (!wine.Requirements.AreMet) return "not unlocked";   // its Buy button is disabled too
        int wanted = want;
        string? reason = null;
        try
        {
            using (CostTracker costs = shop.GetPurchaseCostTracker(wine))
                if (costs.MaxAffordable < want) { want = costs.MaxAffordable; reason = "not enough gold"; }
            // the gold floor: only spend what is above it (by the shop's listed price; discounts only leave more)
            foreach (var price in wine.Costs.Currencies)
            {
                if (price.Quantity <= 0) continue;
                long spare = shop.Wallet.GetQuantity(price.Currency) - _settings.WineMinGold;
                int allowed = (int)Math.Min(int.MaxValue, Math.Max(0, spare / price.Quantity));
                if (allowed < want) { want = allowed; reason = $"gold floor of {_settings.WineMinGold:N0} GP"; }
            }
            int capped = shop.CapPurchaseQuantity(wine, want);
            if (capped < want) { want = capped; reason ??= "shop limit"; }
            if (want <= 0) return reason ?? "shop limit";
            var currency = wine.Costs.Currencies.FirstOrDefault(c => c.Quantity > 0)?.Currency;
            long before = currency != null ? shop.Wallet.GetQuantity(currency) : 0;
            InventoryWalletTransactionResult result = shop.ProcessPurchase(wine, want);
            if (result != InventoryWalletTransactionResult.Success)
            {
                _ctx.Log($"Could not buy Wine: {result}");
                return "purchase failed";
            }
            Item item = wine.Provides.Items[0].Item;
            long spent = currency != null ? before - shop.Wallet.GetQuantity(currency) : 0;
            if (GameSession.Offline)   // the catch-up: one notice for all of it, when it ends
                _offlineWine = (item, _offlineWine.qty + (long)want * perBuy, currency ?? _offlineWine.currency, _offlineWine.gold + spent);
            else if ((long)want * perBuy * 4 >= WineTarget())   // a quarter of the keep or more: say what it cost
                WineBoughtNotice(item, (long)want * perBuy, currency, spent);
            return want < wanted ? reason : null;
        }
        catch (Exception ex)
        {
            _ctx.Log($"Could not buy Wine: {ex.Message}");
            return "purchase failed";
        }
    }

    // Wine bought during the offline catch-up, told once it ends.
    (Item? item, long qty, Currency? currency, long gold) _offlineWine;

    void WineOfflineNotice()
    {
        var w = _offlineWine;
        _offlineWine = default;
        if (w.item != null && w.qty * 4 >= WineTarget()) WineBoughtNotice(w.item, w.qty, w.currency, w.gold);
    }

    void WineBoughtNotice(Item item, long qty, Currency? currency, long gold)
    {
        if (!_settings.ShowNotifications || _game == null) return;
        string cost = currency == null ? "" : $" for {RecentEvents.Icon(currency.Icon)}[b]{gold:N0}[/b]";
        RecentEvents.Post(_game, Title, $"Bought {RecentEvents.ItemIcon(item)}{RecentEvents.Count(item, qty)}{cost}.", item.Icon, log: _ctx.Log);
    }

    // A Recent Events notice the first time buying Wine falls short, and again only after it has worked since.
    bool _wineWarned;

    void WineResult(ShopComponent shop, string? failed)
    {
        if (failed == null) { _wineWarned = false; return; }
        if (_wineWarned || _game == null) return;
        _wineWarned = true;
        if (!_settings.ShowNotifications) return;
        Item? wine = WinePurchase(shop)?.Provides.Items[0].Item;
        int have = wine != null ? GameBank.Quantity(wine) : 0;
        // the list shows icons only inline (the entry's own icon is for the rare-event popup)
        string text = $"Couldn't buy {RecentEvents.Icon(wine?.Icon)}Wine ({failed}). [b]{have:N0}[/b] left.";
        if (!RecentEvents.Post(_game, Title, text, wine?.Icon, log: _ctx.Log))
            Ui.Toast($"Couldn't buy Wine ({failed})", wine?.Icon);
    }

    // Locks what Meow Farm uses while auto farm is on (the Wine it buys, and the seeds and composts left on in each
    // plot type's lists), with the bank's own lock, so they aren't sold. Never unlocks anything.
    void LockNeeded()
    {
        _needed = new HashSet<Item>();
        if (!_settings.Enabled || _watched is not { } farm) return;
        if (_settings.AutoBuyWine && WinePurchase(farm.Shop)?.Provides.Items[0].Item is { } wine) _needed.Add(wine);
        foreach (ActiveFarmingCategory cat in _categories)
        {
            if (!_settings.Farming.TryGetValue(cat.Data.Id, out CategorySettings? s)) continue;
            var plots = cat.Plots.Where(p => p.IsPurchased && !_settings.IgnoredPlots.Contains(p.Plot.Id)).ToList();
            if (s.Enabled && plots.Any(p => p.AutoPlant))   // seeds are only picked for plots with Auto Plant on
            {
                var off = new HashSet<string>(s.Disabled);
                foreach (FarmingRecipe r in cat.Recipes)
                    if (!off.Contains(r.Id))
                        foreach (var seed in r.Ingredients?.Items ?? Enumerable.Empty<ItemQuantity>()) _needed.Add(seed.Item);
            }
            if (s.CompostEnabled && cat.Data.CanCompost && plots.Any(p => p.AutoCompost))   // likewise Auto Compost
                foreach (Item c in CompostItems()) if (!s.CompostDisabled.Contains(c.Id)) _needed.Add(c);
        }
        foreach (Item t in Toolbelt.Needed()) _needed.Add(t);
        foreach (Item item in _needed) GameBank.Lock(item);
    }

    // ================= farming: seed priorities =================

    // The settings for a category, with any seeds it doesn't list yet added at the end (highest level first by default).
    CategorySettings Category(ActiveFarmingCategory cat)
    {
        string id = cat.Data.Id;
        if (!_settings.Farming.TryGetValue(id, out CategorySettings? s))
        {
            s = new CategorySettings();
            foreach (Automation a in Automations.Where(a => a.Applies(cat.Data))) s.Switches[a.Name] = true;   // all four buttons on
            _settings.Farming[id] = s;
        }
        var known = new HashSet<string>(s.Order);
        var all = cat.Recipes.Select(r => r.Id).ToHashSet();
        s.Order.RemoveAll(r => !all.Contains(r));   // seeds the game no longer has
        foreach (FarmingRecipe r in DefaultOrder(cat)) if (!known.Contains(r.Id)) s.Order.Add(r.Id);

        bool bins = Ids.Local(id) == "CompostBins";
        if (s.SeedDefaults < 1)   // seeds on to start with, fewest crops first (flowers and Compost Bins: custom order)
        {
            s.Enabled = true;
            if (!IsFlowers(cat) && !bins) s.Priority = PriorityLowest;
        }
        else if (s.SeedDefaults < 2 && bins && s.Priority == PriorityLowest && s.Order.SequenceEqual(CoalmpostAt(cat, 2).Select(r => r.Id)))
        {
            s.Priority = PriorityCustom;   // still as it used to start out (Coalmpost third): the new start
            s.Order = DefaultOrder(cat).Select(r => r.Id).ToList();
        }
        if (s.SeedDefaults is >= 1 and < 4 && IsFlowers(cat) && StartedFlowers(cat, s))
        {
            s.Enabled = true;   // still as it used to start out: the new start
            s.Order = DefaultOrder(cat).Select(r => r.Id).ToList();
            s.Disabled.Clear();
        }
        s.SeedDefaults = 4;

        List<string> composts = DefaultCompostOrder(id).Select(i => i.Id).ToList();
        List<string> compostsOff = composts.Where(c => !StartsOn(id, c)).ToList();
        if (s.CompostDefaults < 2)
        {
            s.CompostOrder = composts.ToList();
            s.CompostDisabled = compostsOff;
        }
        else if (s.CompostDefaults < 6)   // the order and what's on: each changed only if still as it used to start out
        {
            if (s.CompostOrder.SequenceEqual(CompostsBy(CoalmpostLast).Select(i => i.Id))
                || s.CompostOrder.SequenceEqual(CompostsBy(CoalmpostSecond).Select(i => i.Id))) s.CompostOrder = composts.ToList();
            if (s.CompostDisabled.ToHashSet().SetEquals(composts.Where(c => Ids.Local(c) != "Fertiliser"))) s.CompostDisabled = compostsOff;
        }
        if (s.CompostDefaults < 3) s.CompostEnabled = true;   // compost picking on to start with
        s.CompostDefaults = CompostDefaultsVersion;
        var knownCompost = new HashSet<string>(s.CompostOrder);
        s.CompostOrder.RemoveAll(c => !composts.Contains(c));
        foreach (string c in composts)
            if (!knownCompost.Contains(c)) { s.CompostOrder.Add(c); s.CompostDisabled.Add(c); }   // new composts start off
        return s;
    }

    // The game lists a plot type's seeds lowest level first; the default priority is highest level first.
    // Compost Bins: Coalmpost second. Flowers: by what they give (crops, Wine, XP, compost, disease, pests).
    static readonly string[] FlowerOrder = { "Nasturtium", "Chamomile", "Marigold", "WhiteLily", "Sunflower", "Rosemary" };

    static List<FarmingRecipe> DefaultOrder(ActiveFarmingCategory cat) => IsFlowers(cat)
        ? Enumerable.Reverse(cat.Recipes).OrderBy(r => FlowerRank(r.Id)).ToList()
        : CoalmpostAt(cat, 1);

    // Flower settings nobody changed: an order a version started with, and nothing off but maybe Rosemary.
    static bool StartedFlowers(ActiveFarmingCategory cat, CategorySettings s)
    {
        string[] earlier = { "Marigold", "Nasturtium", "Sunflower", "WhiteLily", "Chamomile", "Rosemary" };
        return s.Disabled.All(id => Ids.Local(id) == "Rosemary")
            && (s.Order.SequenceEqual(Enumerable.Reverse(cat.Recipes).Select(r => r.Id))
                || s.Order.Select(Ids.Local).SequenceEqual(earlier));
    }

    // Listed ones in that order, then any new flower.
    static int FlowerRank(string id)
    {
        int rank = Array.IndexOf(FlowerOrder, Ids.Local(id));
        return rank < 0 ? int.MaxValue : rank;
    }

    static List<FarmingRecipe> CoalmpostAt(ActiveFarmingCategory cat, int place)
    {
        List<FarmingRecipe> list = Enumerable.Reverse(cat.Recipes).ToList();
        if (Ids.Local(cat.Data.Id) == "CompostBins" && list.FirstOrDefault(r => Ids.Local(r.Id) == "Coalmpost") is { } coal)
        {
            list.Remove(coal);
            list.Insert(Math.Min(place, list.Count), coal);
        }
        return list;
    }

    static bool IsFlowers(ActiveFarmingCategory cat) =>
        Ids.Local(cat.Data.Id).Contains("Flower", StringComparison.OrdinalIgnoreCase)
        || cat.Data.DisplayName.Text.Contains("Flower", StringComparison.OrdinalIgnoreCase);

    // The game's compost items, in the order its compost menu shows them.
    IReadOnlyList<Item> CompostItems() => _farming?.Passive.CompostItems ?? (IReadOnlyList<Item>)Array.Empty<Item>();

    // Best compost first, by how much extra crop it gives (the game's data: Ultra Compost +60%, Coalmpost +50% and +50%
    // XP but grows 50% slower, Super Compost +45%, Compost +40%, Fertiliser +30%). Trees: Coalmpost first.
    // Allotments and Mill Farm: Coalmpost last. Composts not listed here go last.
    const int CompostDefaultsVersion = 6;
    static readonly string[] CoalmpostSecond = { "UltraCompost", "Coalmpost", "SuperCompost", "Compost", "Fertiliser" };
    static readonly string[] CoalmpostLast = { "UltraCompost", "SuperCompost", "Compost", "Fertiliser", "Coalmpost" };
    static readonly string[] TreeCompostOrder = { "Coalmpost", "UltraCompost", "SuperCompost", "Compost", "Fertiliser" };

    IEnumerable<Item> DefaultCompostOrder(string category) => CompostsBy(Ids.Local(category) switch
    {
        "Trees" => TreeCompostOrder,
        "Allotments" or "MillFarm" => CoalmpostLast,
        _ => CoalmpostSecond,
    });

    IEnumerable<Item> CompostsBy(string[] order) => CompostItems()
        .OrderBy(i => { int r = Array.IndexOf(order, Ids.Local(i.Id)); return r < 0 ? int.MaxValue : r; });

    // Fertiliser everywhere, and for Herbs all of them, Trees Coalmpost, Orchard Super Compost and Compost (from corn and onions).
    static bool StartsOn(string category, string compost) => Ids.Local(compost) == "Fertiliser" || Ids.Local(category) switch
    {
        "Herbs" => true,
        "Trees" => Ids.Local(compost) == "Coalmpost",
        "Orchard" => Ids.Local(compost) is "SuperCompost" or "Compost",
        _ => false,
    };

    // For each plot of an enabled plot type, point the plot's seed at the best seed you can plant right now.
    // Only the seed choice changes (the plot's seed menu); planting is left to the game's auto plant.
    void PickSeeds(FarmingPassiveComponent farm)
    {
        _mastery = null;   // worked out again (once) for this pass
        _mix = null;
        foreach (ActiveFarmingCategory cat in _categories)
        {
            if (!_settings.Farming.TryGetValue(cat.Data.Id, out CategorySettings? s)) continue;
            bool composts = s.CompostEnabled && cat.Data.CanCompost;
            if (!s.Enabled && !composts) continue;
            List<FarmingRecipe> ordered = s.Enabled ? OrderedSeeds(cat, s) : new();
            List<Item> compostOrder = composts ? OrderedComposts(s) : new();
            int plots = 0, seedless = 0;
            foreach (ActiveFarmingPlot plot in cat.Plots)
            {
                if (!plot.IsPurchased || _settings.IgnoredPlots.Contains(plot.Plot.Id)) continue;
                try
                {
                    // the seed only on a plot with Auto Plant on, the compost only with Auto Compost on
                    if (IsFlowers(cat)) PickFlower(farm, cat, plot, s, ordered);
                    else if (s.Enabled && plot.AutoPlant) { plots++; if (!PickSeed(farm, plot, ordered)) seedless++; }
                    if (composts && plot.AutoCompost) PickCompost(farm, plot, compostOrder);
                }
                catch (Exception ex) { _ctx.Log($"Could not pick for {plot.Plot.Id}: {ex.Message}"); }
            }
            // only when some of its seeds are switched off: with all on, it would just say you have no seeds at all
            bool someOff = s.Disabled.Any(id => cat.Recipes.Any(r => r.Id == id));
            NoSeedsNotice(cat, s.Enabled && someOff && plots > 0 && seedless == plots);
        }
    }

    // ---------- flowers ----------
    // Flower plots where no flower is worth planting now: Auto Plant is held off there (ApplySwitches).
    readonly HashSet<string> _noFlower = new();

    // The first flower in the list whose bonus does something. None: nothing is planted on this plot.
    void PickFlower(FarmingPassiveComponent farm, ActiveFarmingCategory cat, ActiveFarmingPlot plot, CategorySettings s,
        List<FarmingRecipe> ordered)
    {
        string id = plot.Plot.Id;
        bool button = s.Enabled && s.Switches.TryGetValue(Automations[0].Name, out bool on) && on;
        bool held = _noFlower.Contains(id);
        if (!s.Enabled || (!plot.AutoPlant && !(held && button)))
        {
            if (_noFlower.Remove(id)) ApplySwitches(cat, plot);
            return;
        }
        List<FarmingRecipe> useful = FlowersFor(farm, cat, plot, ordered);
        PickSeed(farm, plot, useful);
        // also when a useful one can't be afforded and the plot still has a useless one selected
        bool none = button && !(plot.SelectedRecipe?.Recipe is { } selected && useful.Contains(selected));
        if (none ? _noFlower.Add(id) : _noFlower.Remove(id)) ApplySwitches(cat, plot);
    }

    // Nasturtium (more crops), Sunflower (disease) and Rosemary (pests) all change how much you harvest, so they are
    // picked together: the mix that gives the most across your planted crops. It takes the place in your list of the
    // first of the three. Marigold (Farming XP) is left out at the level cap; the others always help.
    static readonly string[] CropFlowers = { "Nasturtium", "Sunflower", "Rosemary" };

    static bool IsCropFlower(FarmingRecipe r) => CropFlowers.Contains(Ids.Local(r.Id));

    List<FarmingRecipe> FlowersFor(FarmingPassiveComponent farm, ActiveFarmingCategory cat, ActiveFarmingPlot plot,
        List<FarmingRecipe> ordered)
    {
        bool capped = _farming?.Experience.IsAtLevelCap == true;
        List<FarmingRecipe> list = ordered.Where(r => !IsCropFlower(r) && !(capped && Ids.Local(r.Id) == "Marigold")).ToList();
        int at = ordered.FindIndex(IsCropFlower);
        if (at < 0) return list;
        _mix ??= FlowerMix(farm, cat, ordered);
        if (_mix.TryGetValue(plot.Plot.Id, out FarmingRecipe? best) && best != null)
            list.Insert(Math.Min(list.Count, ordered.Take(at).Count(list.Contains)), best);
        return list;
    }

    Dictionary<string, FarmingRecipe?>? _mix;   // the crop flower for each flower plot, worked out once per pass

    const double FlowerCrops = 0.15, FlowerProtection = 20;   // what a grown one gives (the game's data)

    // Tries every split of the flower plots being picked between the three (or none) against every planted crop:
    // yield = (1 + your crop bonus) × (1 - (disease and pest shortfall) / 100), as the game works out a harvest.
    // Pest protection your toolbelt could still give (a scarecrow left in the bank) counts as covered.
    Dictionary<string, FarmingRecipe?> FlowerMix(FarmingPassiveComponent farm, ActiveFarmingCategory flowers, List<FarmingRecipe> ordered)
    {
        var result = new Dictionary<string, FarmingRecipe?>();
        bool button = Category(flowers).Switches.TryGetValue(Automations[0].Name, out bool on) && on;
        var free = flowers.Plots.Where(p => p.IsPurchased && !_settings.IgnoredPlots.Contains(p.Plot.Id)
            && (p.AutoPlant || (button && _noFlower.Contains(p.Plot.Id)))).ToList();
        if (free.Count == 0) return result;

        var recipes = CropFlowers.Select(name => ordered.FirstOrDefault(r => Ids.Local(r.Id) == name
            && free.Any(p => p.PlantedRecipe?.Recipe == r || CanPlant(farm, p, r)))).ToArray();
        int[] kept = new int[3];   // flowers on plots not being picked
        foreach (ActiveFarmingPlot p in flowers.Plots)
        {
            int i = p.PlantedRecipe?.Recipe is { } planted ? Array.IndexOf(CropFlowers, Ids.Local(planted.Id)) : -1;
            if (i < 0) continue;
            if (!free.Contains(p)) kept[i]++;
        }

        // pest and disease protection from the Utility slots counts in full: what Automatic puts in them, or, with your
        // own order, the best you have (so a scarecrow left in the bank isn't made up for with a flower)
        bool auto = _settings.Toolbelt.UtilityEnabled && _settings.Toolbelt.UtilityPriority == "auto";
        List<Item> owned = Toolbelt.OwnedUtility(switchedOn: auto);
        if (!auto) owned.RemoveAll(IsPoisonPod);
        List<(double bonus, double disease, double pests)> crops = CropShortfalls();
        List<Item> utility = ChooseUtility(owned, Toolbelt.UtilitySlots, crops);
        double coverDisease = utility.Sum(Disease), coverPests = utility.Sum(Pests);
        crops = crops.Select(c => (c.bonus, c.disease - coverDisease, c.pests - coverPests)).ToList();

        // the most crops; level: Nasturtium, then nothing (a Sunflower or Rosemary that adds nothing isn't planted)
        (double score, int penalty, int[] count) top = (-1, int.MaxValue, new int[3]);
        for (int n = 0; n <= (recipes[0] == null ? 0 : free.Count); n++)
            for (int d = 0; d <= (recipes[1] == null ? 0 : free.Count - n); d++)
                for (int r = 0; r <= (recipes[2] == null ? 0 : free.Count - n - d); r++)
                {
                    double score = crops.Sum(c => (1 + c.bonus + FlowerCrops * (kept[0] + n))
                        * Math.Max(0, 1 - (Math.Max(0, c.disease - FlowerProtection * (kept[1] + d))
                            + Math.Max(0, c.pests - FlowerProtection * (kept[2] + r))) / 100));
                    int penalty = (free.Count - n - d - r) + 2 * (d + r);
                    if (score > top.score + 1e-9 || (score > top.score - 1e-9 && penalty < top.penalty))
                        top = (score, penalty, new[] { n, d, r });
                }

        // plots already on one of the chosen flowers keep it
        var left = top.count;
        foreach (ActiveFarmingPlot p in free)
        {
            FarmingRecipe? now = p.PlantedRecipe?.Recipe ?? p.SelectedRecipe?.Recipe;
            int i = now == null ? -1 : Array.IndexOf(recipes, now);
            if (i >= 0 && left[i] > 0) { left[i]--; result[p.Plot.Id] = now; }
        }
        foreach (ActiveFarmingPlot p in free.Where(p => !result.ContainsKey(p.Plot.Id)))
        {
            int i = Array.FindIndex(left, c => c > 0);
            if (i >= 0) left[i]--;
            result[p.Plot.Id] = i >= 0 ? recipes[i] : null;
        }
        return result;
    }

    static double Disease(Item i) => ToolbeltLists.Bonus(i, "FlatDiseaseProtection");
    static double Pests(Item i) => ToolbeltLists.Bonus(i, "FlatPestProtection");

    // Every planted crop (or the one about to be auto planted): your crop bonus and how short it is of disease and pest
    // protection, with nothing from flowers or the Utility slots.
    List<(double bonus, double disease, double pests)> CropShortfalls()
    {
        var grown = new int[3];   // grown flowers are already in the crops' stats
        foreach (ActiveFarmingPlot p in _categories.Where(IsFlowers).SelectMany(c => c.Plots))
        {
            int i = p.PlantedRecipe?.Recipe is { } planted ? Array.IndexOf(CropFlowers, Ids.Local(planted.Id)) : -1;
            if (i >= 0 && p.State?.GetType().Name == "ProvidingBonusesState") grown[i]++;   // a private type
        }
        List<Item> worn = Toolbelt.EquippedUtility.ToList();
        double disease = FlowerProtection * grown[1] + worn.Sum(Disease), pests = FlowerProtection * grown[2] + worn.Sum(Pests);
        var crops = new List<(double, double, double)>();
        foreach (ActiveFarmingCategory cat in _categories.Where(c => !IsFlowers(c)))
            foreach (ActiveFarmingPlot p in cat.Plots)
            {
                FarmingRecipe? crop = p.PlantedRecipe?.Recipe ?? (p.AutoPlant ? p.SelectedRecipe?.Recipe : null);
                if (!p.IsPurchased || crop == null) continue;
                FarmingActionStats stats = p.CreateStats(crop);
                try
                {
                    crops.Add((stats.PercentProductQuantity.Total.Value - FlowerCrops * grown[0],
                        stats.DiseaseValue.Value - stats.DiseaseProtection.Value + disease,
                        stats.PestValue.Value - stats.PestProtection.Value + pests));
                }
                finally { stats.Destroy(); }
            }
        return crops;
    }

    // The Utility list's Automatic: the items that give the most harvest across your crops. Level: more seeds saved,
    // then less protection (the better scarecrows aren't used up for nothing).
    List<Item> ChooseUtility(List<Item> items, int slots) => ChooseUtility(items, slots, CropShortfalls());

    static List<Item> ChooseUtility(List<Item> items, int slots, List<(double bonus, double disease, double pests)> crops)
    {
        var sets = new List<List<Item>> { new() };
        foreach (Item item in items)
            sets.AddRange(sets.Where(s => s.Count < slots).Select(s => s.Append(item).ToList()).ToList());
        return sets
            .OrderByDescending(s =>
            {
                double disease = s.Sum(Disease), pests = s.Sum(Pests);
                return Math.Round(crops.Sum(c => (1 + c.bonus)
                    * Math.Max(0, 1 - (Math.Max(0, c.disease - disease) + Math.Max(0, c.pests - pests)) / 100)), 6);
            })
            .ThenByDescending(s => s.Sum(i => ToolbeltLists.Bonus(i, "PreservationChance")))
            .ThenBy(s => s.Sum(i => Math.Abs(Disease(i)) + Math.Abs(Pests(i))))
            .First();
    }

    // A Recent Events notice when none of a plot type's seeds can be planted and some are switched off:
    // once when it starts, and again only after it has had seeds since.
    readonly HashSet<string> _noSeedsWarned = new();

    void NoSeedsNotice(ActiveFarmingCategory cat, bool none)
    {
        string id = cat.Data.Id;
        if (!none) { _noSeedsWarned.Remove(id); return; }
        if (!_noSeedsWarned.Add(id) || _game == null || !_settings.ShowNotifications) return;
        RecentEvents.Notice(_game, Title, $"{cat.Data.DisplayName.Text}: no seeds left to plant.", cat.Data.Icon, _ctx.Log);
    }

    // False when nothing on the list can be planted on this plot right now.
    bool PickSeed(FarmingPassiveComponent farm, ActiveFarmingPlot plot, List<FarmingRecipe> ordered)
    {
        FarmingRecipe? current = plot.SelectedRecipe?.Recipe;
        foreach (FarmingRecipe recipe in ordered)
        {
            if (ReferenceEquals(recipe, current))
            {
                if (plot.CanAffordSelectedRecipe()) return true;   // already on the best seed you can plant
                continue;
            }
            if (!CanPlant(farm, plot, recipe)) continue;
            plot.SelectRecipe(recipe);   // the plot's seed menu
            return true;
        }
        return false;   // nothing on the list can be planted right now: leave the plot's seed alone
    }

    // The seeds of a category in the order they should be tried: custom order, or fewest of the crop in the bank.
    List<FarmingRecipe> OrderedSeeds(ActiveFarmingCategory cat, CategorySettings s)
    {
        var disabled = new HashSet<string>(s.Disabled);
        var byId = cat.Recipes.ToDictionary(r => r.Id);
        List<FarmingRecipe> list = s.Order.Where(id => !disabled.Contains(id) && byId.ContainsKey(id)).Select(id => byId[id]).ToList();
        if (s.Priority == PriorityLowest && !IsFlowers(cat))   // OrderBy is stable: ties keep the custom order
            list = list.OrderBy(r => r.Product?.Item is { } item ? CropStock(item) : long.MaxValue).ToList();
        else if (s.Priority == PriorityMastery && !IsFlowers(cat))
        {
            _mastery ??= MasteryTasks();
            var tasks = _mastery;
            list = list.OrderBy(r => tasks.TryGetValue(r, out var t) ? t.tier : int.MaxValue)
                .ThenBy(r => tasks.TryGetValue(r, out var t) ? t.harvests : double.MaxValue).ToList();
        }
        else if ((s.Priority == PriorityXp || s.Priority == PriorityGp) && HasRates(cat)
            && cat.Plots.FirstOrDefault(p => p.IsPurchased) is { } plot)
        {
            bool xp = s.Priority == PriorityXp;
            var rate = list.ToDictionary(r => r, r => { var (x, g) = Rates(plot, r); return xp ? x : g; });
            list = list.OrderByDescending(r => rate[r]).ToList();   // stable: ties keep the custom order
        }
        return list;
    }

    // A seed's Farming XP and gold (its raw crop's sell price) per hour on this plot, with your bonuses, from the
    // game's own stats for it (made and destroyed, as the game's seed tooltip does). A tree that regrows counts all
    // its harvests over its whole life.
    static (double xp, double gp) Rates(ActiveFarmingPlot plot, FarmingRecipe recipe)
    {
        FarmingActionStats stats = plot.CreateStats(recipe);
        try
        {
            int regrows = Math.Max(0, stats.Regrows.Value);
            double hours = (stats.Interval.Value + regrows * stats.RegrowInterval.Value) / 3_600_000.0;
            if (hours <= 0) return (0, 0);
            double perHour = (1 + regrows) / hours;
            ItemQuantity product = stats.Product.Value;
            double price = product.Item?.SellsFor?.Quantity ?? 0;
            return (stats.Experience.XpToAdd.Value * perHour, product.Quantity * price * perHour);
        }
        catch { return (0, 0); }
        finally { stats.Destroy(); }
    }

    // ---------- Mastery tasks ----------
    // Farming's Mastery Guild tasks that name a seed: gain some of a crop (vegetables, herbs) or harvest a tree some
    // number of times. Each seed gets its easiest unfinished task (lowest tier), and how many harvests that task still
    // needs (a crop's by the seed's base yield per harvest). Level tasks name no seed and are left out.
    Dictionary<FarmingRecipe, (int tier, double harvests)>? _mastery;

    Dictionary<FarmingRecipe, (int tier, double harvests)> MasteryTasks()
    {
        var best = new Dictionary<FarmingRecipe, (int tier, double harvests)>();
        if (_farming?.MasteryGuild is not { } guild) return best;
        var byCrop = new Dictionary<Item, List<FarmingRecipe>>();
        foreach (ActiveFarmingCategory cat in _categories)
            foreach (FarmingRecipe r in cat.Recipes)
                if (r.Product?.Item is { } crop)
                {
                    if (!byCrop.TryGetValue(crop, out List<FarmingRecipe>? list)) byCrop[crop] = list = new();
                    list.Add(r);
                }

        MasteryTiers.Each(guild, (t, tier) =>
        {
            if (t.Task.Goal is HarvestRecipeGoal { Recipe: { } tree } && t.ActiveGoal != null)
                MasteryTiers.Keep(best, tree, tier, MasteryTiers.Left(t));
            else if (t.Task.ConditionGoal is ItemStatisticCondition { Item: { } item, Statistic: { } stat } gain
                     && byCrop.TryGetValue(item, out List<FarmingRecipe>? seeds))
            {
                double left = Math.Max(0, gain.Value - stat.GetValue(item));
                foreach (FarmingRecipe r in seeds) MasteryTiers.Keep(best, r, tier, Math.Ceiling(left / Math.Max(1, r.Product.Quantity)));
            }
        });
        return best;
    }

    // How much of a crop you have: the bank plus the grain mill's stored goods (Mill Farm crops deposited in the
    // mill are still yours, so they count too).
    long CropStock(Item item) => (long)GameBank.Quantity(item) + MillStored(item);

    int MillStored(Item item)
    {
        try { return _farming?.GrainMillInventory?.GetQuantity(item) ?? 0; }
        catch { return 0; }
    }

    // The plot's compost: the first compost on the list you have enough of for one use (what the plot's Compost
    // button checks: its cost tracker can afford it at least once). Only the selection changes; a compost already
    // on the plot stays until the game uses it up, and composting is left to the game's Auto Compost.
    void PickCompost(FarmingPassiveComponent farm, ActiveFarmingPlot plot, List<Item> ordered)
    {
        Item? current = plot.SelectedCompost;
        foreach (Item item in ordered)
        {
            if (!CanAffordCompost(farm, item)) continue;
            if (!ReferenceEquals(item, current)) plot.SelectCompost(item);   // the plot's compost menu
            return;
        }
        // none of them can be afforded: leave the plot's compost alone
    }

    List<Item> OrderedComposts(CategorySettings s)
    {
        var disabled = new HashSet<string>(s.CompostDisabled);
        var byId = CompostItems().ToDictionary(i => i.Id);
        return s.CompostOrder.Where(id => !disabled.Contains(id) && byId.ContainsKey(id)).Select(id => byId[id]).ToList();
    }

    static bool CanAffordCompost(FarmingPassiveComponent farm, Item item)
    {
        using CostTracker costs = farm.GetCompostCostTracker(item);
        return costs.MaxAffordable >= 1;
    }

    // What the plot's Plant button checks: the seed is unlocked (its requirements are met) and you can pay for it.
    // The costs are worked out the way the game's seed tooltip does (stats for this plot, then destroyed).
    // The seed's requirements are met (a recipe without display requirements has none to meet).
    static bool IsUnlocked(FarmingRecipe recipe) => recipe.Requirements?.AreMet != false && recipe.DisplayRequirements?.AreMet != false;

    // The game's automation works for this seed (its Farmhand is hired). Seeds without it are left to you.
    static bool HasAutomation(FarmingRecipe recipe) => recipe.AutomationRequirements?.AreMet != false;

    static bool CanPlant(FarmingPassiveComponent farm, ActiveFarmingPlot plot, FarmingRecipe recipe)
    {
        if (!IsUnlocked(recipe) || !HasAutomation(recipe)) return false;
        FarmingActionStats stats = plot.CreateStats(recipe);
        try { return farm.GetRecipeCostsTransaction(stats).Validate() == InventoryWalletTransactionResult.Success; }
        finally { stats.Destroy(); }
    }

    void SaveSettings()
    {
        _checkFarm = _checkWine = _checkLocks = _millCheck = true;   // a setting changed: act on it now
        if (_game != null) _store.Save(_game, _settings);
    }

    // ================= the Meow Farm window =================
    const int PanelColumns = 4;   // plot types side by side (7 plot types and the toolbelt = 4 + 4)
    const int IconColumns = 7;    // icons per row in a seed or compost list
    const int IconSize = 38;

    // The farming page button: opens the window, or closes it (saving) when it is already open.
    void ToggleWindow() => Ui.Toggle(_win, ShowWindow);

    void ShowWindow()
    {
        if (_game == null) return;
        if (_win is not { Valid: true }) BuildWindow();
        if (_master != null && GodotObject.IsInstanceValid(_master)) _master.SetPressedNoSignal(_settings.Enabled);
        if (_wineCheck != null && GodotObject.IsInstanceValid(_wineCheck)) _wineCheck.SetPressedNoSignal(_settings.AutoBuyWine);
        if (_notifyCheck != null && GodotObject.IsInstanceValid(_notifyCheck)) _notifyCheck.SetPressedNoSignal(_settings.ShowNotifications);
        if (_offlineCheck != null && GodotObject.IsInstanceValid(_offlineCheck)) _offlineCheck.SetPressedNoSignal(_settings.WorkOffline);
        if (_wineSync != null && GodotObject.IsInstanceValid(_wineSync)) _wineSync.SetPressedNoSignal(_settings.SyncWine);
        if (_wineFloor != null && GodotObject.IsInstanceValid(_wineFloor)) _wineFloor.SetValueNoSignal(_settings.WineMinGold);
        BuildPanels();
        MeowcoreApi.CloseMenu();
        _win!.Open();
        _page?.Refresh();   // the page button turns green
    }

    void BuildWindow()
    {
        IWin win = Ui.MakeWindow(Title, 0, () => { SaveSettings(); _page?.Refresh(); });   // width follows the panels
        win.SetIcon(_icon);
        _win = win;
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 10);

        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        body.AddChild(Ui.Indent(top, 8));
        _master = Ui.Check("Auto farm", _settings.Enabled, v =>
        {
            _settings.Enabled = v; SaveSettings(); UpdateDim();
            foreach (ActiveFarmingCategory cat in _categories)   // on again: the plots go back to what the buttons say
                foreach (ActiveFarmingPlot plot in cat.Plots) ApplySwitches(cat, plot);
        });
        _master.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        top.AddChild(_master);
        _notifyCheck = Ui.Check("Show notifications", _settings.ShowNotifications, v => { _settings.ShowNotifications = v; SaveSettings(); });
        _notifyCheck.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        top.AddChild(_notifyCheck);
        _offlineCheck = Ui.Check("Work while offline", _settings.WorkOffline, v => { _settings.WorkOffline = v; SaveSettings(); });
        _offlineCheck.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _offlineCheck.Tip("Keeps working while the game catches up on time you were away. Off: waits until it's done.");
        top.AddChild(_offlineCheck);

        // Wine pays for the game's automation: keep some in the bank, bought from the shop
        _wineCheck = Ui.Check("Auto buy Wine", _settings.AutoBuyWine, v => { _settings.AutoBuyWine = v; SaveSettings(); });
        _wineCheck.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _wineCheck.Tip("The game's farm automation is paid in Wine. Buys Wine from the shop (at the shop's price) "
            + "whenever the bank has less than this, as far as your gold allows.");
        top.AddChild(_wineCheck);
        var keepRow = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        keepRow.AddThemeConstantOverride("separation", Ui.IconGap);
        keepRow.AddChild(new Label { Text = "keep", VerticalAlignment = VerticalAlignment.Center });
        _wineKeep = Ui.Number(0, 1_000_000, _settings.WineKeep);
        _wineKeep.CustomMinimumSize = new Vector2(96, 0);
        _wineKeep.ValueChanged += v => { _settings.WineKeep = Math.Max(0, (int)v); SaveSettings(); };
        keepRow.AddChild(_wineKeep);
        _wineSync = Ui.Check("Sync", _settings.SyncWine, v => { _settings.SyncWine = v; SaveSettings(); ShowWineKeep(); });
        _wineSync.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _wineSync.Tip("Keep a day's estimated Wine use for all plots, plus a quarter.");
        keepRow.AddChild(_wineSync);
        keepRow.AddChild(new Label { Text = "don't go below", VerticalAlignment = VerticalAlignment.Center });
        _wineFloor = Ui.Number(0, 1_000_000_000_000, _settings.WineMinGold);
        _wineFloor.Format = "%d GP";
        _wineFloor.CustomMinimumSize = new Vector2(140, 0);
        _wineFloor.Tip("Buying Wine never takes your gold below this amount.");
        _wineFloor.ValueChanged += v => { _settings.WineMinGold = Math.Max(0, (long)v); SaveSettings(); };
        keepRow.AddChild(_wineFloor);
        top.AddChild(keepRow);
        Label how = Ui.Dim(PriorityIcons.HowTo);
        how.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        how.HorizontalAlignment = HorizontalAlignment.Right;
        how.VerticalAlignment = VerticalAlignment.Center;
        top.AddChild(how);

        _panels = new GridContainer { Columns = PanelColumns };
        _panels.AddThemeConstantOverride("h_separation", 10);
        _panels.AddThemeConstantOverride("v_separation", 10);
        body.AddChild(_panels);

        Label note = Ui.Dim("Meow Farm only picks seeds for plots with Auto Plant on and compost for plots with Auto Compost on; "
            + "the game's automations still cost Wine. "
            + "A plot Auto Plant left empty is planted for you while you have the Wine. The seeds, compost, toolbelt items and Wine it uses are locked in the bank.");
        note.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        note.CustomMinimumSize = new Vector2(200, 0);
        body.AddChild(note);
    }

    // Auto farm off: the plot type panels are dimmed (they still save, but nothing is changed in the game).
    void UpdateDim()
    {
        if (_panels != null && GodotObject.IsInstanceValid(_panels))
            _panels.Modulate = new Color(1, 1, 1, _settings.Enabled ? 1f : 0.6f);
    }

    // One panel per plot type, all on one screen.
    void BuildPanels()
    {
        if (_panels == null || !GodotObject.IsInstanceValid(_panels)) return;
        foreach (Node child in _panels.GetChildren()) { _panels.RemoveChild(child); child.QueueFree(); }
        if (_categories.Count == 0) _panels.AddChild(Ui.Dim("Farming isn't available on this character."));
        foreach (ActiveFarmingCategory cat in _categories) _panels.AddChild(Panel(cat));
        if (Toolbelt.Items.Any()) _panels.AddChild(Toolbelt.Panel(SaveSettings, BuildPanels, IconColumns, IconSize));
        ShowWineKeep();   // the panels' Wine estimates may have changed
        UpdateDim();
    }

    static readonly Dictionary<string, string> SortHelp = new()
    {
        [PriorityCustom] = "Custom order: plots get the first seed you can plant.",
        [PriorityXp] = "XP / hour: the most Farming XP per hour, with your bonuses.",
        [PriorityGp] = "GP / hour: the most gold per hour from the raw, unprocessed crop.",
        [PriorityLowest] = "Fewest crops in bank: plots get the seed whose crop (what you harvest, not the seed) you have the fewest of, counting the grain mill's stored goods too.",
        [PriorityMastery] = "Mastery tasks: easiest unfinished Mastery Guild task first, then the one closest to done.",
    };

    // A plot type's priority choices. Flowers: one, "Automatic" (the icons' order, with FlowerMix).
    // Others: custom order, fewest crops in bank, and Mastery tasks where a Mastery Guild task wants one of its crops.
    List<(string id, string label)> Sorts(ActiveFarmingCategory cat, CategorySettings s)
    {
        if (IsFlowers(cat)) return new() { (PriorityCustom, "Automatic") };
        var tasks = MasteryTasks();
        bool hasTasks = cat.Recipes.Any(tasks.ContainsKey), rates = HasRates(cat);
        return Priorities.Where(p => (p.id != PriorityMastery || hasTasks || s.Priority == PriorityMastery)
            && (rates || (p.id != PriorityXp && p.id != PriorityGp))).ToList();
    }

    // A plot type: its seeds (on/off, priority, icons), its compost (on/off, icons) and plots to leave alone.
    Control Panel(ActiveFarmingCategory cat)
    {
        CategorySettings s = Category(cat);
        PanelContainer panel = Ui.CardPanel();
        if (!cat.Recipes.Any(HasAutomation)) panel.Modulate = new Color(1, 1, 1, 0.45f);   // no Farmhand for any of it yet
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        panel.AddChild(Ui.Indent(box, 8, 6, 8, 8));

        // title
        // the title: icon, name with the Wine estimate under it as a subheading, then the automation icons
        double wine = cat.Plots.Sum(WinePerDay);   // the game's own Wine estimate, for just this plot type
        var title = new HBoxContainer();
        title.AddThemeConstantOverride("separation", Ui.IconGap);
        title.AddChild(Ui.Icon(cat.Data.Icon, 32));
        var names = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        names.AddThemeConstantOverride("separation", 0);
        names.AddChild(new Label { Text = cat.Data.DisplayName.Text });
        var wineRow = new HBoxContainer();
        wineRow.AddThemeConstantOverride("separation", 3);
        if (_wineIcon != null) wineRow.AddChild(Ui.Icon(_wineIcon, 14));
        Label wineText = Ui.Dim($"~{FormatWine(wine)} Wine / day");
        wineText.AddThemeFontSizeOverride("font_size", 12);
        wineText.Tip("Worked out the way the game works out its \"Wine consumed per day\", for this plot type's plots only. "
            + "Hover a plot number below for one plot.");
        wineText.MouseFilter = Control.MouseFilterEnum.Pass;
        wineRow.AddChild(wineText);
        names.AddChild(wineRow);
        title.AddChild(names);
        title.AddChild(Ui.Spacer());
        foreach (Automation a in Automations)
            if (a.Applies(cat.Data)) title.AddChild(AutomationToggle(cat, a));
        box.AddChild(title);

        // seeds
        var seedRow = new HBoxContainer();
        seedRow.AddThemeConstantOverride("separation", 8);
        box.AddChild(seedRow);
        BaseButton seeds = Ui.Check("Seeds", s.Enabled, v => { s.Enabled = v; SaveSettings(); });
        seeds.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        seedRow.AddChild(seeds);
        var sorts = Sorts(cat, s);
        var priority = new OptionButton().Tip(string.Join("\n", sorts.Select(x => SortHelp[x.id])));   // only its choices
        foreach (var (_, label) in sorts) priority.AddItem(label);
        priority.Selected = Math.Max(0, sorts.FindIndex(p => p.id == s.Priority));
        priority.ItemSelected += i => { s.Priority = sorts[(int)i].id; SaveSettings(); };
        if (sorts.Count == 1)   // flowers: "Automatic" only, the dropdown's look without its arrow, and not clickable
        {
            priority.AddThemeIconOverride("arrow", new ImageTexture());
            priority.MouseFilter = Control.MouseFilterEnum.Ignore;
            priority.FocusMode = Control.FocusModeEnum.None;
            priority.Tip("");
        }
        seedRow.AddChild(priority);
        seedRow.AddChild(ResetButton("Back to the default order", () => s.Order = DefaultOrder(cat).Select(r => r.Id).ToList()));

        var byId = cat.Recipes.ToDictionary(r => r.Id);
        box.AddChild(new PriorityIcons(s.Order, s.Disabled, id =>
            byId.TryGetValue(id, out FarmingRecipe? r)
                ? new PriorityIcons.Entry(id, r.Icon, SeedTooltip(r), Dim: !IsUnlocked(r) || !HasAutomation(r))
                : null, SaveSettings, IconColumns, IconSize).Root);

        // compost
        if (cat.Data.CanCompost && CompostItems().Count > 0)
        {
            var compostRow = new HBoxContainer();
            compostRow.AddThemeConstantOverride("separation", 8);
            box.AddChild(compostRow);
            BaseButton compost = Ui.Check("Compost", s.CompostEnabled, v => { s.CompostEnabled = v; SaveSettings(); });
            compost.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            compostRow.AddChild(compost);
            compostRow.AddChild(ResetButton("Back to the defaults", () => { bool on = s.CompostEnabled; s.CompostDefaults = 0; Category(cat); s.CompostEnabled = on; }));

            var byItem = CompostItems().ToDictionary(i => i.Id);
            box.AddChild(new PriorityIcons(s.CompostOrder, s.CompostDisabled, id =>
                byItem.TryGetValue(id, out Item? item)
                    ? new PriorityIcons.Entry(id, item.Icon, $"{ItemText.Name(item, 1)}\n{GameBank.Quantity(item):N0} in bank")
                    : null, SaveSettings, IconColumns, IconSize).Root);
        }

        // plots to leave alone: one small box per plot, numbered (hover for the plot's name)
        var plots = cat.Plots.Where(p => p.IsPurchased).ToList();
        if (plots.Count > 0)
        {
            var ignoreRow = new HFlowContainer();
            ignoreRow.AddThemeConstantOverride("h_separation", 10);
            ignoreRow.AddChild(new Label { Text = "Ignore plots:", VerticalAlignment = VerticalAlignment.Center });
            for (int i = 0; i < plots.Count; i++)
            {
                ActiveFarmingPlot plot = plots[i];
                string id = plot.Plot.Id;
                BaseButton box2 = Ui.Check($"{i + 1}", _settings.IgnoredPlots.Contains(id), v =>
                {
                    _settings.IgnoredPlots.Remove(id);
                    if (v) _settings.IgnoredPlots.Add(id);
                    SaveSettings();
                    ApplySwitches(cat, plot);   // no longer ignored: the buttons apply to it again
                    Callable.From(BuildPanels).CallDeferred();   // the automation icons count only the plots not ignored
                });
                box2.Tip($"{plot.Plot.DisplayName.Text}\nAbout {FormatWine(WinePerDay(plot))} Wine a day");
                ignoreRow.AddChild(box2);
            }
            box.AddChild(ignoreRow);
        }
        if (IsFlowers(cat)) box.AddChild(Ui.Dim("Flowers that would do nothing aren't planted."));
        return panel;
    }

    // ---------- Wine used by a plot's automation ----------
    // FarmingPassiveComponent.GetWineUsageEstimate (game 0.11.8) gives the total for every plot: the same sums are
    // done here one plot at a time, so each plot type (and plot) can show its own share.
    // Per growing cycle the plot pays once for each of Auto Plant / Auto Compost / Auto Water that is on (water not
    // when sprinklers cover it), and once per harvest for Auto Harvest (crops that don't stay grown).
    Texture2D? _wineIcon;

    double WinePerDay(ActiveFarmingPlot plot)
    {
        if (!plot.IsPurchased) return 0;
        double wine = 0;
        try
        {
            ActiveFarmingRecipe? selected = plot.SelectedRecipe, planted = plot.PlantedRecipe;
            if (planted != null && selected != null && selected.AutomationRequirements?.AreMet != false)
            {
                double cyclesPerDay = 24 / CycleHours(selected, out _);
                int uses = 0;
                if (plot.AutoPlant) uses++;
                if (plot.Plot.Category.CanCompost && plot.AutoCompost) uses++;
                if (plot.Plot.Category.CanWater && plot.AutoWater && selected.FreeAutoWateringRequirements?.AreMet != true) uses++;
                foreach (var cost in selected.Stats.AutomationItemCost.Values)
                    wine += WineOf(cost.Value.Item, cost.Value.Quantity) * cyclesPerDay * uses;
            }
            if (planted != null && planted.AutomationRequirements?.AreMet != false
                && plot.AutoHarvest && planted.GrownInterval == 0)
            {
                double harvestsPerDay = 24 / CycleHours(planted, out double harvests) * harvests;
                foreach (var cost in planted.Recipe.AutomationCosts.Items)
                    wine += WineOf(cost.Item, cost.Quantity) * harvestsPerDay;
            }
        }
        catch { }
        return wine;
    }

    // Hours for one growing cycle: growing, then each regrow, plus the time the crop stays grown each harvest.
    static double CycleHours(ActiveFarmingRecipe recipe, out double harvests)
    {
        double interval = TimeSpan.FromMilliseconds(Convert.ToDouble((object)recipe.Stats.Interval.Value)).TotalHours;
        double regrow = TimeSpan.FromMilliseconds(Convert.ToDouble((object)recipe.Stats.RegrowInterval.Value)).TotalHours;
        double grown = TimeSpan.FromMilliseconds(recipe.Recipe.GrownInterval).TotalHours;
        double regrows = Convert.ToDouble((object)recipe.Stats.Regrows.Value);
        harvests = 1 + regrows;
        return interval + regrow * regrows + grown * harvests;
    }

    // Only Wine counts (the automation's cost in the game's data); remembers Wine's picture for the panels.
    double WineOf(Item item, double quantity)
    {
        if (Ids.Local(item.Id) != "Wine") return 0;
        _wineIcon ??= item.Icon;
        return quantity;
    }

    static string FormatWine(double perDay) => perDay <= 0 ? "0" : perDay < 10 ? perDay.ToString("0.#") : perDay.ToString("N0");

    // ---------- the game's own automation toggles, for a whole plot type ----------
    // Each plot has Auto Plant / Harvest / Water / Compost in the game's Automations menu, with "Apply to all" buttons
    // that set one of them for every purchased plot of that type (each plot's own toggle, one by one). These icons do
    // the same, but leave your ignored plots alone. The game's automation keeps its own unlocks and costs: switching
    // one on here skips nothing.
    sealed record Automation(string Name, string IconPath, Func<ActiveFarmingPlot, bool> Get,
        Action<ActiveFarmingPlot, bool> Set, Func<FarmingCategory, bool> Applies);

    static readonly Automation[] Automations =
    {
        new("Auto Plant", "res://Assets/Items/CarrotSeed.png", p => p.AutoPlant, (p, on) => p.AutoPlant = on, _ => true),
        new("Auto Harvest", "res://Assets/Icons/Product.png", p => p.AutoHarvest, (p, on) => p.AutoHarvest = on, _ => true),
        new("Auto Water", "res://Assets/Items/BucketofWater.png", p => p.AutoWater, (p, on) => p.AutoWater = on, c => c.CanWater),
        new("Auto Compost", "res://Assets/Items/Compost.png", p => p.AutoCompost, (p, on) => p.AutoCompost = on, c => c.CanCompost),
    };

    // Green: on for every purchased plot of this type that isn't ignored. Red: off. Click: the other way.
    Control AutomationToggle(ActiveFarmingCategory cat, Automation a)
    {
        bool water = Waters(a);
        var bought = cat.Plots.Where(p => p.IsPurchased && !_settings.IgnoredPlots.Contains(p.Plot.Id)).ToList();   // ignored plots: left alone
        // Sprinklers water a plot for free (the game greys out that plot's Auto Water toggle): it counts as watered
        // whatever the button says, and follows the button once it is planted with a seed they don't cover.
        int sprinkled = water ? bought.Count(Sprinkled) : 0;
        var plots = water ? bought.Where(p => !Sprinkled(p)).ToList() : bought;
        bool all = Category(cat).Switches.TryGetValue(a.Name, out bool set) ? set : plots.Count > 0 && plots.All(a.Get);

        Texture2D? icon = Ui.LoadTexture(a.IconPath);
        var b = new Button
        {
            Text = icon == null ? a.Name.Substring(5, 1) : "",   // P / H / W / C if the game's picture is missing
            ToggleMode = true, ButtonPressed = all,
            CustomMinimumSize = new Vector2(34, 34),
            Disabled = bought.Count == 0,
        };
        if (icon != null) PriorityIcons.TileIcon(b, icon, 4);
        Ui.StyleToggle(b);
        if (bought.Count > 0 && !all) b.SelfModulate = new Color(1f, 0.3f, 0.3f);   // off: red (the picture stays as it is)

        string state = bought.Count == 0 ? "no plots to switch" : all ? "on" : "off";
        string tip = $"{a.Name}: {state}\nClick to turn it {(all ? "off" : "on")} for every {cat.Data.DisplayName.Text} plot that isn't ignored.";
        if (sprinkled > 0) tip += $"\n{sprinkled} plots are watered for free by sprinklers.";
        var locked = plots.Select(p => p.SelectedRecipe).Where(r => r?.AutomationRequirements?.AreMet == false)
            .Select(r => r!.Recipe.DisplayName.Text).Distinct().ToList();
        if (locked.Count > 0) tip += $"\nAutomation not unlocked yet for: {string.Join(", ", locked)}";
        b.Tip(tip);

        b.Pressed += () =>
        {
            Category(cat).Switches[a.Name] = !all;   // stored first: the plots' change events are checked against it
            SaveSettings();
            try
            {
                // each plot's own toggle (Water skips sprinkler plots: their toggle is greyed out in the game)
                foreach (ActiveFarmingPlot p in plots) a.Set(p, !all);
            }
            catch (Exception ex) { _ctx.Log($"{a.Name} for {cat.Data.Id} failed: {ex.Message}"); }
            BuildPanels();
        };
        return b;
    }

    // The four buttons are the source of truth: every bought plot that isn't ignored has what its type's button says.
    // A plot changed on the game's page is put back; one planted with a seed sprinklers don't cover gets the water switch.
    void WatchSwitches(ActiveFarmingCategory cat)
    {
        foreach (ActiveFarmingPlot plot in cat.Plots)
        {
            // at once: the game waters right after. All its plots: that may have used your last seed.
            EventHandler<FarmingPlotRecipeEventArgs> planted = (_, _) => { foreach (ActiveFarmingPlot p in cat.Plots) ApplySwitches(cat, p); };
            EventHandler<ValueChangedEventArgs<ActiveFarmingRecipe>> selected = (_, _) => ApplySwitches(cat, plot);
            EventHandler<ValueChangedEventArgs<bool>> toggled = (_, _) =>
            {
                if (!MainThread.IsCurrent) return;   // nobody clicks during the offline catch-up
                // after the game's own handlers, so its page shows what the plot ends up with
                Callable.From(() => { if (_categories.Contains(cat)) { ApplySwitches(cat, plot); RedrawToggles(); } }).CallDeferred();
            };
            plot.RecipePlanted += planted; plot.SelectedRecipeChanged += selected;
            plot.AutoPlantChanged += toggled; plot.AutoHarvestChanged += toggled; plot.AutoWaterChanged += toggled; plot.AutoCompostChanged += toggled;
            _unwatch.Add(() =>
            {
                plot.RecipePlanted -= planted; plot.SelectedRecipeChanged -= selected;
                plot.AutoPlantChanged -= toggled; plot.AutoHarvestChanged -= toggled; plot.AutoWaterChanged -= toggled; plot.AutoCompostChanged -= toggled;
            });
        }
        AdoptSwitches(cat);
        foreach (ActiveFarmingPlot plot in cat.Plots) ApplySwitches(cat, plot);
    }

    static bool Waters(Automation a) => ReferenceEquals(a, Automations[2]);

    // The plots a button switches: bought, not ignored, and (for water) not watered for free by sprinklers.
    bool Switched(ActiveFarmingPlot p, Automation a) =>
        p.IsPurchased && !_settings.IgnoredPlots.Contains(p.Plot.Id) && (!Waters(a) || !Sprinkled(p));

    // Settings from before the buttons started on: one never clicked takes over what the plots already agree on (no plots
    // yet: on; mixed plots: left alone until it is clicked).
    void AdoptSwitches(ActiveFarmingCategory cat)
    {
        CategorySettings s = Category(cat);
        bool changed = false;
        foreach (Automation a in Automations.Where(a => a.Applies(cat.Data) && !s.Switches.ContainsKey(a.Name)))
        {
            var plots = cat.Plots.Where(p => Switched(p, a)).ToList();
            if (cat.Plots.All(p => !p.IsPurchased)) { s.Switches[a.Name] = changed = true; continue; }
            if (plots.Count == 0 || (plots.Any(a.Get) && !plots.All(a.Get))) continue;
            s.Switches[a.Name] = plots.All(a.Get);
            changed = true;
        }
        if (changed) SaveSettings();
    }

    void ApplySwitches(ActiveFarmingCategory cat, ActiveFarmingPlot plot)
    {
        if (!_settings.Enabled) return;
        CategorySettings s = Category(cat);
        foreach (Automation a in Automations.Where(a => a.Applies(cat.Data)))
        {
            if (!s.Switches.TryGetValue(a.Name, out bool on) || !Switched(plot, a)) continue;
            // no seeds (the game's plant would fail), or no flower worth planting: off, the button stays on
            if (on && ReferenceEquals(a, Automations[0]) && (!HasSeeds(cat) || _noFlower.Contains(plot.Plot.Id))) on = false;
            if (a.Get(plot) == on) continue;
            try { a.Set(plot, on); }
            catch (Exception ex) { _ctx.Log($"{a.Name} for {cat.Data.Id} failed: {ex.Message}"); }
        }
    }

    // Auto Plant is off on a plot type's plots while you have none of its seeds you could plant (the button stays on),
    // and back on when one arrives (a seed gained asks for a pass).
    void FollowSeeds()
    {
        foreach (ActiveFarmingCategory cat in _categories)
            foreach (ActiveFarmingPlot plot in cat.Plots) ApplySwitches(cat, plot);
    }

    bool HasSeeds(ActiveFarmingCategory cat)
    {
        if (_watched is not { } farm || cat.Plots.FirstOrDefault(p => p.IsPurchased) is not { } plot) return true;
        try { return cat.Recipes.Any(r => CanPlant(farm, plot, r)); }
        catch { return true; }   // can't tell: leave it to the game
    }

    // The automation icons show the plots as they are now, also while the window is open.
    bool _redrawQueued;

    void RedrawToggles()
    {
        if (_redrawQueued || !MainThread.IsCurrent || _win is not { Valid: true, Visible: true }) return;
        _redrawQueued = true;
        Callable.From(() => { _redrawQueued = false; if (_win is { Valid: true }) BuildPanels(); }).CallDeferred();
    }

    // A plot was bought: each automation that is on for all the other plots of its type (not ignored) is switched on
    // for the new plot too, with the plot's own toggle (what Apply to all sets). Otherwise it stays as the game set it.
    HashSet<string> _boughtPlots = new();

    HashSet<string> BoughtPlots() =>
        _categories.SelectMany(c => c.Plots).Where(p => p.IsPurchased).Select(p => p.Plot.Id).ToHashSet();

    void MatchNewPlots()
    {
        bool Counted(ActiveFarmingPlot p, Automation a) =>
            !_settings.IgnoredPlots.Contains(p.Plot.Id) && (!ReferenceEquals(a, Automations[2]) || !Sprinkled(p));
        foreach (ActiveFarmingCategory cat in _categories)
        {
            var fresh = cat.Plots.Where(p => p.IsPurchased && !_boughtPlots.Contains(p.Plot.Id)).ToList();
            if (fresh.Count == 0) continue;
            var others = cat.Plots.Where(p => p.IsPurchased && !fresh.Contains(p)).ToList();
            foreach (Automation a in Automations.Where(a => a.Applies(cat.Data)))
            {
                var on = others.Where(p => Counted(p, a)).ToList();
                if (on.Count == 0 || !on.All(a.Get)) continue;
                foreach (ActiveFarmingPlot p in fresh.Where(p => Counted(p, a)))
                    try { a.Set(p, true); }
                    catch (Exception ex) { _ctx.Log($"{a.Name} for a new plot failed: {ex.Message}"); }
            }
            foreach (ActiveFarmingPlot p in fresh) ApplySwitches(cat, p);
        }
        _boughtPlots = BoughtPlots();
        if (_win is { Valid: true }) BuildPanels();
    }

    // The plot is watered for free (sprinklers): the game's own check for the crop planted (or about to be).
    static bool Sprinkled(ActiveFarmingPlot plot) =>
        (plot.PlantedRecipe ?? plot.SelectedRecipe)?.FreeAutoWateringRequirements?.AreMet == true;

    // A small reset button for a list: puts it back to its defaults and redraws the panels.
    Button ResetButton(string tooltip, Action reset)
    {
        Button b = Ui.ResetBtn(() => { reset(); SaveSettings(); BuildPanels(); });
        return b;
    }

    // A seed's tooltip: its name, how many of the crop you have, and whether it is unlocked yet.
    string SeedTooltip(FarmingRecipe r)
    {
        static string InBank(Item item) { int n = GameBank.Quantity(item); return $"\n{n:N0} {ItemText.Name(item, n)} in bank"; }
        string text = r.DisplayName.Text;
        // what it's planted with: seeds, or crops for Compost Bins
        foreach (ItemQuantity seed in r.Ingredients?.Items ?? Enumerable.Empty<ItemQuantity>()) text += InBank(seed.Item);
        if (r.Product?.Item is { } product)
        {
            text += InBank(product);
            int stored = MillStored(product);
            if (stored > 0) text += $"\n{stored:N0} in the grain mill's stored goods";
        }
        if (!IsUnlocked(r)) text += "\nNot unlocked yet";
        else if (!HasAutomation(r)) text += "\nAutomation not unlocked yet";
        return text;
    }

}
