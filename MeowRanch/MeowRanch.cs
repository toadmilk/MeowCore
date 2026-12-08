using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Core;                     // ValueChangedEventArgs
using GamesByMalcs.Melvor2.Core.CostTracking;        // CostTracker
using GamesByMalcs.Melvor2.Entities.Ranching;        // RanchingEntity, RanchingPassiveComponent
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowRanch;

/// <summary>
/// Meow Ranch: presses the Ranching page's "Repair All" and "Pet All" buttons for you when they need pressing.
/// Lives in the MeowCore menu (needs mods\MeowCore).
/// Both go through the exact calls those buttons make (RanchingActionView's handlers):
/// Repair All calls RanchingPassiveComponent.RepairAllEnclosures, Pet All calls RanchingPassiveComponent.PetAllAnimals.
/// The same conditions apply as by hand: repairs only happen when there is something you can afford to repair
/// (like the game's "Repair All Possible" button, which repairs what it can and skips the rest),
/// and pets only when an animal wants one.
/// </summary>
public class MeowRanch : IMod
{
    // ---------- settings (per character: mods\MeowRanch\settings.json) ----------
    public sealed class Settings
    {
        public bool AutoRepair { get; set; } = false;
        public int RepairBelow { get; set; } = 75;   // repair once an enclosure's maintenance drops below this %
        public bool AutoPet { get; set; } = false;
        public ToolbeltSettings Toolbelt { get; set; } = new();   // ranching's toolbelt potion and utility slots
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
    ToolbeltLists _toolbelt = null!;
    Action? _unwatchTools;
    RanchingPassiveComponent? _watched;
    EventHandler? _maintenanceHandler;
    EventHandler<ValueChangedEventArgs<int>>? _petsHandler;

    // ui
    IWin? _win;
    SpinBox? _below;
    VBoxContainer? _toolbeltBox;
    readonly CheckBoxes _checks = new();

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        _store = new CharacterSettings<Settings>(ctx.Directory);
        ctx.Frame += OnFrame;
        _page = new PageControls(() => _settings, SaveSettings, () => _icon, () => _icon, ToggleWindow, ctx.Log);
        _toolbelt = new ToolbeltLists(RanchPotions, RanchUtility, () => _game, () => _ranching, () => _settings.Toolbelt, ctx.Log);

        GameSession.Opened += OnCharacterOpened;
        GameSession.Closed += OnCharacterClosed;

        MeowcoreApi.RegisterFeature("meowranch", Title, "Keeps your enclosures in good repair and your animals happy.",
            icon: () => _icon,
            open: ShowWindow,
            enabled: () => _settings.AutoRepair || _settings.AutoPet || _settings.Toolbelt.PotionsEnabled || _settings.Toolbelt.UtilityEnabled);   // green while any is on
    }

    void OnCharacterOpened(Game game)
    {
        _game = game;
        _settings = _store.Load(game);
        _settings.RepairBelow = Math.Clamp(_settings.RepairBelow, 1, 100);
        _ranching = game.Entities.GetAllObjects().OfType<RanchingEntity>().FirstOrDefault();
        if (_ranching == null) _ctx.Log("Ranching not found (game updated?).");
        _icon = Ui.LoadTexture(_ranching?.IconPath);
        bool fresh = _settings.Toolbelt.Defaults < 1;
        _toolbelt.Opened();
        if (fresh) _settings.Toolbelt.PotionsEnabled = false;   // Meow Ranch has no master switch: both lists start off
        Watch();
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
        _checkRepair = _checkPet = _checkTools = true;   // whatever is already due
    }

    void Unwatch()
    {
        if (_watched != null)
        {
            if (_maintenanceHandler != null) _watched.MaintenanceUpdated -= _maintenanceHandler;
            if (_petsHandler != null) _watched.AnimalsWantingPetsChanged -= _petsHandler;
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
        _ranching = null;
        _toolbelt.Clear();
    }

    // ================= frame loop =================
    void OnFrame()
    {
        if (_game != null) _page?.Tick();   // Meow Ranch's switches on the ranching page
        if ((!_checkPet && !_checkRepair && !_checkTools) || _game == null || GameAccess.IsComputingOffline) return;   // flags kept until offline catch-up ends
        if (_watched is not { } ranch) return;
        if (_checkPet) { _checkPet = false; if (_settings.AutoPet) TryPet(ranch); }
        if (_checkRepair) { _checkRepair = false; if (_settings.AutoRepair) TryRepair(ranch); }
        if (_checkTools && _win is not { Valid: true, Visible: true })   // waits while the settings are being changed
        {
            _checkTools = false;
            foreach (var item in _toolbelt.Needed()) GameBank.Lock(item);   // so Meow Sell (if installed) leaves them
            _toolbelt.Equip();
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
        if (!enclosures.Any(e => e.Maintenance < below)) return;

        try
        {
            // at least one enclosure that is below the % can be paid for (otherwise every check would top up
            // the ones above it a little at a time, and rounded-up costs make that wasteful)
            if (!enclosures.Any(e => e.Maintenance < below && CanAffordRepair(ranch, e))) return;
            ranch.RepairAllEnclosures();
        }
        catch (Exception ex) { _ctx.Log($"Repair All failed: {ex.Message}"); }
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
        if (_toolbelt.Items.Any()) _toolbeltBox.AddChild(_toolbelt.Panel(SaveSettings, RefreshToolbelt, 7, 38));
    }

    void BuildWindow()
    {
        IWin win = Ui.MakeWindow(Title, 0, SaveSettings);
        win.SetIcon(_icon);
        _win = win;
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 10);
        _checks.Clear();

        // Repair All, with the maintenance it waits for
        var repairRow = new HBoxContainer();
        repairRow.AddThemeConstantOverride("separation", 16);
        body.AddChild(Ui.Indent(repairRow, 8));
        repairRow.AddChild(_checks.Add("Repair enclosures", () => _settings.AutoRepair, v => { _settings.AutoRepair = v; SaveSettings(); }));
        repairRow.AddChild(Ui.Spacer());
        var belowRow = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        belowRow.AddThemeConstantOverride("separation", Ui.IconGap);
        belowRow.AddChild(new Label { Text = "when below", VerticalAlignment = VerticalAlignment.Center });
        _below = Ui.Number(1, 100, _settings.RepairBelow);
        _below.Suffix = "%";
        _below.CustomMinimumSize = new Vector2(96, 0);
        _below.ValueChanged += v => { _settings.RepairBelow = Math.Clamp((int)v, 1, 100); SaveSettings(); };
        belowRow.AddChild(_below);
        repairRow.AddChild(belowRow);

        // Pet All
        body.AddChild(Ui.Indent(_checks.Add("Pet animals", () => _settings.AutoPet, v => { _settings.AutoPet = v; SaveSettings(); }), 8));

        body.AddChild(Ui.Hint("Lower % = fewer, cheaper repairs. 75% recommended.", 520));

        _toolbeltBox = new VBoxContainer();
        body.AddChild(_toolbeltBox);
    }

}
