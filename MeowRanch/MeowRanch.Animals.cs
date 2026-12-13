using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GamesByMalcs.Melvor2.Components.CurrencyWallets;   // CurrencyQuantityChangedEventArgs
using GamesByMalcs.Melvor2.Core.CostTracking;        // CostTracker
using GamesByMalcs.Melvor2.Data.Currencies;          // Currency
using GamesByMalcs.Melvor2.Data.Items;               // Item
using GamesByMalcs.Melvor2.Components.MasteryGuild;   // ActiveMasteryGuildTask
using GamesByMalcs.Melvor2.Entities.Ranching;
using GamesByMalcs.Melvor2.Entities.Ranching.Goals;        // PetAnimalGoal, FindAnimalVariantGoal
using GamesByMalcs.Melvor2.Entities.Ranching.Statistics;   // RanchingAnimalStatisticCondition
using Godot;
using MelvorModLoader;   // GameAccess.FindNode
using Meowcore;

namespace MeowRanch;

/// <summary>
/// Buying animals (with Auto buy on), for each land set to Buy:
/// - The game's own Auto buy checkboxes (ActiveRanchingEnclosure.ToggleAutoBuyForAnimal, what the checkbox calls)
///   are kept on for the animal the priority picks and off for the rest, so the page shows what will be bought.
///   The game itself then rebuys that animal when one of them dies. While buying it would take gold below the
///   floor, its checkbox is off too (the game's own Auto buy doesn't know the floor).
/// - When an animal dies and the game didn't fill its space (another kind died, or the top pick couldn't be paid
///   for), the next animal in the priority that can be bought is added through the enclosure's own "Add animal"
///   call (ActiveRanchingEnclosure.AddNewAnimal, what AddAnimalOptionsView's button calls), only when that button
///   would be enabled: the animal is unlocked, there is room, and you can pay for it.
/// Only a death starts a purchase, and then the enclosure is filled. It never sells or removes an animal.
/// A land seen for the first time starts from the game's own checkboxes: the ticked animals on, Buy on if any is.
///
/// Treats: the game's Treats list switches each treat on or off (RanchingPassiveComponent.ToggleTreat, the list's
/// own call). With treats managed, a treat stays on only while the bank holds that many feedings of it (10 to start).
/// </summary>
public partial class MeowRanch
{
    public sealed class LandSettings
    {
        public bool Buy { get; set; } = false;
        public string Priority { get; set; } = "fewest";   // saved per land, so only new ones start here
        public List<string> Order { get; set; } = new();      // animal ids, highest first
        public List<string> Disabled { get; set; } = new();   // animals never bought here
    }

    const string SortsTooltip = "Custom order: the first animal you can buy, in the icons' order.\n"
        + "XP / hour: the most Ranching XP.\n"
        + "GP / hour: the most gold from its products, after its food and price.\n"
        + "Fewest in bank: the animal whose products (not Fertiliser) you have the fewest of.\n"
        + "Fertiliser: the most Fertiliser.\n"
        + "Mastery tasks: easiest unfinished Mastery Guild task first, then the one closest to done.";

    const string SortCustom = "custom";
    static readonly (string id, string label)[] Sorts =
    {
        (SortCustom, "Custom order"),
        ("xp", "XP / hour"),
        ("gp", "GP / hour"),
        ("fewest", "Fewest in bank"),
        ("fertiliser", "Fertiliser"),
        ("mastery", "Mastery tasks"),
    };

    volatile bool _animalDied;   // set by the game's event (maybe off the main thread), acted on next frame
    volatile bool _syncAutoBuy;  // the Auto buy checkboxes need setting again (load, a setting changed, a death, gold changed)
    volatile bool _checkTreats;  // the game fed treats, an item came in, or animals or settings changed
    VBoxContainer? _animalsBox;
    EventHandler<RanchingAnimalRemovedEventArgs>? _removedHandler;
    EventHandler<CurrencyQuantityChangedEventArgs>? _goldHandler;
    EventHandler? _treatsFedHandler;
    EventHandler<EventArgs>? _countHandler;
    EventHandler<RanchingAnimalAddedEventArgs>? _addedHandler;

    // Animals bought since the last frame (or tick, offline), by enclosure, by Meow Ranch or the game's Auto buy.
    sealed class Bought
    {
        public readonly Dictionary<RanchingAnimal, int> Animals = new();
        public long Gold;
        public Currency? Currency;
    }
    readonly Dictionary<ActiveRanchingEnclosure, Bought> _bought = new();
    volatile bool _anyBought;
    readonly Dictionary<ActiveRanchingEnclosure, Bought> _offlineFills = new();   // fills during the catch-up, told once it ends
    readonly HashSet<ActiveRanchingEnclosure> _floorWarned = new();               // gold floor told; again after a buy there

    LandSettings Land(ActiveRanchingLand land)
    {
        string key = Ids.Local(land.Land.Id);
        bool fresh = !_settings.Lands.TryGetValue(key, out LandSettings? s);
        if (fresh) _settings.Lands[key] = s = new LandSettings();
        // every animal this land's enclosure takes is in the order (an enclosure can be swapped for another kind)
        if (land.ActiveEnclosure?.CurrentEnclosure is { } enclosure)
            foreach (RanchingAnimal a in enclosure.Animals)
                if (!s!.Order.Contains(a.Id)) s.Order.Add(a.Id);
        if (fresh && land.ActiveEnclosure is { } active) FromGame(active, s!);
        return s!;
    }

    // The game's own Auto buy checkboxes: ticked animals on, the rest off, Buy on if any is ticked.
    static void FromGame(ActiveRanchingEnclosure enclosure, LandSettings s)
    {
        s.Disabled = enclosure.CurrentEnclosure.Animals.Where(a => !enclosure.AutoBuyAnimals.Contains(a)).Select(a => a.Id).ToList();
        s.Buy = s.Disabled.Count < enclosure.CurrentEnclosure.Animals.Count;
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
        _addedHandler = (_, e) => { if (!e.Bred) NoteBought(e); };
        ranch.AnimalAddedToEnclosure += _addedHandler;
        GameBank.ItemGained += TreatGained;                  // stocks went up
        _syncAutoBuy = _checkTreats = true;
    }

    void UnwatchAnimals(RanchingPassiveComponent ranch)
    {
        if (_removedHandler != null) ranch.AnimalRemovedFromEnclosure -= _removedHandler;
        if (_goldHandler != null) ranch.Wallet.CurrencyQuantityChanged -= _goldHandler;
        if (_treatsFedHandler != null) ranch.TreatTimer.Fired -= _treatsFedHandler;
        if (_countHandler != null) ranch.AnimalCountUpdated -= _countHandler;
        if (_addedHandler != null) ranch.AnimalAddedToEnclosure -= _addedHandler;
        GameBank.ItemGained -= TreatGained;
        _addedHandler = null;
        _removedHandler = null;
        _goldHandler = null;
        _treatsFedHandler = null;
        _countHandler = null;
    }

    void TreatGained(Item item)
    {
        if (ranchTreat(item)) _checkTreats = true;
        bool ranchTreat(Item i) => _ranching?.Passive is { } r
            && Lands(r).Any(l => l.ActiveEnclosure!.ActiveAnimals.Any(a => a.Recipe.Treats.Any(t => t.Item == i)));
    }

    // Every frame or offline tick (when Auto ranch is on): buy after a death, the Auto buy checkboxes and treats, each only after a game event.
    void TickAnimals(RanchingPassiveComponent ranch)
    {
        if (_animalDied)
        {
            _animalDied = false;
            _syncAutoBuy = true;   // fewest in bank and the like may pick another animal now
            try { if (_settings.AutoBuy) BuyAnimals(ranch); }
            catch (Exception ex) { _ctx.Log($"Buying animals failed: {ex.Message}"); }
        }
        if (_syncAutoBuy)
        {
            _syncAutoBuy = false;
            try { if (_settings.AutoBuy) SyncAutoBuy(ranch); }
            catch (Exception ex) { _ctx.Log($"Auto buy checkboxes failed: {ex.Message}"); }
        }
        if (_checkTreats)
        {
            _checkTreats = false;
            try { Treats(ranch); }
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
            if (!s.Buy) continue;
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

    // Auto buy turned off: the checkboxes Meow Ranch set, off again.
    void ClearAutoBuy()
    {
        if (_ranching?.Passive is not { } ranch) return;
        foreach (ActiveRanchingLand land in Lands(ranch))
            if (Land(land).Buy) SetAutoBuy(land.ActiveEnclosure!, null);
    }

    // ---------- buying ----------
    void BuyAnimals(RanchingPassiveComponent ranch)
    {
        foreach (ActiveRanchingLand land in Lands(ranch))
        {
            LandSettings s = Land(land);
            if (!s.Buy) continue;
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
                    if (held != null && _floorWarned.Add(enclosure)) FloorNotice(enclosure, held);
                    break;
                }
                if (!enclosure.AddNewAnimal(pick, false)) break;
            }
        }
    }

    void NoteBought(RanchingAnimalAddedEventArgs e)
    {
        if (e.ActiveAnimal is not { } animal) return;
        lock (_bought)
        {
            _floorWarned.Remove(animal.Enclosure);
            if (!_bought.TryGetValue(animal.Enclosure, out Bought? b)) _bought[animal.Enclosure] = b = new Bought();
            b.Animals[animal.Recipe] = b.Animals.GetValueOrDefault(animal.Recipe) + 1;
            foreach (var c in e.Transaction?.Currencies?.Removals ?? Array.Empty<CurrencyQuantity>())
            {
                b.Gold += c.Quantity;
                b.Currency ??= c.Currency;
            }
        }
        _anyBought = true;
    }

    // A Recent Events notice when more than one animal went into an enclosure at once (a fill, not one replacing a death).
    void BoughtNotices()
    {
        if (!_anyBought) return;
        _anyBought = false;
        List<KeyValuePair<ActiveRanchingEnclosure, Bought>> fills;
        lock (_bought)
        {
            fills = _bought.Where(b => b.Value.Animals.Values.Sum() > 1).ToList();
            _bought.Clear();
        }
        if (GameSession.Offline)   // the catch-up: added up per enclosure, told once it ends
        {
            lock (_offlineFills)
                foreach (var (enclosure, b) in fills)
                {
                    if (!_offlineFills.TryGetValue(enclosure, out Bought? t)) _offlineFills[enclosure] = t = new Bought();
                    foreach (var (a, n) in b.Animals) t.Animals[a] = t.Animals.GetValueOrDefault(a) + n;
                    t.Gold += b.Gold;
                    t.Currency ??= b.Currency;
                }
            return;
        }
        PostBought(fills.Select(f => f.Value));
    }

    void OfflineBoughtNotices()
    {
        List<Bought> fills;
        lock (_offlineFills) { fills = _offlineFills.Values.ToList(); _offlineFills.Clear(); }
        PostBought(fills);
    }

    void PostBought(IEnumerable<Bought> fills)
    {
        if (!_settings.ShowNotifications || _game == null) return;
        foreach (Bought b in fills)
        {
            string list = string.Join(", ", b.Animals.Select(a =>
                $"{RecentEvents.Icon(a.Key.Icon)}[b]{a.Value:N0}x[/b] {RecentEvents.Escape(a.Value == 1 ? a.Key.DisplayName.Singular : a.Key.DisplayName.Plural)}"));
            string cost = b.Currency == null || b.Gold <= 0 ? "" : $" for {RecentEvents.Icon(b.Currency.Icon)}[b]{b.Gold:N0}[/b]";
            RecentEvents.Post(_game, Title, $"Bought {list}{cost}.", b.Animals.Keys.First().Icon, log: _ctx.Log);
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
        if (s.Priority == "mastery")   // the easiest task's tier first, then how little of it is left; no task: last
        {
            var tasks = MasteryTasks(enclosure.CurrentEnclosure.Animals.ToList());
            return animals.OrderBy(a => tasks.TryGetValue(a, out var t) ? t.tier : int.MaxValue)
                .ThenBy(a => tasks.TryGetValue(a, out var t) ? t.left : double.MaxValue).ThenBy(Custom).ToList();
        }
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

    // Each animal's easiest unfinished Ranching Mastery task (one that names it: pet it, find its variant, a statistic of
    // it): its tier (Novice first, like Meow Farm's) and how much of it is left. Level tasks name no animal and are left out.
    static readonly string[] Tiers = { "Novice", "Easy", "Adept", "Intermediate", "Hard", "Expert" };

    Dictionary<RanchingAnimal, (int tier, double left)> MasteryTasks(List<RanchingAnimal> animals)
    {
        var best = new Dictionary<RanchingAnimal, (int tier, double left)>();
        if (_ranching?.MasteryGuild?.ActiveTasks is not { } active) return best;
        RanchingAnimal? OfVariant(RanchingAnimalVariant? v) =>
            v == null ? null : animals.FirstOrDefault(a => a.BaseVariant == v || a.Variants.Any(w => w.Variant == v));
        foreach (ActiveMasteryGuildTask t in active.Values)
        try
        {
            if (t.IsComplete) continue;
            RanchingAnimal? animal = t.Task.Goal switch
            {
                PetAnimalGoal g => g.Animal ?? OfVariant(g.Variant),
                FindAnimalVariantGoal g => OfVariant(g.Variant),
                _ => null,
            } ?? (t.Task.ConditionGoal as RanchingAnimalStatisticCondition)?.Animal;
            if (animal == null) continue;
            int tier = Array.IndexOf(Tiers, t.Category != null ? Ids.Local(t.Category.Id) : "");
            if (tier < 0) tier = Tiers.Length;
            double left = t.ActiveGoal is { } goal ? Math.Max(0, goal.MaxProgress - goal.CurrentProgress)
                : t.Task.ConditionGoal is RanchingAnimalStatisticCondition c ? Math.Max(0, c.Value - c.Statistic.GetValue(animal)) : 0;
            if (!best.TryGetValue(animal, out var cur) || tier < cur.tier || (tier == cur.tier && left < cur.left))
                best[animal] = (tier, left);
        }
        catch { }   // a task of a kind not understood here: left out
        return best;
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
    // Each treat the animals use: off if you switched it off here; otherwise (Use treats) on while the bank has
    // enough feedings of it (the Treats list's total), off below that. 0 feedings: always on.
    void Treats(RanchingPassiveComponent ranch)
    {
        var treats = Lands(ranch).SelectMany(l => l.ActiveEnclosure!.ActiveAnimals)
            .SelectMany(a => a.Recipe.Treats).Select(t => t.Item).Distinct().ToList();
        var changed = new List<Item>();
        foreach (Item treat in treats)
        {
            int perFeeding = ranch.GetTreatItemBreakdownPerAnimal(treat).Values.Sum();
            if (perFeeding <= 0) continue;
            bool isOn = !ranch.BlacklistedTreats.Contains(treat);
            bool on = _settings.TreatsOff.Contains(treat.Id) ? false
                : _settings.ManageTreats ? GameBank.Quantity(treat) >= (long)perFeeding * _settings.TreatFeedings
                : isOn;   // Use treats off: left as it is
            if (on != isOn) { ranch.ToggleTreat(treat); changed.Add(treat); }
        }
        if (changed.Count > 0 && MainThread.IsCurrent) ShowTreats(ranch, changed);   // not on the game's thread (offline catch-up): no page is shown then
    }

    // The ranching page's Treats list (if it's open) only redraws a treat's icon when its own button is pressed.
    // So it gets the same two calls that button makes after switching a treat: the icon greyed or not, and the
    // "disabled" count.
    static readonly MethodInfo? s_treatIcon = typeof(RanchingTotalTreatsView).GetMethod("SetTreatIconAsBlacklisted",
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    static readonly MethodInfo? s_treatCount = typeof(RanchingTotalTreatsView).GetMethod("UpdateDisabledTreatCountLabel",
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    void ShowTreats(RanchingPassiveComponent ranch, List<Item> treats)
    {
        if (GameAccess.FindNode<RanchingTotalTreatsView>(Ui.Tree.Root) is not { } view) return;
        try
        {
            foreach (Item treat in treats) s_treatIcon?.Invoke(view, new object[] { treat, ranch.BlacklistedTreats.Contains(treat) });
            s_treatCount?.Invoke(view, null);
        }
        catch (Exception ex) { _ctx.Log($"Treats list redraw failed: {ex.Message}"); }
    }

    // ---------- the window's Animals section (left, under Care) ----------
    void BuildAnimalsSection(VBoxContainer left)
    {
        VBoxContainer animals = Ui.Section(left, _icon, "Animals");

        // Auto buy, and the gold it leaves
        var buyRow = new HBoxContainer();
        buyRow.AddThemeConstantOverride("separation", 10);
        animals.AddChild(buyRow);
        buyRow.AddChild(_checks.Add("Auto buy", () => _settings.AutoBuy, v =>
        {
            if (!v) ClearAutoBuy();
            _settings.AutoBuy = v;
            SaveSettings();
        }));
        var floor = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        floor.AddThemeConstantOverride("separation", Ui.IconGap);
        floor.AddChild(new Label { Text = "don't go below", VerticalAlignment = VerticalAlignment.Center });
        _minGold = Ui.Number(0, 1_000_000_000_000, _settings.MinGold);
        _minGold.Suffix = "GP";
        _minGold.CustomMinimumSize = new Vector2(130, 0);
        _minGold.ValueChanged += v => { _settings.MinGold = Math.Max(0, (long)v); SaveSettings(); };
        floor.AddChild(_minGold);
        buyRow.AddChild(floor);
        animals.AddChild(Ui.Hint("Fills the whole enclosure when one dies. Gets expensive quickly.", 400));
    }

    // The enclosure cards, across the window under Animals and Treats.
    void BuildEnclosures(VBoxContainer content)
    {
        _animalsBox = new VBoxContainer();
        content.AddChild(Ui.Indent(_animalsBox, 8));
        content.AddChild(Ui.Hint(PriorityIcons.HowTo, 640));   // under the cards, at the bottom
    }

    // ---------- the window's Treats section (right, under the toolbelt) ----------
    void BuildTreatsSection(VBoxContainer right)
    {
        VBoxContainer treats = Ui.Section(right, null, "Treats", out TextureRect pic);
        _treatsIcon = pic;

        // Use treats, and how many feedings the bank must hold
        var treatRow = new HBoxContainer();
        treatRow.AddThemeConstantOverride("separation", 16);
        treats.AddChild(treatRow);
        treatRow.AddChild(_checks.Add("Use treats", () => _settings.ManageTreats, v => { _settings.ManageTreats = v; SaveSettings(); }));
        var feedings = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        feedings.AddThemeConstantOverride("separation", Ui.IconGap);
        feedings.AddChild(new Label { Text = "while the bank has", VerticalAlignment = VerticalAlignment.Center });
        _treatFeedings = Ui.Number(0, 1_000_000, _settings.TreatFeedings);   // 0: every treat not switched off
        _treatFeedings.CustomMinimumSize = new Vector2(110, 0);
        _treatFeedings.ValueChanged += v => { _settings.TreatFeedings = Math.Max(0, (int)v); SaveSettings(); };
        feedings.AddChild(_treatFeedings);
        feedings.AddChild(new Label { Text = "feedings", VerticalAlignment = VerticalAlignment.Center });
        treatRow.AddChild(feedings);

        _treatsBox = new VBoxContainer();
        treats.AddChild(_treatsBox);
        treats.AddChild(Ui.Hint("Only green treats are fed.", 300));
    }

    const int CardWidth = 340;   // an enclosure card: room for Buy, the priority list and Reset on one line

    SpinBox? _minGold, _treatFeedings;
    VBoxContainer? _treatsBox;
    TextureRect? _treatsIcon;
    List<string> _treatOrder = new();

    // Every treat any animal can eat (from the game's data), each on or off. Drawn again each time the window opens.
    void RefreshTreats()
    {
        if (_treatsBox == null || !GodotObject.IsInstanceValid(_treatsBox) || _game == null) return;
        foreach (Node child in _treatsBox.GetChildren()) { _treatsBox.RemoveChild(child); child.QueueFree(); }
        var treats = _game.Data.GetDataRegistryOutput<RanchingAnimal>().GetAllObjects()
            .SelectMany(a => a.Treats).Select(t => t.Item).Where(i => i != null).Distinct().ToList();
        if (treats.Count == 0) { _treatsBox.AddChild(Ui.Dim("No treats.")); return; }
        if (_treatsIcon != null && GodotObject.IsInstanceValid(_treatsIcon)) _treatsIcon.Texture = treats[0].Icon;
        var byId = treats.ToDictionary(i => i.Id);
        _treatOrder = treats.Select(i => i.Id).ToList();
        _treatsBox.AddChild(new PriorityIcons(_treatOrder, _settings.TreatsOff, id =>
            byId.TryGetValue(id, out Item? item) ? new PriorityIcons.Entry(id, item.Icon, ItemText.Tooltip(item)) : null,
            SaveSettings, treats.Count, 38, reorder: false, gap: 2).Root);   // all on one row, however many treats the game has
    }

    // One panel per land with an enclosure, drawn again each time the window opens and after a Reset.
    void RefreshAnimals()
    {
        if (_animalsBox == null || !GodotObject.IsInstanceValid(_animalsBox)) return;
        foreach (Node child in _animalsBox.GetChildren()) { _animalsBox.RemoveChild(child); child.QueueFree(); }
        if (_minGold != null && GodotObject.IsInstanceValid(_minGold)) _minGold.SetValueNoSignal(_settings.MinGold);
        if (_treatFeedings != null && GodotObject.IsInstanceValid(_treatFeedings)) _treatFeedings.SetValueNoSignal(_settings.TreatFeedings);
        RefreshTreats();
        if (_ranching?.Passive is not { } ranch) return;
        var lands = Lands(ranch);
        if (lands.Count == 0) { _animalsBox.AddChild(Ui.Dim("No enclosures built yet.")); return; }
        var grid = new GridContainer { Columns = 3 };   // three big cards a row (up to 15 enclosures)
        grid.AddThemeConstantOverride("h_separation", 8);
        grid.AddThemeConstantOverride("v_separation", 8);
        // drag an enclosure by its title to move it (the order purchases go in when gold is short)
        var drag = new DragReorder(_settings.LandOrder, () => { SaveSettings(); RefreshAnimals(); });
        foreach (ActiveRanchingLand land in lands) grid.AddChild(LandPanel(land, drag));
        _animalsBox.AddChild(grid);
    }

    // An enclosure's picture: its first tier's, the one the game's Choose this Enclosure screen shows (the later Elk,
    // Wolf, Dragon and Golem tiers only have the skill's picture).
    Texture2D? EnclosureIcon(RanchingEnclosure enclosure)
    {
        var all = _game?.Data.GetDataRegistryOutput<RanchingEnclosure>().GetAllObjects().ToList() ?? new();
        for (int i = 0; i < all.Count; i++)   // back down the upgrades (bounded, in case of a loop)
        {
            RanchingEnclosure? lower = all.FirstOrDefault(e => e.UpgradesTo == enclosure);
            if (lower == null) break;
            enclosure = lower;
        }
        return enclosure.Icon;
    }

    Control LandPanel(ActiveRanchingLand land, DragReorder drag)
    {
        LandSettings s = Land(land);
        RanchingEnclosure enclosure = land.ActiveEnclosure!.CurrentEnclosure;
        PanelContainer panel = Ui.CardPanel();
        panel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        panel.CustomMinimumSize = new Vector2(CardWidth, 0);
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        panel.AddChild(Ui.Indent(box, 8, 6, 8, 8));

        var title = new HBoxContainer();
        title.AddThemeConstantOverride("separation", Ui.IconGap);
        Control icon = Ui.Icon(EnclosureIcon(enclosure), 32);
        title.AddChild(icon);
        var names = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        names.AddThemeConstantOverride("separation", 0);
        names.AddChild(new Label { Text = enclosure.DisplayName.Text });
        Label sub = Ui.Dim($"{land.Land.DisplayName.Text} · {land.ActiveEnclosure.ActiveAnimals.Count}/{enclosure.AnimalLimit} animals");
        sub.AddThemeFontSizeOverride("font_size", 12);
        names.AddChild(sub);
        title.AddChild(names);
        box.AddChild(title);
        drag.Add(Ids.Local(land.Land.Id), panel, title);

        // the animal icons are the Buy switch: any green, this enclosure is bought for; all grey, it isn't
        bool AllOff() => enclosure.Animals.All(a => s.Disabled.Contains(a.Id));
        if (!s.Buy && !AllOff()) s.Disabled = enclosure.Animals.Select(a => a.Id).ToList();   // Buy was off: show it as all grey
        void DimIcon() => icon.Modulate = new Color(1, 1, 1, AllOff() ? 0.45f : 1);   // nothing bought here: greyed
        DimIcon();
        var byId = enclosure.Animals.ToDictionary(a => a.Id);
        var iconRow = new HFlowContainer();   // the icons, then the priority beside them (under them if there's no room)
        iconRow.AddThemeConstantOverride("h_separation", 12);
        iconRow.AddThemeConstantOverride("v_separation", 6);
        box.AddChild(iconRow);
        iconRow.AddChild(new PriorityIcons(s.Order, s.Disabled, id =>
            byId.TryGetValue(id, out RanchingAnimal? a) ? new PriorityIcons.Entry(id, a.Icon, AnimalTooltip(land.ActiveEnclosure!, a), Dim: !Unlocked(land.ActiveEnclosure!, a)) : null,
            () =>
            {
                bool buy = !AllOff();
                if (buy != s.Buy)
                {
                    s.Buy = buy;
                    if (!buy && _settings.AutoBuy && land.ActiveEnclosure != null) SetAutoBuy(land.ActiveEnclosure, null);   // the checkboxes Meow Ranch set: off again
                }
                DimIcon();
                SaveSettings();
            }, 6, 38).Root);
        if (enclosure.Animals.Count > 1)   // only with more than one kind of animal: otherwise nothing to sort
        {
            var priority = new OptionButton { TooltipText = SortsTooltip, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            // "Mastery tasks" only while a task names one of this land's animals (or it is already chosen)
            var tasks = MasteryTasks(land.ActiveEnclosure!.CurrentEnclosure.Animals.ToList());
            var sorts = Sorts.Where(x => x.id != "mastery" || s.Priority == "mastery" || land.ActiveEnclosure.CurrentEnclosure.Animals.Any(tasks.ContainsKey)).ToArray();
            foreach (var (_, label) in sorts) priority.AddItem(label);
            priority.Selected = Math.Max(0, Array.FindIndex(sorts, x => x.id == s.Priority));
            priority.ItemSelected += i => { s.Priority = sorts[(int)i].id; SaveSettings(); };
            iconRow.AddChild(priority);
        }
        return panel;
    }
}
