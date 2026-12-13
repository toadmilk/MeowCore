using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GamesByMalcs.Melvor2.Components.ArtisanAction;   // ActiveArtisanRecipe
using GamesByMalcs.Melvor2.Components.Equipment;     // EquipmentComponent, EquipmentLoadout, EquipmentSetBonus
using GamesByMalcs.Melvor2.Components.Loadouts;      // LoadoutSlot, ActiveLoadoutSlot
using GamesByMalcs.Melvor2.Components.MagicSpells;   // MagicSpellsComponent, MagicSpellLoadout, ActiveMagicSpell, ActiveImbuement
using GamesByMalcs.Melvor2.Core;                     // ValueChangedEventArgs
using GamesByMalcs.Melvor2.Data.Items;               // Item, ItemQuantity
using GamesByMalcs.Melvor2.Modifiers;                // ModifierValues, ModifierEntry
using GamesByMalcs.Melvor2.Stats.Nodes;              // ValuesStatNode, ValueStatNode
using Meowcore;

namespace MeowRunecraft;

/// <summary>
/// Sync runes: the ratios follow what one cast costs with a loadout's spell and imbuement (their rune costs after
/// the game's modifiers). For the loadout you are using, the game's own selection; for another, the spell and
/// imbuement the game saved with it. The game says when the spell, the imbuement or the loadout changes
/// (MagicSpellsComponent.SelectedSpellChanged / SelectedImbuementChanged, LoadoutComponent.CurrentLoadoutChanged),
/// or a synced cost itself does (gear and the like), and the ratios are worked out again then (and each time the
/// window opens). The costs are reduced ones, not the spell's base: for the loadout you are using, what the combat
/// page shows; for another, worked out with that loadout's gear in place of what you are wearing.
/// </summary>
public partial class MeowRunecraft
{
    void HookSync()
    {
        if (_combat == null) return;
        MagicSpellsComponent magic = _combat.MagicSpells;
        LoadoutComponent loadouts = _combat.Loadouts;
        EventHandler<ValueChangedEventArgs<ActiveMagicSpell>> spell = (_, _) => _resync = true;
        EventHandler<ValueChangedEventArgs<ActiveImbuement>> imbuement = (_, _) => _resync = true;
        EventHandler<ValueChangedEventArgs<ActiveLoadoutSlot>> loadout = (_, _) => _resync = true;
        magic.SelectedSpellChanged += spell;
        magic.SelectedImbuementChanged += imbuement;
        loadouts.CurrentLoadoutChanged += loadout;
        _unhook.Add(() =>
        {
            magic.SelectedSpellChanged -= spell;
            magic.SelectedImbuementChanged -= imbuement;
            loadouts.CurrentLoadoutChanged -= loadout;
            UnwatchCosts();
        });
    }

    // The synced spell's and imbuement's cost numbers: a change (other gear, a bonus gained) means new ratios.
    readonly List<Action> _costWatch = new();

    void UnwatchCosts()
    {
        foreach (Action undo in _costWatch) undo();
        _costWatch.Clear();
    }

    void WatchCost(ValuesStatNode<ItemQuantity> runes)
    {
        EventHandler list = (_, _) => _resync = true;
        runes.ValuesChanged += list;
        _costWatch.Add(() => runes.ValuesChanged -= list);
        foreach (ValueStatNode<ItemQuantity> rune in runes.Values)
        {
            EventHandler<ValueChangedEventArgs<ItemQuantity>> value = (_, _) => _resync = true;
            rune.ValueChanged += value;
            _costWatch.Add(() => rune.ValueChanged -= value);
        }
    }

    // The loadouts you can pick (unlocked ones, in the game's order), with their names.
    List<(string id, string name)> Loadouts() =>
        _combat?.Loadouts.LoadoutDisplayOrder.Where(l => l.IsUnlocked)
            .Select(l => (l.Data.Id, string.IsNullOrWhiteSpace(l.Name) ? l.Data.DisplayName.Text : l.Name)).ToList()
        ?? new();

    // Ratios from the synced loadout (when Sync runes is on and the loadout is found).
    void Sync()
    {
        UnwatchCosts();   // watched again below, for the spell and imbuement synced now
        if (!_settings.Sync || LoadoutCosts() is not { } costs) return;
        bool changed = false;
        foreach (var rune in _runes)
        {
            string id = Ids.Local(rune.Recipe.Id);
            int want = costs.GetValueOrDefault(Product(rune));
            if (_settings.Ratios.GetValueOrDefault(id) == want) continue;
            _settings.Ratios[id] = want;
            changed = true;
        }
        if (!changed) return;
        SaveSettings();
        RefreshWindow();
    }

    // What one cast costs with the synced loadout: rune -> quantity (spell plus imbuement). Null: no such loadout.
    Dictionary<Item, int>? LoadoutCosts()
    {
        if (_combat == null) return null;
        MagicSpellsComponent magic = _combat.MagicSpells;
        LoadoutComponent loadouts = _combat.Loadouts;
        LoadoutSlot? slot = loadouts.ActiveLoadouts.Keys.FirstOrDefault(s => s.Id == _settings.SyncLoadout);
        if (slot == null) return null;

        var costs = new Dictionary<Item, int>();
        void Add(ValuesStatNode<ItemQuantity>? runes)   // after your reductions, as the combat page shows them
        {
            if (runes == null) return;
            foreach (ValueStatNode<ItemQuantity> node in runes.Values)
                if (node.Value is { } q) costs[q.Item] = costs.GetValueOrDefault(q.Item) + q.Quantity;
            WatchCost(runes);
        }

        // Another loadout: its own gear and set bonuses, plus reductions that don't come from gear.
        void AddSaved(IReadOnlyList<ItemQuantity> baseCosts, MagicSpellStats stats)
        {
            if (SavedRuneCosts(slot, baseCosts, stats) is not { } runes) { Add(stats.RuneCosts); return; }
            foreach ((Item rune, int quantity) in runes) costs[rune] = costs.GetValueOrDefault(rune) + quantity;
        }

        if (loadouts.CurrentLoadout?.Data == slot)   // the loadout you are using: the game's own selection
        {
            Add(magic.SelectedSpell?.RuneStats.RuneCosts);
            Add(magic.SelectedImbuement?.RuneStats.RuneCosts);
        }
        else if (Saved(magic)?.TryGetValue(slot, out MagicSpellLoadout? saved) == true && saved != null)
        {
            if (saved.SelectedSpell != null && magic.ActiveSpells.TryGetValue(saved.SelectedSpell, out ActiveMagicSpell? s))
                AddSaved(s.RuneCosts, s.RuneStats);
            if (saved.SelectedImbuement != null && magic.ActiveImbuements.TryGetValue(saved.SelectedImbuement, out ActiveImbuement? i))
                AddSaved(i.RuneCosts, i.RuneStats);
        }
        return costs;
    }

    // One cast's rune costs as they would be wearing a saved loadout's gear (only worn gear and its set bonuses
    // lower rune costs today; anything else the game counts is kept). Null: the gear can't be read.
    List<(Item rune, int quantity)>? SavedRuneCosts(LoadoutSlot slot, IReadOnlyList<ItemQuantity> baseCosts, MagicSpellStats stats)
    {
        EquipmentComponent equipment = _combat!.Equipment;
        if (Hidden.Get(equipment, "Loadouts") is not Dictionary<LoadoutSlot, EquipmentLoadout> gear
            || !gear.TryGetValue(slot, out EquipmentLoadout? set)
            || Hidden.Get(equipment, "SetBonusLookup") is not Dictionary<Item, List<EquipmentSetBonus>> sets
            || Hidden.Get(stats, "RuneCostModifierContexts") is not ValuesStatNode<MagicSpellModifierContext> contexts)
            return null;

        var worn = new HashSet<object>(equipment.EquippedItems);
        var saved = set.Slots.Values.Select(x => x.Equipped).OfType<EquipmentItem>().DistinctBy(x => x.Item).ToList();
        var bonuses = saved.Select(x => x.Equipment.Bonuses).OfType<ModifierValues>().ToList();
        foreach (EquipmentSetBonus bonus in saved.SelectMany(x => sets.GetValueOrDefault(x.Item) ?? new()).Distinct())
        {
            int pieces = saved.Count(x => bonus.Items.Contains(x.Item));
            bonuses.AddRange(bonus.Bonuses.Where(tier => pieces >= tier.ItemCount).Select(tier => tier.Modifiers));
        }

        var result = new List<(Item, int)>();
        foreach (ItemQuantity cost in baseCosts)
        {
            int at = contexts.Values.FindIndex(c => c.Value.Rune == cost.Item);
            if (at < 0) return null;
            MagicSpellModifierContext context = contexts.Values[at].Value;
            double flat = stats.FlatRuneCost.Sources.Values[at].Value
                .Where(e => e.Source is not EquipmentSetBonus && !worn.Contains(e.Source))
                .Sum(e => e.Value);
            flat += bonuses.SelectMany(b => b.Component)
                .Where(v => v.Stat == MagicSpellStats.DefaultModifiable.FlatRuneCost && v.Context.Objects.IsSubsetOf(context.Objects))
                .Sum(v => v.Value);
            result.Add((cost.Item, Math.Max(1, cost.Quantity + (int)flat)));   // as the game rounds it
        }
        return result;
    }

    // The spell and imbuement the game keeps for each loadout (MagicSpellsComponent.Loadouts isn't public).
    static readonly PropertyInfo? s_loadouts = typeof(MagicSpellsComponent).GetProperty("Loadouts",
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    static Dictionary<LoadoutSlot, MagicSpellLoadout>? Saved(MagicSpellsComponent magic) =>
        s_loadouts?.GetValue(magic) as Dictionary<LoadoutSlot, MagicSpellLoadout>;

    // The runes with a ratio that you can't craft yet (level too low): named in the window's warning.
    List<ActiveArtisanRecipe> Uncraftable() =>
        _runes.Where(r => Ratio(r) > 0 && r.Requirements?.AreMet == false).ToList();
}
