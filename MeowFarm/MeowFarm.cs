using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Core.CostTracking;                 // CostTracker
using GamesByMalcs.Melvor2.Core.InventoryWalletTransactions;  // InventoryWalletTransactionResult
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
/// It never plants, harvests or composts itself, so the game's automation and its costs stay exactly as they are.
/// The game's automation is paid in Wine (bought in the shop); Meow Farm can keep a stock of it topped up with the
/// shop's own purchase call (ShopComponent.ProcessPurchase, what the shop's Buy button calls), at the shop's price.
/// </summary>
public partial class MeowFarm : IMod
{
    // ---------- settings (per character: mods\MeowFarm\settings.json) ----------
    public sealed class Settings
    {
        public bool Enabled { get; set; } = false;                                   // master switch: off = nothing is changed
        public bool AutoBuyWine { get; set; } = true; 
        public int WineKeep { get; set; } = 100;                                     // buy Wine when the bank has fewer than this
        public long WineMinGold { get; set; } = 1_000_000;                                   // never let buying Wine take gold below this
        public Dictionary<string, CategorySettings> Farming { get; set; } = new();   // by farming category id
        public List<string> IgnoredPlots { get; set; } = new();                      // farming plot ids
        public MillSettings Mill { get; set; } = new();                              // the grain mill (MeowFarm.Mill.cs)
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
    }

    const string PriorityCustom = "custom";
    const string PriorityLowest = "lowest";
    static readonly (string id, string label)[] Priorities =
    {
        (PriorityCustom, "Custom order"),
        (PriorityLowest, "Fewest crops in bank"),
    };

    const string Title = "Meow Farm";
    const int FarmEveryFrames = 120;   // about every two seconds

    ModContext _ctx = null!;
    CharacterSettings<Settings> _store = null!;
    Settings _settings = new();
    Game? _game;
    FarmingEntity? _farming;
    Texture2D? _icon;
    int _frame;
    PageButton? _page;

    // ui
    IWin? _win;
    BaseButton? _wineCheck;
    SpinBox? _wineKeep;
    SpinBox? _wineFloor;
    BaseButton? _master;
    GridContainer? _panels;
    List<ActiveFarmingCategory> _categories = new();

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        _store = new CharacterSettings<Settings>(ctx.Directory);
        ctx.Frame += OnFrame;
        _page = new PageButton(() => _icon, () => _win is { Valid: true, Visible: true },
            () => $"Meow Farm: auto farm is {(_settings.Enabled ? "on" : "off")}. Click to open or close.", ToggleWindow, ctx.Log);

        GameSession.Opened += OnCharacterOpened;
        GameSession.Closed += OnCharacterClosed;

        MeowcoreApi.RegisterFeature("meowfarm", Title, "Picks each farming plot's seed and compost by your priority; the game's own farming automations still incur the Wine cost.",
            icon: () => _icon,
            open: ShowWindow,
            enabled: () => _settings.Enabled);   // green while auto farm is on, grey while off
    }

    void OnCharacterOpened(Game game)
    {
        _game = game;
        _settings = _store.Load(game);
        _farming = game.Entities.GetAllObjects().OfType<FarmingEntity>().FirstOrDefault();
        if (_farming == null) _ctx.Log("Farming not found (game updated?).");
        _icon = LoadIcon(_farming?.IconPath);
        _categories = _farming?.Passive.ActiveCategories.Values.ToList() ?? new();
        foreach (var cat in _categories) Category(cat);   // fill in new categories and seeds
        MillOpened();
    }

    void OnCharacterClosed(Game game)
    {
        if (_win is { Valid: true, Visible: true }) _win.Close();   // saves under the character it belongs to
        _page?.Remove();
        MillClosed();
        _game = null;
        _farming = null;
        _categories = new();
    }

    static Texture2D? LoadIcon(string? path) =>
        !string.IsNullOrEmpty(path) && ResourceLoader.Exists(path) ? ResourceLoader.Load<Texture2D>(path) : null;

    // ================= frame loop =================
    void OnFrame()
    {
        if (_game != null) _page?.Tick();   // the Meow Farm button on the farming page
        if (_game != null) MillFrame();      // the grain mill panel and automation
        if (++_frame % FarmEveryFrames != 0 || _game == null || !_settings.Enabled || GameAccess.IsComputingOffline) return;
        if (_farming?.Passive is not { } farm) return;
        if (_settings.AutoBuyWine) BuyWine(farm.Shop);
        PickSeeds(farm);
    }

    // ================= Wine for the game's automation =================

    // The shop's Wine purchase (100 GP for 1 Wine in the game's data).
    static ShopPurchase? WinePurchase(ShopComponent shop) => shop.Purchases.FirstOrDefault(p =>
        LocalId(p.Id) == "Wine" && p.Provides?.Items.Count == 1 && LocalId(p.Provides.Items[0].Item.Id) == "Wine");

    // Top the bank's Wine back up to the amount you keep, buying only what you can afford, through the shop's Buy.
    void BuyWine(ShopComponent shop)
    {
        if (WinePurchase(shop) is not { } wine) return;
        if (!wine.Requirements.AreMet) return;   // the shop's Buy button would be disabled too
        int have = GameBank.Quantity(wine.Provides.Items[0].Item);
        int perBuy = Math.Max(1, wine.Provides.Items[0].Quantity);
        int want = (_settings.WineKeep - have + perBuy - 1) / perBuy;
        if (want <= 0) return;
        try
        {
            using (CostTracker costs = shop.GetPurchaseCostTracker(wine)) want = Math.Min(want, costs.MaxAffordable);
            // the gold floor: only spend what is above it (by the shop's listed price; discounts only leave more)
            foreach (var price in wine.Costs.Currencies)
            {
                if (price.Quantity <= 0) continue;
                long spare = shop.Wallet.GetQuantity(price.Currency) - _settings.WineMinGold;
                want = (int)Math.Min(want, Math.Max(0, spare / price.Quantity));
            }
            want = shop.CapPurchaseQuantity(wine, want);
            if (want <= 0) return;
            InventoryWalletTransactionResult result = shop.ProcessPurchase(wine, want);
            if (result != InventoryWalletTransactionResult.Success) _ctx.Log($"Could not buy Wine: {result}");
        }
        catch (Exception ex) { _ctx.Log($"Could not buy Wine: {ex.Message}"); }
    }

    // ================= farming: seed priorities =================

    // The settings for a category, with any seeds it doesn't list yet added at the end (highest level first by default).
    CategorySettings Category(ActiveFarmingCategory cat)
    {
        string id = cat.Data.Id;
        if (!_settings.Farming.TryGetValue(id, out CategorySettings? s))
        {
            s = new CategorySettings();
            _settings.Farming[id] = s;
        }
        var known = new HashSet<string>(s.Order);
        var all = cat.Recipes.Select(r => r.Id).ToHashSet();
        s.Order.RemoveAll(r => !all.Contains(r));   // seeds the game no longer has
        foreach (FarmingRecipe r in DefaultOrder(cat)) if (!known.Contains(r.Id)) s.Order.Add(r.Id);

        if (s.SeedDefaults < 1) s.Enabled = !IsFlowers(cat);   // seeds on to start with, but not for flowers
        s.SeedDefaults = 1;

        List<string> composts = DefaultCompostOrder().Select(i => i.Id).ToList();
        if (s.CompostDefaults < 2)
        {
            // best first, and only Fertiliser on to start with
            s.CompostOrder = composts.ToList();
            s.CompostDisabled = composts.Where(c => LocalId(c) != "Fertiliser").ToList();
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
    static IEnumerable<FarmingRecipe> DefaultOrder(ActiveFarmingCategory cat) => Enumerable.Reverse(cat.Recipes);

    static bool IsFlowers(ActiveFarmingCategory cat) =>
        LocalId(cat.Data.Id).Contains("Flower", StringComparison.OrdinalIgnoreCase)
        || cat.Data.DisplayName.Text.Contains("Flower", StringComparison.OrdinalIgnoreCase);

    // The game's compost items, in the order its compost menu shows them.
    IReadOnlyList<Item> CompostItems() => _farming?.Passive.CompostItems ?? (IReadOnlyList<Item>)Array.Empty<Item>();

    // Best compost first, by how much extra crop it gives (the game's data: Ultra Compost +60%, Super Compost +45%,
    // Compost +40%, Fertiliser +30%), then Coalmpost (+50% crop and XP, but grows 50% slower).
    // Composts not listed here go last.
    const int CompostDefaultsVersion = 3;
    static readonly string[] BestCompostFirst = { "UltraCompost", "SuperCompost", "Compost", "Fertiliser", "Coalmpost" };

    IEnumerable<Item> DefaultCompostOrder() => CompostItems()
        .OrderBy(i => { int r = Array.IndexOf(BestCompostFirst, LocalId(i.Id)); return r < 0 ? int.MaxValue : r; });

    static string LocalId(string id) => id[(id.IndexOf(':') + 1)..];

    // For each plot of an enabled plot type, point the plot's seed at the best seed you can plant right now.
    // Only the seed choice changes (the plot's seed menu); planting is left to the game's auto plant.
    void PickSeeds(FarmingPassiveComponent farm)
    {
        if (_win is { Valid: true, Visible: true }) return;   // wait while the settings are being changed
        foreach (ActiveFarmingCategory cat in _categories)
        {
            if (!_settings.Farming.TryGetValue(cat.Data.Id, out CategorySettings? s)) continue;
            bool composts = s.CompostEnabled && cat.Data.CanCompost;
            if (!s.Enabled && !composts) continue;
            List<FarmingRecipe> ordered = s.Enabled ? OrderedSeeds(cat, s) : new();
            List<Item> compostOrder = composts ? OrderedComposts(s) : new();
            foreach (ActiveFarmingPlot plot in cat.Plots)
            {
                if (!plot.IsPurchased || _settings.IgnoredPlots.Contains(plot.Plot.Id)) continue;
                try
                {
                    if (s.Enabled) PickSeed(farm, plot, ordered);
                    if (composts) PickCompost(farm, plot, compostOrder);
                }
                catch (Exception ex) { _ctx.Log($"Could not pick for {plot.Plot.Id}: {ex.Message}"); }
            }
        }
    }

    void PickSeed(FarmingPassiveComponent farm, ActiveFarmingPlot plot, List<FarmingRecipe> ordered)
    {
        FarmingRecipe? current = plot.SelectedRecipe?.Recipe;
        foreach (FarmingRecipe recipe in ordered)
        {
            if (ReferenceEquals(recipe, current))
            {
                if (plot.CanAffordSelectedRecipe()) return;   // already on the best seed you can plant
                continue;
            }
            if (!CanPlant(farm, plot, recipe)) continue;
            plot.SelectRecipe(recipe);   // the plot's seed menu
            return;
        }
        // nothing on the list can be planted right now: leave the plot's seed alone
    }

    // The seeds of a category in the order they should be tried: custom order, or fewest of the crop in the bank.
    List<FarmingRecipe> OrderedSeeds(ActiveFarmingCategory cat, CategorySettings s)
    {
        var disabled = new HashSet<string>(s.Disabled);
        var byId = cat.Recipes.ToDictionary(r => r.Id);
        List<FarmingRecipe> list = s.Order.Where(id => !disabled.Contains(id) && byId.ContainsKey(id)).Select(id => byId[id]).ToList();
        if (s.Priority == PriorityLowest)   // OrderBy is stable: ties keep the custom order
            list = list.OrderBy(r => r.Product?.Item is { } item ? CropStock(item) : long.MaxValue).ToList();
        return list;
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

    static bool CanPlant(FarmingPassiveComponent farm, ActiveFarmingPlot plot, FarmingRecipe recipe)
    {
        if (!IsUnlocked(recipe)) return false;
        FarmingActionStats stats = plot.CreateStats(recipe);
        try { return farm.GetRecipeCostsTransaction(stats).Validate() == InventoryWalletTransactionResult.Success; }
        finally { stats.Destroy(); }
    }

    void SaveSettings()
    {
        if (_game != null) _store.Save(_game, _settings);
    }

    // ================= the Meow Farm window =================
    const int PanelColumns = 4;   // plot types side by side (7 plot types = 4 + 3)
    const int IconColumns = 7;    // icons per row in a seed or compost list
    const int IconSize = 38;

    // The farming page button: opens the window, or closes it (saving) when it is already open.
    void ToggleWindow()
    {
        if (_win is { Valid: true, Visible: true }) _win.Close();
        else ShowWindow();
    }

    void ShowWindow()
    {
        if (_game == null) return;
        if (_win is not { Valid: true }) BuildWindow();
        if (_master != null && GodotObject.IsInstanceValid(_master)) _master.SetPressedNoSignal(_settings.Enabled);
        if (_wineCheck != null && GodotObject.IsInstanceValid(_wineCheck)) _wineCheck.SetPressedNoSignal(_settings.AutoBuyWine);
        if (_wineKeep != null && GodotObject.IsInstanceValid(_wineKeep)) _wineKeep.SetValueNoSignal(_settings.WineKeep);
        if (_wineFloor != null && GodotObject.IsInstanceValid(_wineFloor)) _wineFloor.SetValueNoSignal(_settings.WineMinGold);
        BuildPanels();
        MeowcoreApi.CloseMenu();
        _win!.Open();
    }

    void BuildWindow()
    {
        IWin win = Ui.MakeWindow(Title, 0, SaveSettings);   // width follows the panels
        win.SetIcon(_icon);
        _win = win;
        Button back = Ui.Btn("Back", MeowcoreApi.ShowMenu);
        win.Header.AddChild(back);
        win.Header.MoveChild(back, 0);
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 10);

        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        body.AddChild(Ui.Indent(top, 8));
        _master = Ui.Check("Auto farm", _settings.Enabled, v => { _settings.Enabled = v; SaveSettings(); UpdateDim(); });
        _master.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        top.AddChild(_master);

        // Wine pays for the game's automation: keep some in the bank, bought from the shop
        _wineCheck = Ui.Check("Auto buy Wine", _settings.AutoBuyWine, v => { _settings.AutoBuyWine = v; SaveSettings(); });
        _wineCheck.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _wineCheck.TooltipText = "The game's farm automation is paid in Wine. Buys Wine from the shop (at the shop's price) "
            + "whenever the bank has less than this, as far as your gold allows.";
        top.AddChild(_wineCheck);
        var keepRow = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        keepRow.AddThemeConstantOverride("separation", Ui.IconGap);
        keepRow.AddChild(new Label { Text = "keep", VerticalAlignment = VerticalAlignment.Center });
        _wineKeep = Ui.Number(0, 1_000_000, _settings.WineKeep);
        _wineKeep.CustomMinimumSize = new Vector2(96, 0);
        _wineKeep.ValueChanged += v => { _settings.WineKeep = Math.Max(0, (int)v); SaveSettings(); };
        keepRow.AddChild(_wineKeep);
        keepRow.AddChild(new Label { Text = "don't go below", VerticalAlignment = VerticalAlignment.Center });
        _wineFloor = Ui.Number(0, 1_000_000_000_000, _settings.WineMinGold);
        _wineFloor.Suffix = "GP";
        _wineFloor.CustomMinimumSize = new Vector2(140, 0);
        _wineFloor.TooltipText = "Buying Wine never takes your gold below this amount.";
        _wineFloor.ValueChanged += v => { _settings.WineMinGold = Math.Max(0, (long)v); SaveSettings(); };
        keepRow.AddChild(_wineFloor);
        top.AddChild(keepRow);
        Label how = Ui.Dim("First icon = highest priority. Drag icons to reorder, click one to turn it off.");
        how.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        how.HorizontalAlignment = HorizontalAlignment.Right;
        how.VerticalAlignment = VerticalAlignment.Center;
        top.AddChild(how);

        _panels = new GridContainer { Columns = PanelColumns };
        _panels.AddThemeConstantOverride("h_separation", 10);
        _panels.AddThemeConstantOverride("v_separation", 10);
        body.AddChild(_panels);

        Label note = Ui.Dim("Meow Farm only picks each plot's seed and compost; the game's own farming automations still incur the Wine cost. "
            + "A plot that is already empty needs planting once by hand.");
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
        UpdateDim();
    }

    // A plot type: its seeds (on/off, priority, icons), its compost (on/off, icons) and plots to leave alone.
    Control Panel(ActiveFarmingCategory cat)
    {
        CategorySettings s = Category(cat);
        var panel = new PanelContainer();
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
        wineText.TooltipText = "Worked out the way the game works out its \"Wine consumed per day\", for this plot type's plots only. "
            + "Hover a plot number below for one plot.";
        wineText.MouseFilter = Control.MouseFilterEnum.Pass;
        wineRow.AddChild(wineText);
        names.AddChild(wineRow);
        title.AddChild(names);
        title.AddChild(Spacer());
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
        seedRow.AddChild(Spacer());
        var priority = new OptionButton { TooltipText = "Custom order: plots get the first seed you can plant.\nFewest crops in bank: plots get the seed whose crop (what you harvest, not the seed) you have the fewest of, counting the grain mill's stored goods too." };
        foreach (var (_, label) in Priorities) priority.AddItem(label);
        priority.Selected = Math.Max(0, Array.FindIndex(Priorities, p => p.id == s.Priority));
        priority.ItemSelected += i => { s.Priority = Priorities[(int)i].id; SaveSettings(); };
        seedRow.AddChild(priority);
        seedRow.AddChild(ResetButton("Back to highest level first", () => s.Order = DefaultOrder(cat).Select(r => r.Id).ToList()));

        var byId = cat.Recipes.ToDictionary(r => r.Id);
        box.AddChild(new PriorityIcons(s.Order, s.Disabled, id =>
            byId.TryGetValue(id, out FarmingRecipe? r)
                ? new PriorityIcons.Entry(id, r.Icon, SeedTooltip(r), Dim: !IsUnlocked(r))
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
            compostRow.AddChild(Spacer());
            compostRow.AddChild(ResetButton("Back to best first, only Fertiliser on", () => { bool on = s.CompostEnabled; s.CompostDefaults = 0; Category(cat); s.CompostEnabled = on; }));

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
                });
                box2.TooltipText = $"{plot.Plot.DisplayName.Text}\nAbout {FormatWine(WinePerDay(plot))} Wine a day";
                ignoreRow.AddChild(box2);
            }
            box.AddChild(ignoreRow);
        }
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
        if (LocalId(item.Id) != "Wine") return 0;
        _wineIcon ??= item.Icon;
        return quantity;
    }

    static string FormatWine(double perDay) => perDay <= 0 ? "0" : perDay < 10 ? perDay.ToString("0.#") : perDay.ToString("N0");

    // ---------- the game's own automation toggles, for a whole plot type ----------
    // Each plot has Auto Plant / Harvest / Water / Compost in the game's Automations menu, with "Apply to all" buttons
    // that set one of them for every purchased plot of that type. These icons press those same "Apply to all" calls.
    // The game's automation keeps its own unlocks and costs: switching one on here skips nothing.
    sealed record Automation(string Name, string IconPath, Func<ActiveFarmingPlot, bool> Get,
        Action<FarmingPassiveComponent, FarmingCategory, bool> SetAll, Func<FarmingCategory, bool> Applies);

    static readonly Automation[] Automations =
    {
        new("Auto Plant", "res://Assets/Items/CarrotSeed.png", p => p.AutoPlant,
            (f, c, on) => f.SetAutoPlantForAllPurchasedPlotsInCategory(c, on), _ => true),
        new("Auto Harvest", "res://Assets/Icons/Product.png", p => p.AutoHarvest,
            (f, c, on) => f.SetAutoHarvestForAllPurchasedPlotsInCategory(c, on), _ => true),
        new("Auto Water", "res://Assets/Items/BucketofWater.png", p => p.AutoWater,
            (f, c, on) => f.SetAutoWaterForAllPurchasedPlotsInCategory(c, on), c => c.CanWater),
        new("Auto Compost", "res://Assets/Items/Compost.png", p => p.AutoCompost,
            (f, c, on) => f.SetAutoCompostForAllPurchasedPlotsInCategory(c, on), c => c.CanCompost),
    };

    // Green: on for every purchased plot of this type. Red: off for all. Half lit: on for some.
    // Click: all on (or all off when they all are already on).
    Control AutomationToggle(ActiveFarmingCategory cat, Automation a)
    {
        bool water = ReferenceEquals(a, Automations[2]);
        var bought = cat.Plots.Where(p => p.IsPurchased).ToList();
        // Sprinklers water a plot for free (the game waters it before Auto Water would spend any Wine, and greys out
        // that plot's Auto Water toggle). Those plots are left out of the Water icon entirely.
        int sprinkled = water ? bought.Count(Sprinkled) : 0;
        var plots = water ? bought.Where(p => !Sprinkled(p)).ToList() : bought;
        int on = plots.Count(a.Get);
        bool all = plots.Count > 0 && on == plots.Count;
        bool covered = plots.Count == 0 && sprinkled > 0;   // every plot is watered by sprinklers: stuck on green

        Texture2D? icon = LoadIcon(a.IconPath);
        var b = new Button
        {
            Text = icon == null ? a.Name.Substring(5, 1) : "",   // P / H / W / C if the game's picture is missing
            ToggleMode = !covered, ButtonPressed = on > 0,
            CustomMinimumSize = new Vector2(34, 34),
            Disabled = plots.Count == 0 && !covered,
        };
        if (icon != null) PriorityIcons.TileIcon(b, icon, 4);
        Ui.StyleToggle(b, alwaysOn: covered);   // green whatever the mouse does
        if (on > 0 && !all) b.Modulate = new Color(1, 1, 1, 0.6f);   // mixed
        if (plots.Count > 0 && on == 0) b.SelfModulate = new Color(1f, 0.3f, 0.3f);   // off everywhere: red (the picture stays as it is)

        string tip;
        if (covered)
            tip = $"{a.Name}: not needed, sprinklers water all {sprinkled} plots for free";
        else
        {
            string state = plots.Count == 0 ? "no plots bought yet" : all ? $"on for all {plots.Count} plots" : on == 0 ? "off" : $"on for {on} of {plots.Count} plots";
            tip = $"{a.Name}: {state}\nClick to turn it {(all ? "off" : "on")} for every {cat.Data.DisplayName.Text} plot"
                + (water ? "." : " (the game's Apply to all).");
            if (sprinkled > 0) tip += $"\n{sprinkled} more plots are watered for free by sprinklers and are left alone.";
        }
        var locked = plots.Select(p => p.SelectedRecipe).Where(r => r?.AutomationRequirements?.AreMet == false)
            .Select(r => r!.Recipe.DisplayName.Text).Distinct().ToList();
        if (locked.Count > 0) tip += $"\nAutomation not unlocked yet for: {string.Join(", ", locked)}";
        b.TooltipText = tip;

        b.Pressed += () =>
        {
            if (covered || _farming?.Passive is not { } farm) return;   // nothing to switch: the sprinklers do it
            try
            {
                // Water: each plot's own Auto Water toggle, skipping sprinkler plots (their toggle is greyed out in the game)
                if (water) foreach (ActiveFarmingPlot p in plots) p.AutoWater = !all;
                else a.SetAll(farm, cat.Data, !all);
            }
            catch (Exception ex) { _ctx.Log($"{a.Name} for {cat.Data.Id} failed: {ex.Message}"); }
            BuildPanels();
        };
        return b;
    }

    // The plot is watered for free (sprinklers): the game's own check for the crop planted (or about to be).
    static bool Sprinkled(ActiveFarmingPlot plot) =>
        (plot.PlantedRecipe ?? plot.SelectedRecipe)?.FreeAutoWateringRequirements?.AreMet == true;

    // A small "Reset" button for a list: puts it back to its defaults and redraws the panels.
    Button ResetButton(string tooltip, Action reset)
    {
        Button b = Ui.Btn("Reset", () => { reset(); SaveSettings(); BuildPanels(); });
        b.TooltipText = tooltip;
        return b;
    }

    // A seed's tooltip: its name, how many of the crop you have, and whether it is unlocked yet.
    string SeedTooltip(FarmingRecipe r)
    {
        string text = r.DisplayName.Text;
        if (r.Product?.Item is { } product)
        {
            text += $"\n{GameBank.Quantity(product):N0} in bank";
            int stored = MillStored(product);
            if (stored > 0) text += $"\n{stored:N0} in the grain mill's stored goods";
        }
        if (!IsUnlocked(r)) text += "\nNot unlocked yet";
        return text;
    }

    static Control Spacer() => new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore };
}
