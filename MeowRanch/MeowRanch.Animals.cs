using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2.Components.CurrencyWallets;   // CurrencyQuantityChangedEventArgs
using GamesByMalcs.Melvor2.Core.CostTracking;        // CostTracker
using GamesByMalcs.Melvor2.Data.Items;               // Item
using GamesByMalcs.Melvor2.Entities.Ranching;
using Godot;
using Meowcore;

namespace MeowRanch;

/// <summary>
/// Rebuying animals, for each land set to Rebuy:
/// - The game's own Auto buy checkboxes (ActiveRanchingEnclosure.ToggleAutoBuyForAnimal, what the checkbox calls)
///   are kept on for the animal the priority picks and off for the rest, so the page shows what will be bought.
///   The game itself then rebuys that animal when one of them dies. While buying it would take gold below the
///   floor, its checkbox is off too (the game's own Auto buy doesn't know the floor).
/// - When an animal dies and the game didn't fill its space (another kind died, or the top pick couldn't be paid
///   for), the next animal in the priority that can be bought is added through the enclosure's own "Add animal"
///   call (ActiveRanchingEnclosure.AddNewAnimal, what AddAnimalOptionsView's button calls), only when that button
///   would be enabled: the animal is unlocked, there is room, and you can pay for it.
/// Only a death starts a purchase. It never sells or removes an animal.
///
/// Treats: the game's Treats list switches each treat on or off (RanchingPassiveComponent.ToggleTreat, the list's
/// own call). With treats managed, a treat stays on only while the bank holds 100 times what one feeding uses.
/// </summary>
public partial class MeowRanch
{
    public sealed class LandSettings
    {
        public bool Rebuy { get; set; } = false;
        public string Priority { get; set; } = SortCustom;
        public List<string> Order { get; set; } = new();      // animal ids, highest first
        public List<string> Disabled { get; set; } = new();   // animals never bought here
    }

    const string SortCustom = "custom";
    static readonly (string id, string label)[] Sorts =
    {
        (SortCustom, "Custom order"),
        ("xp", "XP / hour"),
        ("gp", "GP / hour"),
        ("fewest", "Fewest in bank"),
        ("fertiliser", "Fertiliser"),
    };
    const int TreatMultiple = 100;    // a treat stays on while the bank has this many feedings of it

    volatile bool _animalDied;   // set by the game's event (maybe off the main thread), acted on next frame
    volatile bool _syncAutoBuy;  // the Auto buy checkboxes need setting again (load, a setting changed, a death, gold changed)
    volatile bool _checkTreats;  // the game fed treats, an item came in, or animals or settings changed
    VBoxContainer? _animalsBox;
    EventHandler<RanchingAnimalRemovedEventArgs>? _removedHandler;
    EventHandler<CurrencyQuantityChangedEventArgs>? _goldHandler;
    EventHandler? _treatsFedHandler;
    EventHandler<EventArgs>? _countHandler;

    LandSettings Land(ActiveRanchingLand land)
    {
        string key = Ids.Local(land.Land.Id);
        if (!_settings.Lands.TryGetValue(key, out LandSettings? s)) _settings.Lands[key] = s = new LandSettings();
        // every animal this land's enclosure takes is in the order (an enclosure can be swapped for another kind)
        if (land.ActiveEnclosure?.CurrentEnclosure is { } enclosure)
            foreach (RanchingAnimal a in enclosure.Animals)
                if (!s.Order.Contains(a.Id)) s.Order.Add(a.Id);
        return s;
    }

    // The lands with an enclosure, in the player's order (dragged in the window): the first gets bought for first.
    List<ActiveRanchingLand> Lands(RanchingPassiveComponent ranch)
    {
        var lands = ranch.ActiveLand.Values.Where(l => l.IsPurchased && l.ActiveEnclosure?.CurrentEnclosure != null).ToList();
        foreach (ActiveRanchingLand l in lands)
            if (!_settings.LandOrder.Contains(Ids.Local(l.Land.Id))) _settings.LandOrder.Add(Ids.Local(l.Land.Id));
        return lands.OrderBy(l => _settings.LandOrder.IndexOf(Ids.Local(l.Land.Id))).ToList();
    }

    void WatchAnimals(RanchingPassiveComponent ranch)
    {
        _removedHandler = (_, e) => { if (e.Died) _animalDied = true; };   // only a death, not a sale
        ranch.AnimalRemovedFromEnclosure += _removedHandler;
        _goldHandler = (_, _) => _syncAutoBuy = true;   // gold crossed the floor (or not): the checkboxes may change
        ranch.Wallet.CurrencyQuantityChanged += _goldHandler;
        _treatsFedHandler = (_, _) => _checkTreats = true;   // the game's treat feeding: stocks went down
        ranch.TreatTimer.Fired += _treatsFedHandler;
        _countHandler = (_, _) => _checkTreats = true;       // animals added or gone: a feeding uses a different amount
        ranch.AnimalCountUpdated += _countHandler;
        GameBank.ItemGained += TreatGained;                  // stocks went up
        _syncAutoBuy = _checkTreats = true;
    }

    void UnwatchAnimals(RanchingPassiveComponent ranch)
    {
        if (_removedHandler != null) ranch.AnimalRemovedFromEnclosure -= _removedHandler;
        if (_goldHandler != null) ranch.Wallet.CurrencyQuantityChanged -= _goldHandler;
        if (_treatsFedHandler != null) ranch.TreatTimer.Fired -= _treatsFedHandler;
        if (_countHandler != null) ranch.AnimalCountUpdated -= _countHandler;
        GameBank.ItemGained -= TreatGained;
        _removedHandler = null;
        _goldHandler = null;
        _treatsFedHandler = null;
        _countHandler = null;
    }

    void TreatGained(Item item)
    {
        if (_settings.ManageTreats && ranchTreat(item)) _checkTreats = true;
        bool ranchTreat(Item i) => _ranching?.Passive is { } r
            && Lands(r).Any(l => l.ActiveEnclosure!.ActiveAnimals.Any(a => a.Recipe.Treats.Any(t => t.Item == i)));
    }

    // Every frame (when Auto ranch is on): rebuy after a death, the Auto buy checkboxes and treats, each only after a game event.
    void TickAnimals(RanchingPassiveComponent ranch)
    {
        if (_animalDied)
        {
            _animalDied = false;
            _syncAutoBuy = true;   // fewest in bank and the like may pick another animal now
            try { Rebuy(ranch); }
            catch (Exception ex) { _ctx.Log($"Rebuying animals failed: {ex.Message}"); }
        }
        if (_syncAutoBuy)
        {
            _syncAutoBuy = false;
            try { SyncAutoBuy(ranch); }
            catch (Exception ex) { _ctx.Log($"Auto buy checkboxes failed: {ex.Message}"); }
        }
        if (_checkTreats)
        {
            _checkTreats = false;
            try { if (_settings.ManageTreats) Treats(ranch); }
            catch (Exception ex) { _ctx.Log($"Treats failed: {ex.Message}"); }
        }
    }

    // The game's Auto buy checkboxes: on for the animal the priority picks (the first one that is unlocked),
    // off for the others; all off while buying the pick would take gold below the floor.
    void SyncAutoBuy(RanchingPassiveComponent ranch)
    {
        foreach (ActiveRanchingLand land in Lands(ranch))
        {
            LandSettings s = Land(land);
            if (!s.Rebuy) continue;
            ActiveRanchingEnclosure enclosure = land.ActiveEnclosure!;
            RanchingAnimal? top = Ranked(enclosure, s).FirstOrDefault(a => Unlocked(enclosure, a));
            if (top != null && !AboveFloor(enclosure, top)) top = null;
            SetAutoBuy(enclosure, top);
        }
    }

    // Auto buy on for just this animal (none: all off).
    static void SetAutoBuy(ActiveRanchingEnclosure enclosure, RanchingAnimal? only)
    {
        foreach (RanchingAnimal a in enclosure.CurrentEnclosure.Animals)
        {
            bool want = a == only;
            if (enclosure.AutoBuyAnimals.Contains(a) != want) enclosure.ToggleAutoBuyForAnimal(a, want);
        }
    }

    static bool Unlocked(ActiveRanchingEnclosure enclosure, RanchingAnimal animal) =>
        enclosure.DummyActiveAnimals.TryGetValue(animal, out ActiveRanchingAnimal? dummy) && dummy != null
        && dummy.Requirements?.AreMet != false;

    // ---------- rebuying ----------
    void Rebuy(RanchingPassiveComponent ranch)
    {
        foreach (ActiveRanchingLand land in Lands(ranch))
        {
            LandSettings s = Land(land);
            if (!s.Rebuy) continue;
            ActiveRanchingEnclosure enclosure = land.ActiveEnclosure!;
            // one at a time, best first, while there is room and something can be bought
            for (int guard = 0; guard < 64 && enclosure.ActiveAnimals.Count < enclosure.CurrentEnclosure.AnimalLimit; guard++)
            {
                var ranked = Ranked(enclosure, s);
                RanchingAnimal? pick = ranked.FirstOrDefault(a => CanBuy(enclosure, a));
                if (pick == null)
                {
                    // nothing bought: say so when the gold floor is what stopped it
                    RanchingAnimal? held = ranked.FirstOrDefault(a => CanBuy(enclosure, a, floor: false));
                    if (held != null) FloorNotice(enclosure, held);
                    break;
                }
                if (!enclosure.AddNewAnimal(pick, false)) break;
            }
        }
    }

    // A Recent Events notice: an animal wasn't bought because of the gold floor.
    void FloorNotice(ActiveRanchingEnclosure enclosure, RanchingAnimal animal)
    {
        if (!_settings.ShowNotifications || _game == null) return;
        string text = $"Didn't buy a {RecentEvents.Icon(animal.Icon)}{RecentEvents.Escape(animal.DisplayName.Singular)}: "
            + $"gold would drop below [b]{_settings.MinGold:N0}[/b] GP.";
        if (!RecentEvents.Post(_game, Title, text, animal.Icon, log: _ctx.Log))
            Ui.Toast($"Didn't buy a {animal.DisplayName.Singular}: gold floor", animal.Icon);
    }

    // What the game's Add animal button checks, plus the gold floor.
    bool CanBuy(ActiveRanchingEnclosure enclosure, RanchingAnimal animal, bool floor = true)
    {
        if (!enclosure.CanAddNewAnimal(animal)) return false;   // room, and the enclosure takes it
        if (!Unlocked(enclosure, animal)) return false;
        using CostTracker costs = enclosure.GetAnimalCostTracker(animal);
        return costs.MaxAffordable >= 1 && (!floor || AboveFloor(costs));
    }

    // Buying the animal leaves at least the floor's gold.
    bool AboveFloor(ActiveRanchingEnclosure enclosure, RanchingAnimal animal)
    {
        using CostTracker costs = enclosure.GetAnimalCostTracker(animal);
        return AboveFloor(costs);
    }

    bool AboveFloor(CostTracker costs) => costs.Currencies.All(c => c.CurrentQuantity - c.Quantity >= _settings.MinGold);

    // The enclosure's animals that are switched on, best first by the land's priority (ties: the custom order).
    List<RanchingAnimal> Ranked(ActiveRanchingEnclosure enclosure, LandSettings s)
    {
        var animals = enclosure.CurrentEnclosure.Animals.Where(a => !s.Disabled.Contains(a.Id)).ToList();
        int Custom(RanchingAnimal a) { int i = s.Order.IndexOf(a.Id); return i < 0 ? int.MaxValue : i; }
        Func<RanchingAnimal, double>? score = s.Priority switch
        {
            "xp" => a => Rates(enclosure, a).xp,
            "gp" => a => Rates(enclosure, a).gp,
            "fewest" => a => -Fewest(a),
            "fertiliser" => a => Rates(enclosure, a).fertiliser,
            _ => null,
        };
        return score == null
            ? animals.OrderBy(Custom).ToList()
            : animals.OrderByDescending(score).ThenBy(Custom).ToList();
    }

    // Per hour for one animal in this enclosure, from the game's own stats for it (the Add animal preview's):
    // XP, gold (products sold, less food at its sell price and the purchase spread over its life), Fertiliser.
    (double xp, double gp, double fertiliser) Rates(ActiveRanchingEnclosure enclosure, RanchingAnimal animal)
    {
        if (!enclosure.DummyActiveAnimals.TryGetValue(animal, out ActiveRanchingAnimal? d) || d == null) return (0, 0, 0);
        RanchingActionStats st = d.Stats;
        double Hours(double ms) => ms > 0 ? ms / 3_600_000.0 : double.PositiveInfinity;
        double product = Hours(st.ProductInterval.Value), food = Hours(st.FoodConsumptionInterval.Value), life = Hours(st.Interval.Value);
        double xp = d.XpToAdd / product;
        double gp = 0, fertiliser = 0;
        foreach (var node in st.Products.Values)
        {
            ItemQuantityDouble p = node.Value;
            gp += p.Quantity * (p.Item.SellsFor?.Quantity ?? 0) / product;
            if (IsFertiliser(p.Item)) fertiliser += p.Quantity / product;
        }
        foreach (var node in st.Eats.Values)
            gp -= node.Value.Quantity * (node.Value.Item.SellsFor?.Quantity ?? 0) / food;
        foreach (var node in st.CurrencyCost.Values)
            gp -= node.Value.Quantity / life;
        return (xp, gp, fertiliser);
    }

    // The fewest in the bank of what the animal makes (Fertiliser left out: it has a priority of its own).
    static double Fewest(RanchingAnimal animal)
    {
        var counts = animal.Products.Where(p => !IsFertiliser(p.Item)).Select(p => (double)GameBank.Quantity(p.Item)).ToList();
        return counts.Count == 0 ? double.MaxValue : counts.Min();
    }

    // An animal tile's tooltip: what it's worth per hour in this enclosure, and what it costs.
    string AnimalTooltip(ActiveRanchingEnclosure enclosure, RanchingAnimal animal)
    {
        var (xp, gp, fertiliser) = Rates(enclosure, animal);
        string text = $"{animal.DisplayName.Singular}\n{xp:N1} XP / hour\n{gp:N0} GP / hour";
        if (fertiliser > 0) text += $"\n{fertiliser:0.#} Fertiliser / hour";
        long cost = animal.PurchaseCosts.Currencies.Sum(c => c.Quantity);
        if (cost > 0) text += $"\nCosts {cost:N0} GP";
        if (!Unlocked(enclosure, animal)) text += "\nNot unlocked yet";
        return text;
    }

    static bool IsFertiliser(Item item) => Ids.Local(item.Id) == "Fertiliser";

    // ---------- treats ----------
    // Each treat the animals use: on while the bank has 100 feedings of it (the Treats list's total), off below that.
    void Treats(RanchingPassiveComponent ranch)
    {
        var treats = Lands(ranch).SelectMany(l => l.ActiveEnclosure!.ActiveAnimals)
            .SelectMany(a => a.Recipe.Treats).Select(t => t.Item).Distinct().ToList();
        foreach (Item treat in treats)
        {
            int perFeeding = ranch.GetTreatItemBreakdownPerAnimal(treat).Values.Sum();
            if (perFeeding <= 0) continue;
            bool on = GameBank.Quantity(treat) >= (long)perFeeding * TreatMultiple;
            bool isOn = !ranch.BlacklistedTreats.Contains(treat);
            if (on != isOn) ranch.ToggleTreat(treat);
        }
    }

    // ---------- the window's Animals section ----------
    void BuildAnimalsSection(VBoxContainer content)
    {
        var title = new HBoxContainer();
        title.AddThemeConstantOverride("separation", Ui.IconGap);
        title.AddChild(Ui.Icon(_icon, 32));
        title.AddChild(new Label { Text = "Animals", VerticalAlignment = VerticalAlignment.Center });
        content.AddChild(Ui.Indent(title, 8));

        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        content.AddChild(Ui.Indent(top, 8));
        top.AddChild(_checks.Add("Treats only with 100x in bank", () => _settings.ManageTreats, v => { _settings.ManageTreats = v; SaveSettings(); }));
        top.AddChild(Ui.Spacer());
        var floor = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        floor.AddThemeConstantOverride("separation", Ui.IconGap);
        floor.AddChild(new Label { Text = "Buy animals, but don't go below", VerticalAlignment = VerticalAlignment.Center });
        _minGold = Ui.Number(0, 1_000_000_000_000, _settings.MinGold);
        _minGold.Suffix = "GP";
        _minGold.CustomMinimumSize = new Vector2(150, 0);
        _minGold.ValueChanged += v => { _settings.MinGold = Math.Max(0, (long)v); SaveSettings(); };
        floor.AddChild(_minGold);
        top.AddChild(floor);

        _animalsBox = new VBoxContainer();
        content.AddChild(Ui.Indent(_animalsBox, 8));
    }

    SpinBox? _minGold;

    // One panel per land with an enclosure, drawn again each time the window opens and after a Reset.
    void RefreshAnimals()
    {
        if (_animalsBox == null || !GodotObject.IsInstanceValid(_animalsBox)) return;
        foreach (Node child in _animalsBox.GetChildren()) { _animalsBox.RemoveChild(child); child.QueueFree(); }
        if (_minGold != null && GodotObject.IsInstanceValid(_minGold)) _minGold.SetValueNoSignal(_settings.MinGold);
        if (_ranching?.Passive is not { } ranch) return;
        var lands = Lands(ranch);
        if (lands.Count == 0) { _animalsBox.AddChild(Ui.Dim("No enclosures built yet.")); return; }
        var grid = new GridContainer { Columns = 3 };
        grid.AddThemeConstantOverride("h_separation", 8);
        grid.AddThemeConstantOverride("v_separation", 8);
        // drag an enclosure by its title to move it (the order rebuys go in when gold is short)
        var drag = new DragReorder(_settings.LandOrder, () => { SaveSettings(); RefreshAnimals(); });
        foreach (ActiveRanchingLand land in lands) grid.AddChild(LandPanel(land, drag));
        _animalsBox.AddChild(grid);
    }

    Control LandPanel(ActiveRanchingLand land, DragReorder drag)
    {
        LandSettings s = Land(land);
        RanchingEnclosure enclosure = land.ActiveEnclosure!.CurrentEnclosure;
        var panel = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        panel.AddChild(Ui.Indent(box, 8, 6, 8, 8));

        var title = new HBoxContainer();
        title.AddThemeConstantOverride("separation", Ui.IconGap);
        title.AddChild(Ui.Icon(enclosure.Icon, 32));
        var names = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        names.AddThemeConstantOverride("separation", 0);
        names.AddChild(new Label { Text = enclosure.DisplayName.Text });
        Label sub = Ui.Dim($"{land.Land.DisplayName.Text} · {land.ActiveEnclosure.ActiveAnimals.Count}/{enclosure.AnimalLimit} animals");
        sub.AddThemeFontSizeOverride("font_size", 12);
        names.AddChild(sub);
        title.AddChild(names);
        box.AddChild(title);
        drag.Add(Ids.Local(land.Land.Id), panel, title);

        bool choice = enclosure.Animals.Count > 1;   // only one kind of animal: nothing to sort
        box.AddChild(PriorityRow.Make("Rebuy", s.Rebuy, v =>
            {
                s.Rebuy = v;
                if (!v && land.ActiveEnclosure != null) SetAutoBuy(land.ActiveEnclosure, null);   // the checkboxes Meow Ranch set: off again
            },
            choice ? Sorts.Select(x => x.label).ToList() : new List<string>(),
            Array.FindIndex(Sorts, x => x.id == s.Priority), i => s.Priority = Sorts[i].id,
            choice ? () => { s.Priority = SortCustom; s.Order.Clear(); s.Disabled.Clear(); Land(land); } : null,
            SaveSettings, RefreshAnimals));
        if (choice)
        {
            var byId = enclosure.Animals.ToDictionary(a => a.Id);
            box.AddChild(new PriorityIcons(s.Order, s.Disabled, id =>
                byId.TryGetValue(id, out RanchingAnimal? a) ? new PriorityIcons.Entry(id, a.Icon, AnimalTooltip(land.ActiveEnclosure!, a), Dim: !Unlocked(land.ActiveEnclosure!, a)) : null,
                SaveSettings, 6, 38).Root);
        }
        return panel;
    }
}
