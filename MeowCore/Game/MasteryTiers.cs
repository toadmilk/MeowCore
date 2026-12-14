using System;
using GamesByMalcs.Melvor2.Components.MasteryGuild;   // ActiveMasteryGuildTask

namespace Meowcore;

/// <summary>How hard a Mastery Guild task is, for the "Mastery tasks" priority lists (easiest first).</summary>
public static class MasteryTiers
{
    static readonly string[] Names = { "Novice", "Easy", "Adept", "Intermediate", "Hard", "Expert" };

    public static int Of(ActiveMasteryGuildTask task)
    {
        int tier = Array.IndexOf(Names, task.Category != null ? Ids.Local(task.Category.Id) : "");
        return tier < 0 ? Names.Length : tier;   // a tier not known here: after the rest
    }
}
