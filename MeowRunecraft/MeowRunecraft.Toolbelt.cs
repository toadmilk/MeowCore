using System.Linq;
using GamesByMalcs.Melvor2.Data.Items;   // Item
using Meowcore;

namespace MeowRunecraft;

/// <summary>
/// Meow Runecraft's toolbelt panel: keeps runecrafting's Potion slot and Utility slots filled by a priority you set
/// (Meow Core's ToolbeltLists, shared with Meow Farm and Meow Ranch), and the Tool slot with Meteorite Runegrafters
/// (they are used up as you craft). Items go in with the toolbelt's own equip button (ToolbeltEquippingComponent.EquipItem).
/// </summary>
public partial class MeowRunecraft
{
    static readonly ToolbeltLists.ListDef RcPotions = new("Potions", "Potion",
        new ToolbeltLists.Sort[]
        {
            new(ToolbeltLists.Custom, "Custom order", null),
            new("runes", "Most runes", "FlatProductQuantity"),
        },
        i => ToolbeltLists.Bonus(i, "FlatProductQuantity"));   // most extra runes first

    static readonly ToolbeltLists.ListDef RcUtility = new("Utility", "UtilityItem",
        new ToolbeltLists.Sort[]
        {
            new(ToolbeltLists.Custom, "Custom order", null),
            new("doubling", "Doubling", "DoublingChance"),
            new("xp", "XP", "PercentXPGained"),
            new("interval", "Interval", "PercentInterval", Lower: true),   // most negative = fastest crafts
        },
        i => ToolbeltLists.Bonus(i, "DoublingChance"));

    const string RunegrafterId = "MeteoriteRunegrafter";
    const string ToolSlot = "RunecraftingTool";

    ToolbeltLists? _toolbelt;
    ToolbeltLists Toolbelt => _toolbelt ??= new ToolbeltLists(RcPotions, RcUtility, () => _game, () => _rc,
        () => _settings.Toolbelt, _ctx.Log);
    Item? _runegrafter;

    void ToolbeltOpened()
    {
        bool fresh = _settings.Toolbelt.Defaults < 2;
        Toolbelt.Opened();
        if (fresh)   // start on Most runes and Doubling, both lists on
        {
            _settings.Toolbelt.PotionPriority = "runes";
            _settings.Toolbelt.UtilityPriority = "doubling";
            _settings.Toolbelt.PotionsEnabled = _settings.Toolbelt.UtilityEnabled = true;
            _settings.Toolbelt.Defaults = 2;
        }
        _runegrafter = _game?.Data.GetDataRegistryOutput<Item>().GetAllObjects().FirstOrDefault(i => Ids.Local(i.Id) == RunegrafterId);
    }

    // The potion and utility slots from their lists, and the Tool slot topped up with Runegrafters.
    void FillToolbelt()
    {
        if (_rc == null) return;
        foreach (Item item in Toolbelt.Needed()) GameBank.Lock(item);   // so Meow Sell (if installed) leaves them
        Toolbelt.Equip();
        if (_settings.Runegrafter && _runegrafter != null)
        {
            try { ToolbeltLists.EquipFirst(_rc, ToolSlot, new[] { _runegrafter }, all: true); }
            catch (System.Exception ex) { _ctx.Log($"Could not equip a Meteorite Runegrafter: {ex.Message}"); }
        }
    }
}
