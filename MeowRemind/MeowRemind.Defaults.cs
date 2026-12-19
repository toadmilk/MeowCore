using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2.Components.Toolbelt;   // ToolbeltCapability
using GamesByMalcs.Melvor2.Data.Items;            // Item
using Meowcore;

namespace MeowRemind;

// Items that start off because you wouldn't want them all the time: at least one of their bonuses only works for some
// of the skill's activities, like one agility technique (read from the game, so new items count too), or they are listed here. Everything else
// starts on. Combat items, and some for other skills, start on but only count while they help (MeowRemind.Combat.cs,
// MeowRemind.Skilling.cs).
public partial class MeowRemind
{
    static readonly HashSet<string> Situational = new()
    {
        "PoisonPod",                          // lowers disease protection
    };

    // Left out altogether: only for a quest. It has the game's Quests tag (the icons under "found in" and "used for"), no
    // bonuses, and is used up by one recipe or enemy only. (Lockpicks have the tag too, but work on every chest.)
    static bool IsQuestOnly(Item item)
    {
        try
        {
            return item.BankTags.Any(t => Ids.Local(t.BankTag.Id) == "Quests")
                && Tool(item) is { ConsumesOn: { Count: > 0 } uses } tool
                && (tool.Bonuses == null || tool.Bonuses.Global.Count + tool.Bonuses.Component.Count + tool.Bonuses.CombatEffect.Count == 0)
                && uses.All(u => OneThing.Any(n => Hidden.Get(u, n) != null));
        }
        catch { return false; }
    }

    static readonly string[] OneThing = { "Recipe", "Enemy", "Obstacle" };

    // what a bonus can be limited to: "only Ore", "only Smelting", "only Arenas", "only Climbing"
    static readonly string[] Limits = { "Category", "Subcategory", "Location", "Technique" };
    static readonly Dictionary<string, bool> s_limited = new();   // by item id

    static bool IsSituational(Item item) => Situational.Contains(Ids.Local(item.Id)) || IsLimited(item);

    static bool IsLimited(Item item)
    {
        if (s_limited.TryGetValue(item.Id, out bool known)) return known;
        bool limited = false;
        try
        {
            limited = Tool(item)?.Bonuses?.Component.Any(b => b.LocalContext is { } context && Limits.Any(l => Hidden.Get(context, l) != null)) == true;
        }
        catch { }
        return s_limited[item.Id] = limited;
    }

    // "MeleePotionP1A" and "SuperMeleePotionP1A" are both a "MeleePotion"
    static bool IsPotion(string id, string family) =>
        id.StartsWith(family, StringComparison.Ordinal) || id.StartsWith("Super" + family, StringComparison.Ordinal);
}
