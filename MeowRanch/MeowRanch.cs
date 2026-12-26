using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Core;                     // ValueChangedEventArgs
using GamesByMalcs.Melvor2.Core.CostTracking;        // CostTracker
using GamesByMalcs.Melvor2.Data.Items;               // Item
using GamesByMalcs.Melvor2.Entities.Ranching;        // RanchingEntity, RanchingPassiveComponent
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowRanch;

/// <summary>
/// Meow Ranch: presses the Ranching page's "Repair All" and "Pet All" buttons for you when they need pressing,
/// buys animals and switches treats (MeowRanch.Animals.cs), and keeps the toolbelt filled.
/// Lives in the MeowCore menu (needs mods\MeowCore).
/// Both go through the exact calls those buttons make (RanchingActionView's handlers):
/// Repair All calls RanchingPassiveComponent.RepairAllEnclosures, Pet All calls RanchingPassiveComponent.PetAllAnimals.
/// The same conditions apply as by hand: repairs only happen when there is something you can afford to repair
/// (like the game's "Repair All Possible" button, which repairs what it can and skips the rest),
/// and pets only when an animal wants one.
/// </summary>
public partial class MeowRanch : IMod
{
    // ---------- settings (per character: mods\MeowRanch\settings.json) ----------
    public sealed class Settings
    {
        public bool Enabled { get; set; } = false;            // Auto ranch: off = nothing is done
        public bool ShowNotifications { get; set; } = true;   // the Recent Events notices (an animal not bought: gold floor; can't repair)
        public bool ShowPageToggles { get; set; } = true;     // the pet and repair switches on the ranching page
        public bool WorkOffline { get; set; } = true;         // also during the game's offline catch-up
        public bool AutoRepair { get; set; } = true;
        public int RepairBelow { get; set; } = 75;   // repair once an enclosure's maintenance drops below this %
        public bool AutoPet { get; set; } = true;
        public ToolbeltSettings Toolbelt { get; set; } = new();   // ranching's toolbelt potion and utility slots
        public bool AutoBuy { get; set; } = false;            // buying animals (each land has its own Buy too)
        public Dictionary<string, LandSettings> Lands { get; set; } = new();   // buying animals, by land
        public List<string> LandOrder { get; set; } = new();  // the enclosures' order in the window (and for buying)
        public long MinGold { get; set; } = 200_000;          // buying animals never takes gold below this
        public bool ManageTreats { get; set; } = true;        // treats on only with enough feedings in the bank
        public int TreatFeedings { get; set; } = 10;          // the feedings of a treat the bank must hold (0: none needed)
        public List<string> TreatsOff { get; set; } = new() { "MelvorBase:Corn", "MelvorBase:SporlyleHerb", "MelvorBase:LarxHerb", "MelvorBase:BlackOpal" };   // treat item ids never fed (kept off in the game's Treats list)
        public int AnimalDefaults { get; set; } = 0;          // 1: treats on, lands read again from the game's checkboxes; 2: 10 feedings
    }

    static readonly ToolbeltLists.ListDef RanchPotions = new("Potions", "Potion",
        new ToolbeltLists.Sort[]
        {
            new(ToolbeltLists.Custom, "Custom order", null),
            new("doubling", "Doubling", "DoublingChance"),
            new("food", "Food saved", "FoodPreservationChance"),
            new("maintenance", "Maintenance", "EnclosureMaintenanceSkipChance"),
            new("happiness", "Happiness", "FlatHappiness"),
        },
        // most doubling first, then the most of everything else
        i => ToolbeltLists.Bonus(i, "DoublingChance") * 100 + ToolbeltLists.Bonus(i, "FoodPreservationChance")
             + ToolbeltLists.Bonus(i, "EnclosureMaintenanceSkipChance") + ToolbeltLists.Bonus(i, "FlatHappiness"));

    static readonly ToolbeltLists.ListDef RanchUtility = new("Utility", "UtilityItem",
        new ToolbeltLists.Sort[]
        {
            new(ToolbeltLists.Custom, "Custom order", null),
            new("doubling", "Doubling", "DoublingChance"),
            new("food", "Food saved", "FoodPreservationChance"),
            new("happiness", "Happiness", "FlatHappiness"),
        },
        i => ToolbeltLists.Bonus(i, "DoublingChance") * 100 + ToolbeltLists.Bonus(i, "FoodPreservationChance"));

    const string Title = "Meow Ranch";

    ModContext _ctx = null!;
    CharacterSettings<Settings> _store = null!;
    Settings _settings = new();
    Game? _game;
    RanchingEntity? _ranching;
    Texture2D? _icon;
    PageControls? _page;

    // Nothing is polled: the game says when maintenance drops (MaintenanceUpdated, on its maintenance timer) and
    // when the number of animals wanting pets changes (AnimalsWantingPetsChanged). Those set these flags (the game
    // may raise them off the main thread), and the next frame acts on them. Also set on load and on a setting change.
    volatile bool _checkRepair, _checkPet, _checkTools;
    bool _repairWarned;   // "Can't repair" was sent; again only after a repair or nothing being due
    ToolbeltLists _toolbelt = null!;
    Action? _unwatchTools;
    RanchingPassiveComponent? _watched;
    EventHandler? _maintenanceHandler;
    EventHandler<ValueChangedEventArgs<int>>? _petsHandler;

    // ui
    IWin? _win;
    SpinBox? _below;
    VBoxContainer? _toolbeltBox;
    readonly List<Control> _dimmed = new();   // everything under the top row, dimmed while Auto ranch is off
    readonly CheckBoxes _checks = new();

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        _store = new CharacterSettings<Settings>(ctx.Directory);
        ctx.Frame += OnFrame;
        _page = new PageControls(() => _settings, SaveSettings, () => _icon, () => _icon, ToggleWindow, ctx.Log);
        _toolbelt = new ToolbeltLists(Title, () => _settings.Enabled, RanchPotions, RanchUtility, () => _game, () => _ranching, () => _settings.Toolbelt, ctx.Log);

        GameSession.Opened += OnCharacterOpened;
        GameSession.Closed += OnCharacterClosed;
        GameSession.OfflineTick += OfflineTick;
        GameSession.OfflineEnded += _ => OfflineBoughtNotices();

        MeowcoreApi.RegisterFeature("meowranch", Title, "Repairs enclosures, pets and buys animals, and feeds treats.",
            icon: () => _icon,
            open: ShowWindow,
            enabled: () => _settings.Enabled && (_settings.AutoRepair || _settings.AutoPet || _settings.ManageTreats
                || _settings.Toolbelt.PotionsEnabled || _settings.Toolbelt.UtilityEnabled || (_settings.AutoBuy && _settings.Lands.Values.Any(l => l.Buy))));   // green while on and doing something
        MeowcoreApi.AddKey(ctx, Title, ShowWindow, Key.F5);   // F5 opens and closes the window (changeable in F1)
    }

    void OnCharacterOpened(Game game)
    {
        _game = game;
        _settings = _store.Load(game);
        _settings.RepairBelow = Math.Clamp(_settings.RepairBelow, 1, 100);
        _settings.TreatFeedings = Math.Max(0, _settings.TreatFeedings);
        if (_settings.AnimalDefaults < 1)
        {
            _settings.ManageTreats = true;
            _settings.Lands.Clear();   // each land starts again from the game's own Auto buy checkboxes
            _settings.AnimalDefaults = 1;
        }
        if (_settings.AnimalDefaults < 2)
        {
            if (_settings.TreatFeedings == 100) _settings.TreatFeedings = 10;
            _settings.AnimalDefaults = 2;
        }
        _ranching = game.Entities.GetAllObjects().OfType<RanchingEntity>().FirstOrDefault();
        if (_ranching == null) _ctx.Log("Ranching not found (game updated?).");
        _icon = Ui.LoadTexture(_ranching?.IconPath);
        bool fresh = _settings.Toolbelt.Defaults < 1;
        _toolbelt.Opened();
        if (fresh)   // both lists start on (Auto ranch starts off), sorted by Doubling
        {
            _settings.Toolbelt.PotionsEnabled = _settings.Toolbelt.UtilityEnabled = true;
            _settings.Toolbelt.PotionPriority = _settings.Toolbelt.UtilityPriority = "doubling";
        }
        Watch();
        _page?.Search();   // the ranching page may already be there
    }

    void Watch()
    {
        Unwatch();
        if (_ranching?.Passive is not { } ranch) return;
        _maintenanceHandler = (_, _) => _checkRepair = true;
        _petsHandler = (_, _) => _checkPet = true;
        ranch.MaintenanceUpdated += _maintenanceHandler;
        ranch.AnimalsWantingPetsChanged += _petsHandler;
        _watched = ranch;
        _unwatchTools = _toolbelt.Watch(() => _checkTools = true);   // a toolbelt slot emptied, or an item arrived
        WatchAnimals(ranch);
        _checkRepair = _checkPet = _checkTools = true;   // whatever is already due
    }

    void Unwatch()
    {
        if (_watched != null)
        {
            if (_maintenanceHandler != null) _watched.MaintenanceUpdated -= _maintenanceHandler;
            if (_petsHandler != null) _watched.AnimalsWantingPetsChanged -= _petsHandler;
            UnwatchAnimals(_watched);
        }
        _unwatchTools?.Invoke();
        _unwatchTools = null;
        _watched = null;
        _maintenanceHandler = null;
        _petsHandler = null;
    }

    void OnCharacterClosed(Game game)
    {
        if (_win is { Valid: true, Visible: true }) _win.Close();   // saves under the character it belongs to
        _page?.Remove();
        Unwatch();
        _game = null;
        _repairWarned = false;
        _floorWarned.Clear();
        lock (_offlineFills) _offlineFills.Clear();
        _ranching = null;
        _toolbelt.Clear();
    }

    // ================= frame loop =================
    // Runs every frame, but only acts on flags the game's events set; otherwise it returns straight away.
    void OnFrame()
    {
        BoughtNotices();
        if (_game == null || GameAccess.IsComputingOffline || _watched is not { } ranch) return;   // flags kept until offline catch-up ends
        Work(ranch, settingsOpen: _win is { Valid: true, Visible: true });
    }

    // During the game's offline catch-up: the same, on the game's thread, at each tick (Work while offline on).
    void OfflineTick(Game game)
    {
        BoughtNotices();
        if (_settings.WorkOffline && _watched is { } ranch) Work(ranch, settingsOpen: false);
    }

    // Acts on the flags the game's events set. While the window is open, animals and the toolbelt wait for it to close.
    void Work(RanchingPassiveComponent ranch, bool settingsOpen)
    {
        if (!_settings.Enabled) { _checkPet = _checkRepair = _checkTools = false; return; }   // Auto ranch off (turning it on saves, which checks again)
        if (!settingsOpen) TickAnimals(ranch);
        if (_checkPet) { _checkPet = false; if (_settings.AutoPet) TryPet(ranch); }
        if (_checkRepair) { _checkRepair = false; if (_settings.AutoRepair) TryRepair(ranch); }
        if (_checkTools && !settingsOpen)
        {
            _checkTools = false;
            _toolbelt.Equip();   // also locks the items it uses
        }
    }

    // "Pet All": only when an animal is asking for pets (the count the Ranching page shows next to the button).
    void TryPet(RanchingPassiveComponent ranch)
    {
        if (ranch.AnimalsWantingPets <= 0) return;
        try { ranch.PetAllAnimals(); }
        catch (Exception ex) { _ctx.Log($"Pet All failed: {ex.Message}"); }
    }

    // "Repair All" / "Repair All Possible": once any built enclosure has dropped below the chosen maintenance,
    // repair everything you can afford. Both buttons call RepairAllEnclosures, which repairs each enclosure on its
    // own and skips the ones you can't pay for. It is only pressed when at least one of them can be paid for.
    void TryRepair(RanchingPassiveComponent ranch)
    {
        double below = _settings.RepairBelow / 100.0;   // maintenance runs from 0 to 1
        var enclosures = ranch.ActiveLand.Values
            .Where(l => l.IsPurchased && l.ActiveEnclosure != null)
            .Select(l => l.ActiveEnclosure!)
            .ToList();
        var due = enclosures.Where(e => e.Maintenance < below).ToList();
        if (due.Count == 0) { _repairWarned = false; return; }

        try
        {
            // at least one enclosure that is below the % can be paid for (otherwise every check would top up
            // the ones above it a little at a time, and rounded-up costs make that wasteful)
            if (!due.Any(e => CanAffordRepair(ranch, e))) { RepairNotice(ranch, due[0]); return; }
            _repairWarned = false;
            ranch.RepairAllEnclosures();
        }
        catch (Exception ex) { _ctx.Log($"Repair All failed: {ex.Message}"); }
    }

    // A Recent Events notice, once, when an enclosure is due but nothing can be paid for: what the repair needs, each
    // with its icon, e.g. "Land 2 is below 75% and requires [icon] 2x Runite Bar." (the game's own entry can't be changed).
    void RepairNotice(RanchingPassiveComponent ranch, ActiveRanchingEnclosure enclosure)
    {
        if (_repairWarned || _game == null) return;
        _repairWarned = true;
        if (!_settings.ShowNotifications) return;
        using CostTracker costs = ranch.GetRepairCostTracker(enclosure.CurrentEnclosure.Costs, enclosure.Maintenance);
        var needs = costs.Items.Select(i => (icon: i.Item.Icon, text: ItemText.Count(i.Item, i.Quantity)))
            .Concat(costs.Currencies.Select(c => (icon: c.Currency.Icon,
                text: $"{c.Quantity:N0} {c.Currency.DisplayNameShort?.Text ?? c.Currency.DisplayName.Text}")))
            .ToList();
        string land = enclosure.ActiveLand?.Land.DisplayName.Text ?? "An enclosure";
        string start = $"{land} is below {_settings.RepairBelow}%";
        string plain = needs.Count == 0
            ? $"{start} and can't be repaired."
            : $"{start} and requires {string.Join(" and ", needs.Select(n => n.text))}.";
        string text = needs.Count == 0
            ? RecentEvents.Escape(plain)
            : $"{RecentEvents.Escape(start)} and requires "
                + $"{string.Join(" and ", needs.Select(n => RecentEvents.Icon(n.icon) + RecentEvents.Escape(n.text)))}.";
        // the list shows icons only inline (the entry's own icon is for the rare-event popup)
        Texture2D? icon = costs.Items.FirstOrDefault(i => i.MaxAffordable < 1)?.Item.Icon
            ?? costs.Currencies.FirstOrDefault(c => c.MaxAffordable < 1)?.Currency.Icon;
        if (!RecentEvents.Post(_game, Title, text, icon ?? _icon, log: _ctx.Log)) Ui.Toast(plain, icon ?? _icon);
    }

    // The cost of repairing one enclosure, from the game's own repair cost tracker.
    static bool CanAffordRepair(RanchingPassiveComponent ranch, ActiveRanchingEnclosure enclosure)
    {
        using CostTracker costs = ranch.GetRepairCostTracker(enclosure.CurrentEnclosure.Costs, enclosure.Maintenance);
        return costs.HasCosts && costs.MaxAffordable >= 1;
    }

    void SaveSettings()
    {
        _checkRepair = _checkPet = _checkTools = true;   // a switch or the % changed: act on it now, not at the next maintenance tick
        _syncAutoBuy = _checkTreats = true;   // the Auto buy checkboxes and treats follow the settings
        _page?.Refresh();                     // the page's switches show the settings
        if (_game != null) _store.Save(_game, _settings);
    }

    // ================= the Meow Ranch window =================
    void ShowWindow()
    {
        if (_game == null) return;
        if (_win is not { Valid: true }) BuildWindow();
        _checks.Refresh();
        if (_below != null && GodotObject.IsInstanceValid(_below)) _below.SetValueNoSignal(_settings.RepairBelow);
        RefreshToolbelt();
        RefreshAnimals();
        UpdateDim();
        MeowcoreApi.CloseMenu();
        _win!.Open();
    }

    // The ranching page's Meow Ranch button: opens the window, or closes it (saving) when it is already open.
    void ToggleWindow() => Ui.Toggle(_win, ShowWindow);

    // The toolbelt panel, drawn again each time the window opens (fresh bank counts) and after a Reset.
    void RefreshToolbelt()
    {
        if (_toolbeltBox == null || !GodotObject.IsInstanceValid(_toolbeltBox)) return;
        foreach (Node child in _toolbeltBox.GetChildren()) { _toolbeltBox.RemoveChild(child); child.QueueFree(); }
        if (_toolbelt.Items.Any()) _toolbeltBox.AddChild(_toolbelt.Panel(SaveSettings, RefreshToolbelt, 7, 38, boxed: false, sideBySide: true, utilityIcon: BeltIcon()));
    }

    // The Ranchers Belt's picture, for the toolbelt list.
    Texture2D? _beltIcon;
    Texture2D? BeltIcon() => _beltIcon ??= _game?.Data.GetDataRegistryOutput<Item>().GetAllObjects()
        .FirstOrDefault(i => Ids.Local(i.Id) == "RanchersBelt")?.Icon;

    // Auto ranch off: the settings under it are dimmed (they still save, but nothing is done).
    void UpdateDim()
    {
        foreach (Control c in _dimmed)
            if (GodotObject.IsInstanceValid(c)) c.Modulate = new Color(1, 1, 1, _settings.Enabled ? 1f : 0.6f);
    }

    void BuildWindow()
    {
        IWin win = Ui.MakeWindow(Title, 0, () => { _checkBuy = true; SaveSettings(); });   // closed: fill empty spaces
        win.SetIcon(_icon);
        _win = win;
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 10);
        _checks.Clear();

        // card 1: the switches, Care and the toolbelt; card 2: Animals and Treats; then the enclosure cards
        _dimmed.Clear();
        _lefts.Clear();
        VBoxContainer first = Ui.Card(body);
        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        first.AddChild(top);
        top.AddChild(_checks.Add("Auto ranch", () => _settings.Enabled, v =>
        {
            if (!v && _settings.AutoBuy) ClearAutoBuy();   // the game's Auto buy checkboxes Meow Ranch set: off again
            _settings.Enabled = v;
            SaveSettings();
            UpdateDim();
        }));
        top.AddChild(_checks.Add("Toggles on ranching page", () => _settings.ShowPageToggles, v => { _settings.ShowPageToggles = v; SaveSettings(); }));
        top.AddChild(_checks.Add("Show notifications", () => _settings.ShowNotifications, v => { _settings.ShowNotifications = v; SaveSettings(); }));
        Control offline = _checks.Add("Work while offline", () => _settings.WorkOffline, v => { _settings.WorkOffline = v; SaveSettings(); });
        offline.Tip("Keeps working while the game catches up on time you were away. Off: waits until it's done.");
        top.AddChild(offline);

        var careRow = new VBoxContainer();
        first.AddChild(careRow);
        _dimmed.Add(careRow);
        var content = new VBoxContainer();
        content.AddThemeConstantOverride("separation", 10);
        body.AddChild(content);
        _dimmed.Add(content);

        // Care beside the Toolbelt, Animals beside Treats (left parts the same width, so they line up)
        var (care, tools) = Pair(careRow);
        care = Ui.Section(care, Ui.LoadTexture("res://Assets/Skills/AnimalHusbandry/Heart.png") ?? _icon, "Care");   // the ranching page's pet heart
        care.AddChild(_checks.Add("Pet animals", () => _settings.AutoPet, v => { _settings.AutoPet = v; SaveSettings(); }));
        var repairRow = new HBoxContainer();
        repairRow.AddThemeConstantOverride("separation", 10);
        care.AddChild(repairRow);
        repairRow.AddChild(_checks.Add("Repair enclosures", () => _settings.AutoRepair, v => { _settings.AutoRepair = v; SaveSettings(); }));
        var belowRow = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        belowRow.AddThemeConstantOverride("separation", Ui.IconGap);
        belowRow.AddChild(new Label { Text = "when below", VerticalAlignment = VerticalAlignment.Center });
        _below = Ui.Number(1, 100, _settings.RepairBelow);
        _below.Format = "%d %%";
        _below.CustomMinimumSize = new Vector2(80, 0);
        _below.ValueChanged += v => { _settings.RepairBelow = Math.Clamp((int)v, 1, 100); SaveSettings(); };
        belowRow.AddChild(_below);
        repairRow.AddChild(belowRow);
        care.AddChild(Ui.Hint("75% recommended.", 300));

        _toolbeltBox = new VBoxContainer();
        tools.AddChild(_toolbeltBox);

        VBoxContainer second = Ui.Card(content);
        var (animals, treats) = Pair(second);
        BuildAnimalsSection(animals);
        BuildTreatsSection(treats);
        BuildEnclosures(content);
        Callable.From(AlignLefts).CallDeferred();   // after the window has its theme, so the widths are real
    }

    
    // The left parts of the two rows: once laid out, both as wide as the wider one's content (so the right parts line
    // up with no gap to spare).
    readonly List<Control> _lefts = new();

    void AlignLefts()
    {
        _lefts.RemoveAll(l => !GodotObject.IsInstanceValid(l));
        foreach (Control l in _lefts) l.CustomMinimumSize = Vector2.Zero;
        float width = _lefts.Count == 0 ? 0 : _lefts.Max(l => l.GetCombinedMinimumSize().X);
        foreach (Control l in _lefts) l.CustomMinimumSize = new Vector2(width, 0);
    }

    // A row of two parts: the left one as wide as its content (see AlignLefts), the right one taking the rest.
    (VBoxContainer left, VBoxContainer right) Pair(VBoxContainer content)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 12);
        content.AddChild(row);
        var left = new VBoxContainer();
        _lefts.Add(left);
        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddChild(left);
        row.AddChild(right);
        return (left, right);
    }

}
