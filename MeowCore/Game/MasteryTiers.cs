using System;
using System.Collections.Generic;
using GamesByMalcs.Melvor2.Components.MasteryGuild;   // MasteryGuildComponent, ActiveMasteryGuildTask

namespace Meowcore;

/// <summary>The Mastery Guild's unfinished tasks and how hard each is, for the "Mastery tasks" priority lists (easiest first).</summary>
public static class MasteryTiers
{
    static readonly string[] Names = { "Novice", "Easy", "Adept", "Intermediate", "Hard", "Expert" };

    public static int Of(ActiveMasteryGuildTask task)
    {
        int tier = Array.IndexOf(Names, task.Category != null ? Ids.Local(task.Category.Id) : "");
        return tier < 0 ? Names.Length : tier;   // a tier not known here: after the rest
    }

    /// <summary>Look at each unfinished task with its tier. A task the mod doesn't understand (it throws) is left out.</summary>
    public static void Each(MasteryGuildComponent? guild, Action<ActiveMasteryGuildTask, int> look)
    {
        if (guild == null) return;
        foreach (ActiveMasteryGuildTask task in guild.ActiveTasks.Values)
        {
            try { if (!task.IsComplete) look(task, Of(task)); }
            catch { }
        }
    }

    /// <summary>How much of a task's own goal is left (0 when it counts something else, like a statistic).</summary>
    public static double Left(ActiveMasteryGuildTask task) =>
        task.ActiveGoal is { } goal ? Math.Max(0, goal.MaxProgress - goal.CurrentProgress) : 0;

    /// <summary>Whether a task goes before another: a lower tier, then less left.</summary>
    public static bool Easier(int tier, double left, int thanTier, double thanLeft) =>
        tier < thanTier || (tier == thanTier && left < thanLeft);

    /// <summary>Note a task for <paramref name="key"/> if it is easier than the one noted so far.</summary>
    public static void Keep<TKey>(Dictionary<TKey, (int tier, double left)> best, TKey key, int tier, double left) where TKey : notnull
    {
        if (!best.TryGetValue(key, out var cur) || Easier(tier, left, cur.tier, cur.left)) best[key] = (tier, left);
    }
}
