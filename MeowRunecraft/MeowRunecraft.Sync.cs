using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GamesByMalcs.Melvor2.Components.ArtisanAction;   // ActiveArtisanRecipe
using GamesByMalcs.Melvor2.Components.Loadouts;      // LoadoutSlot, ActiveLoadoutSlot
using GamesByMalcs.Melvor2.Components.MagicSpells;   // MagicSpellsComponent, MagicSpellLoadout, ActiveMagicSpell, ActiveImbuement
using GamesByMalcs.Melvor2.Core;                     // ValueChangedEventArgs
using GamesByMalcs.Melvor2.Data.Items;               // Item, ItemQuantity
using Meowcore;

namespace MeowRunecraft;

/// <summary>
/// Sync runes: the ratios follow what one cast costs with a loadout's spell and imbuement (their rune costs after
/// the game's modifiers). For the loadout you are using, the game's own selection; for another, the spell and
/// imbuement the game saved with it. The game says when the spell, the imbuement or the loadout changes
/// (MagicSpellsComponent.SelectedSpellChanged / SelectedImbuementChanged, LoadoutComponent.CurrentLoadoutChanged),
/// and the ratios are worked out again then (and each time the window opens).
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
        });
    }

    // The loadouts you can pick (unlocked ones, in the game's order), with their names.
    List<(string id, string name)> Loadouts() =>
        _combat?.Loadouts.LoadoutDisplayOrder.Where(l => l.IsUnlocked)
            .Select(l => (l.Data.Id, string.IsNullOrWhiteSpace(l.Name) ? l.Data.DisplayName.Text : l.Name)).ToList()
        ?? new();

    // Ratios from the synced loadout (when Sync runes is on and the loadout is found).
    void Sync()
    {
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
        void Add(IEnumerable<ItemQuantity>? runes)
        {
            if (runes == null) return;
            foreach (ItemQuantity q in runes) costs[q.Item] = costs.GetValueOrDefault(q.Item) + q.Quantity;
        }

        if (loadouts.CurrentLoadout?.Data == slot)   // the loadout you are using: the game's own selection
        {
            Add(magic.SelectedSpell?.RuneCosts);
            Add(magic.SelectedImbuement?.RuneCosts);
        }
        else if (Saved(magic)?.TryGetValue(slot, out MagicSpellLoadout? saved) == true && saved != null)
        {
            if (saved.SelectedSpell != null && magic.ActiveSpells.TryGetValue(saved.SelectedSpell, out ActiveMagicSpell? s)) Add(s.RuneCosts);
            if (saved.SelectedImbuement != null && magic.ActiveImbuements.TryGetValue(saved.SelectedImbuement, out ActiveImbuement? i)) Add(i.RuneCosts);
        }
        return costs;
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
