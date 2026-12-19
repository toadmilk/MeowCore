using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2.Components.Actions;      // ActionStoppedEventArgs
using GamesByMalcs.Melvor2.Components.Characters;   // RelativeCharacter, SelectedStanceChangedEventArgs
using GamesByMalcs.Melvor2.Components.CombatAreas;  // ActiveCombatArea
using GamesByMalcs.Melvor2.Components.Equipment;    // EquipmentComponent, WeaponCapability
using GamesByMalcs.Melvor2.Components.Prayers;      // PrayerSelectedEventArgs
using GamesByMalcs.Melvor2.Core;                    // ValueChangedEventArgs
using GamesByMalcs.Melvor2.Data.Items;              // Item
using GamesByMalcs.Melvor2.Entities.Combat;         // CombatEntity, Enemy, EnemyEventArgs
using Meowcore;

namespace MeowRemind;

// Combat: items for one attack style only count while your weapon is of that style. Items that only help against some
// enemies, in dark areas, on a Slayer task, with a prayer or in one stance only count while they do (HelpsNow).
public partial class MeowRemind
{
    static readonly string[] Styles = { "Melee", "Ranged", "Magic" };

    CombatEntity? _combat;
    volatile Enemy? _enemy;   // the one you fight, kept while the next one spawns; null: not fighting

    // "Ranged": from the weapon you hold (none: the game's unarmed one). Null: not combat, or can't be read.
    static string? StyleNow(Skill skill)
    {
        try { return skill.Entity is CombatEntity combat ? StyleNow(combat) : null; }
        catch { return null; }
    }

    // all of a weapon's stances are of one style
    static string? StyleNow(CombatEntity combat) =>
        (combat.Equipment.CurrentWeapon?.Weapon ?? combat.Equipment.DefaultWeapon?.Weapon)?.Type.Stances.FirstOrDefault()?.CombatStyle is { } style
            ? Ids.Local(style.Id) : null;

    // How an item starts out.
    bool StartsOn(Item item)
    {
        // only food with bonuses for the skill (sushi: Thieving, soup: Agility) starts on; basic food starts off
        if (Meal(item) is { Bonuses: null }) return false;
        if (!_starts.TryGetValue(item, out bool on))
            _starts[item] = on = FitsStyle(Ids.Local(item.Id)) != null || IsSkillingAid(item) || IsRecipeAid(item) || !IsSituational(item);
        return on;
    }

    readonly Dictionary<Item, bool> _starts = new(ReferenceEqualityComparer.Instance);   // worked out once per item

    // The one attack style an item is for, or null.
    static string? FitsStyle(string id) =>
        id is "GoldQuiver" or "SeaGriffinFeather" ? "Ranged" : Styles.FirstOrDefault(s => id == s + "AccuracyCharm" || IsPotion(id, s + "Potion"));

    // Whether the item does something for what you're doing now (true for the ones that always do).
    bool HelpsNow(Item item) => HelpsFight(item) && HelpsSkilling(item);

    bool HelpsFight(Item item)
    {
        if (_combat is not { } combat) return true;
        string id = Ids.Local(item.Id);
        if (FitsStyle(id) is { } fits && StyleNow(combat) is { } style && fits != style) return false;   // for another weapon
        if (id == "SlayerChallengeContract" || IsPotion(id, "SlayerPotion")) return _enemy is { } task && combat.SlayerTasks?.HasTaskForEnemy(task) == true;
        if (IsPotion(id, "PrayerPotion")) return combat.Prayer.IsAnyPrayerActive();
        if (IsPotion(id, "SlowPotion")) return _enemy != null;   // slows any enemy
        if (IsPotion(id, "ResiliencePotion")) return _enemy is { } foe && Inflicts(foe, id == "SuperResiliencePotionP2B" ? ResistedToo : Resisted);
        if (IsPotion(id, "WardBreakerPotion")) return _enemy is { BaseWard: > 0 };
        if (id.EndsWith("EvasionCharm", StringComparison.Ordinal)) return _enemy?.AvailableStyles.Any(s => id == Ids.Local(s.Id) + "EvasionCharm") == true;
        if (id == "FirefliesinaJarCombat" || id.EndsWith("LanternLit", StringComparison.Ordinal)) return _enemy != null && combat.Areas.CurrentArea is { Darkness: > 0 };
        if (id == "SeaGriffinFeather") return combat.Player.Stats.AttackStance.Value is { } stance && Ids.Local(stance.Id) == "Powerful";
        return true;
    }

    static readonly string[] Resisted = { "Sting", "Poison", "Bleed" }, ResistedToo = { "Sting", "Poison", "Bleed", "Stun", "Sleep" };

    // Whether one of the enemy's attacks or passives can give you one of these effects.
    static bool Inflicts(Enemy enemy, string[] effects)
    {
        bool Is(RelativeCharacter to, string? id) => to == RelativeCharacter.Target && id != null && effects.Contains(Ids.Local(id));
        return enemy.Attacks.Any(a => a.Attack.PreHitEffects.Concat(a.Attack.OnHitEffects).Any(e => Is(e.AppliesTo, e.Effect?.Data?.Id)))
            || enemy.Passives.Any(p => p.Modifiers?.CombatEffect.Any(m => Is(m.Modifier.AppliesTo, m.Modifier.Effect?.Data?.Id)) == true);
    }

    void WatchCombat(CombatEntity combat)
    {
        _combat = combat;
        _unhook.Add(() => { _combat = null; _enemy = null; });

        void Look(Enemy? enemy)
        {
            if (enemy == null || ReferenceEquals(enemy, _enemy)) return;   // null: between two enemies
            _enemy = enemy;
            _check = true;
        }
        Try("watch your enemy", () =>
        {
            EventHandler<ValueChangedEventArgs<Enemy>> next = Safe<ValueChangedEventArgs<Enemy>>("see the enemy", (_, e) => Look(e.NewValue));
            EventHandler<EnemyEventArgs> task = (_, _) => Changed();
            EventHandler<ActionStoppedEventArgs> stopped = Safe<ActionStoppedEventArgs>("see combat stop", (_, e) => { if (ReferenceEquals(e.Action, combat.Action)) _enemy = null; });
            combat.Enemy.EnemyChanged += next;
            if (combat.SlayerTasks is { } tasks)
            {
                tasks.EnemyTaskAdded += task;
                tasks.EnemyTaskRemoved += task;
                _unhook.Add(() => { tasks.EnemyTaskAdded -= task; tasks.EnemyTaskRemoved -= task; });
            }
            if (_game?.ActionManager is { } actions)
            {
                actions.ActionStopped += stopped;
                _unhook.Add(() => actions.ActionStopped -= stopped);
            }
            _unhook.Add(() => combat.Enemy.EnemyChanged -= next);
            if (combat.Action.IsStarted) Look(combat.Enemy.Enemy);
        });
        Try("watch your prayers", () =>
        {
            EventHandler<PrayerSelectedEventArgs> changed = (_, _) => Changed();
            combat.Prayer.PrayerActivated += changed;
            combat.Prayer.PrayerDeactivated += changed;
            _unhook.Add(() => { combat.Prayer.PrayerActivated -= changed; combat.Prayer.PrayerDeactivated -= changed; });
        });
        Try("watch your stance and area", () =>
        {
            EventHandler<SelectedStanceChangedEventArgs> stance = (_, _) => Changed();
            EventHandler<ValueChangedEventArgs<ActiveCombatArea>> area = (_, _) => Changed();
            combat.Player.SelectedStanceChanged += stance;
            combat.Areas.CurrentAreaChanged += area;
            _unhook.Add(() => { combat.Player.SelectedStanceChanged -= stance; combat.Areas.CurrentAreaChanged -= area; });
        });
    }
}
