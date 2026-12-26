using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2.Components.Actions;            // ActionComponent
using GamesByMalcs.Melvor2.Components.CombatFood;         // FoodComponent
using GamesByMalcs.Melvor2.Components.CraftingAction;     // IActiveCraftingRecipe
using GamesByMalcs.Melvor2.Components.Experience;         // ExperienceComponent
using GamesByMalcs.Melvor2.Core;                          // ValueChangedEventArgs
using GamesByMalcs.Melvor2.Data;                          // INamespacedObject
using GamesByMalcs.Melvor2.Data.Items;                    // Item
using GamesByMalcs.Melvor2.Entities;                      // GameEntity
using GamesByMalcs.Melvor2.Entities.Agility;              // AgilityEntity, ActiveAgilityObstacle, ActiveAgilityCoursePath
using GamesByMalcs.Melvor2.Entities.Cooking;              // CookingEntity, CookingActionStats
using GamesByMalcs.Melvor2.Entities.Mining;               // MiningEntity, MiningActionComponent
using Meowcore;

namespace MeowRemind;

// Skilling items that start on, but only count while they help with what you're doing: cooking items while you can burn
// the food, items with a bonus for some recipes or rocks only (arrows, traps, essence, ...) while you make or mine those,
// agility items while a failed obstacle could kill you, and cheat sheets while you can fail an obstacle of their technique.
public partial class MeowRemind
{
    AgilityEntity? _agility;
    CookingEntity? _cooking;
    readonly Dictionary<Item, ActionComponent> _usedIn = new(ReferenceEqualityComparer.Instance);   // toolbelt items of crafting skills and Mining

    void WatchSkilling(GameEntity entity)
    {
        if (entity is MiningEntity mining) WatchChange(mining.Action, "CurrentRockChanged");
        if (entity is CookingEntity cooking) { _cooking = cooking; WatchLevel(cooking.Experience); }
        if (entity is AgilityEntity agility)
        {
            _agility = agility;
            WatchLevel(agility.Experience);
            EventHandler<ValueChangedEventArgs<ActiveAgilityCoursePath>> path = (_, _) => Changed();
            agility.Action.CurrentPathChanged += path;
            _unhook.Add(() => agility.Action.CurrentPathChanged -= path);
        }
    }

    // a level up can make cooking or an obstacle certain
    void WatchLevel(ExperienceComponent experience)
    {
        EventHandler<ValueChangedEventArgs<int>> level = (_, _) => Changed();
        experience.LevelChanged += level;
        _unhook.Add(() => experience.LevelChanged -= level);
    }

    // Another recipe picked while crafting raises no started event. The event's type differs per skill, so it is found by name.
    void WatchChange(ActionComponent action, string name)
    {
        if (action.GetType().GetEvent(name) is not { EventHandlerType: { } type } changed) return;
        Delegate handler = Delegate.CreateDelegate(type, this, ((EventHandler<EventArgs>)RecipeChanged).Method);
        changed.AddEventHandler(action, handler);
        _unhook.Add(() => changed.RemoveEventHandler(action, handler));
    }

    void RecipeChanged(object? sender, EventArgs e) => _check = true;

    // ---- which items these are ----
    static bool IsAgilityPotion(string id) => IsPotion(id, "AgilityPotion");
    static bool IsCookingAid(Item item) => ToolbeltLists.Bonus(item, "FlatProficiency") > 0 || ToolbeltLists.Bonus(item, "FlatDifficulty") < 0;

    static bool IsCheatSheet(Item item) => ToolbeltLists.Bonus(item, "FlatObstacleDifficulty") < 0;

    static bool IsSkillingAid(Item item)
    {
        string id = Ids.Local(item.Id);
        return id == "JointPadding" || IsAgilityPotion(id) || IsCookingAid(item) || IsCheatSheet(item) || id == "GlidingSol";
    }

    // An item of a crafting skill or Mining with a bonus for some recipes only.
    bool IsRecipeAid(Item item) => _usedIn.ContainsKey(item) && IsLimited(item);

    // These are only wanted for the one bonus the A potions don't have (the other is weaker than theirs).
    static readonly Dictionary<string, string> OnlyFor = new() { ["MiningPotionP2B"] = "Essence", ["RunecraftingPotionP2B"] = "RunecraftingSecondaryRunes" };

    // ---- whether they help now ----
    bool HelpsSkilling(Item item)
    {
        string id = Ids.Local(item.Id);
        if (id == "JointPadding") return HpAtRisk(0) && !HpAtRisk(ToolbeltLists.Bonus(item, "PercentDamageTaken"));
        if (id == "GlidingSol")   // only its Arenas bonus counts
            return _agility is { Action: { IsStarted: true, CurrentPath: { } path } } && path.Course.Course.Location is { } at && Ids.Local(at.Id) == "Arenas";
        // less damage: only while an obstacle could hit below auto eat; another try at a failed obstacle: while any can fail
        if (IsAgilityPotion(id)) return HpAtRisk(0) || (ToolbeltLists.Bonus(item, "RepeatFailedObstacleChance") > 0 && CanFail());
        if (IsCheatSheet(item)) return EasesPath(item);
        if (IsCookingAid(item))
            return Creating(_cooking?.Action) is { Stats: CookingActionStats stats } recipe && stats.SuccessChance.Value < 1 && FitsRecipe(item, recipe.Recipe, cooking: true);
        return !IsRecipeAid(item) || FitsRecipe(item, Doing(_usedIn[item]));
    }

    static IActiveCraftingRecipe? Creating(ActionComponent? action) =>
        action is { IsStarted: true } ? Hidden.Get(action, "CreatingRecipe") as IActiveCraftingRecipe : null;

    // The recipe being made, or the one of the rock being mined.
    static object? Doing(ActionComponent action) =>
        action is MiningActionComponent mining ? (mining.IsStarted ? mining.CurrentRock?.Recipe : null) : Creating(action)?.Recipe;

    // One of the item's limited bonuses is for this recipe (arrows, traps, ...). Cooking: one that lowers the chance to
    // burn it, also if it is for every recipe.
    static bool FitsRecipe(Item item, object? recipe, bool cooking = false)
    {
        if (recipe == null || Tool(item)?.Bonuses is not { } bonuses) return false;
        object? category = Hidden.Get(recipe, "Category"), sub = Hidden.Get(recipe, "Subcategory");
        if (OnlyFor.TryGetValue(Ids.Local(item.Id), out string? only))
            return new[] { category, sub }.OfType<INamespacedObject>().Any(c => Ids.Local(c.Id) == only);
        return bonuses.Component.Any(b =>
        {
            if (b.LocalContext is not { } context) return false;
            if (cooking && b.Stat?.Name is not ("FlatProficiency" or "FlatDifficulty")) return false;
            object? onlyCategory = Hidden.Get(context, "Category"), onlySub = Hidden.Get(context, "Subcategory");
            if (onlyCategory == null && onlySub == null) return cooking;
            return (onlyCategory == null || ReferenceEquals(onlyCategory, category)) && (onlySub == null || ReferenceEquals(onlySub, sub));
        });
    }

    // Whether an obstacle you can still fail on your path could hit for more than the HP auto eat keeps you above, with
    // this much added to the damage you take (-0.01: 1% less). No auto eat or no food: any damage.
    bool HpAtRisk(double extra)
    {
        if (_agility is not { Action: { IsStarted: true, CurrentPath: { } path } action } agility) return false;
        FoodComponent food = agility.Food;
        double safe = Chosen(food.SelectedFood?.Item) && food.Stats is { } stats ? Math.Round(stats.AutoEatThreshold.Value * action.Health.Max) : 0;
        return path.Obstacles.Any(o => !o.ShortcutCreated && o.Obstacle.Damage > 0 && o.GetSuccessChance() < 1 && MaxDamage(o, extra) > safe);
    }

    // Whether an obstacle on your path can still be failed.
    bool CanFail() =>
        _agility is { Action: { IsStarted: true, CurrentPath: { } path } } && path.Obstacles.Any(o => o.GetSuccessChance() < 1);

    // Whether your path has an obstacle of the cheat sheet's technique that you can still fail (traps don't use techniques).
    bool EasesPath(Item item)
    {
        if (_agility is not { Action: { IsStarted: true, CurrentPath: { } path } }) return false;
        return Tool(item)?.Bonuses?.Component.Any(b => b.Stat?.Name == "FlatObstacleDifficulty" && b.LocalContext is { } context
            && path.Obstacles.Any(o => !o.Obstacle.IsTrap && o.GetSuccessChance() < 1
                && (Hidden.Get(context, "Technique") is not { } only || ReferenceEquals(only, o.Obstacle.Technique)))) == true;
    }

    // as the game works it out (AgilityActionStats.GetDamage)
    static double MaxDamage(ActiveAgilityObstacle obstacle, double extra) =>
        Math.Max(1, Math.Floor(obstacle.Obstacle.Damage * (1 + obstacle.Stats.PercentDamageTaken.Total.Value + extra)));
}
