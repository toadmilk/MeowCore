using System.Linq;
using GamesByMalcs.Melvor2.Data.Items;   // Item
using Meowcore;

namespace MeowFarm;

/// <summary>
/// Meow Farm's toolbelt panel: keeps farming's Potion slot and Utility slots filled by a priority you set.
/// The work is Meow Core's ToolbeltLists (shared with Meow Ranch); this file only says which priorities farming has
/// and what its default orders are.
/// </summary>
public partial class MeowFarm
{
    static readonly ToolbeltLists.ListDef FarmPotions = new("Potions", "Potion",
        new ToolbeltLists.Sort[]
        {
            new(ToolbeltLists.Custom, "Custom order", null),
            new("crops", "Crops", "PercentProductQuantity"),
            new("saved", "Seeds saved", "PreservationChance"),
        },
        // most crops first, then most seeds saved
        i => ToolbeltLists.Bonus(i, "PercentProductQuantity") * 100 + ToolbeltLists.Bonus(i, "PreservationChance"));

    static readonly ToolbeltLists.ListDef FarmUtility = new("Utility", "UtilityItem",
        new ToolbeltLists.Sort[]
        {
            new("auto", "Automatic", null, Help: "Automatic: the items that give the most harvest. A slot can stay empty."),   // ChooseUtility
            new(ToolbeltLists.Custom, "Custom order", null),
            new("pest", "Pest protection", "FlatPestProtection"),
            new("disease", "Disease protection", "FlatDiseaseProtection"),
            new("saved", "Seeds saved", "PreservationChance"),
        },
        // most pest protection first; Poison Pod (it lowers disease protection) last
        i => ToolbeltLists.Bonus(i, "FlatPestProtection"),
        GoesLast: IsPoisonPod);

    static bool IsPoisonPod(Item i) => Ids.Local(i.Id) == "PoisonPod";

    ToolbeltLists? _toolbelt;
    ToolbeltLists Toolbelt => _toolbelt ??= new ToolbeltLists(Title, () => _settings.Enabled, FarmPotions, FarmUtility with { Auto = ChooseUtility }, () => _game, () => _farming,
        () => _settings.Toolbelt, _ctx.Log);

    // On load: the lists brought up to date, plus the changes made to farming's defaults since they were first saved.
    void ToolbeltOpened()
    {
        bool fresh = _settings.Toolbelt.Defaults < 1;
        Toolbelt.Opened();
        ToolbeltSettings t = _settings.Toolbelt;
        if (fresh)   // a new save: both lists on, sorted by Seeds saved
        {
            t.UtilityEnabled = true;
            t.PotionPriority = "saved";
        }
        if (t.Defaults < 2) t.UtilityDisabled.RemoveAll(id => Ids.Local(id) == "FirefliesinaJarFarming");   // now on by default
        if (t.Defaults < 3)
        {
            string? pod = t.UtilityOrder.FirstOrDefault(id => Ids.Local(id) == "PoisonPod");
            if (pod != null) { t.UtilityOrder.Remove(pod); t.UtilityOrder.Add(pod); }   // Poison Pod last
        }
        if (t.Defaults < 4) t.PotionsEnabled = true;   // now on by default
        if (t.Defaults < 5) t.UtilityDisabled.RemoveAll(id => Ids.Local(id) == "PoisonPod");   // now on by default
        if (t.Defaults < 5 && (fresh || t.UtilityPriority == "saved")) t.UtilityPriority = "auto";   // now the default
        t.Defaults = 5;
    }
}
