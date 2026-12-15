using System;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.RareEvents;       // IRareEventsEntity, ActiveRareBonusesEvent
using GamesByMalcs.Melvor2.Core;                        // ValueChangedEventArgs

namespace Meowcore;

/// <summary>
/// A skill's Aurora (the rare event with bonuses and charges), for "Use auroras" checkboxes. Its charges are only
/// used up by that skill's own actions, so one left on while you do something else costs nothing.
/// </summary>
public static class Auroras
{
    /// <summary>Runs <paramref name="changed"/> when the skill gets or loses an aurora (on the game's thread during the
    /// offline catch-up, so only set a flag there). Returns what undoes it.</summary>
    public static Action Watch(object? skill, Action changed)
    {
        if ((skill as IRareEventsEntity)?.RareEvents is not { } rare) return () => { };
        EventHandler<ValueChangedEventArgs<ActiveRareBonusesEvent>> handler = (_, _) => changed();
        rare.ActiveBonusesChanged += handler;
        return () => rare.ActiveBonusesChanged -= handler;
    }

    /// <summary>The same as the aurora's own buttons: on, a paused or new one is activated; off, it is paused.</summary>
    public static void Follow(object? skill, bool use, Action<string> log)
    {
        if ((skill as IRareEventsEntity)?.RareEvents?.ActiveBonuses is not { } aurora) return;
        try
        {
            if (use && !aurora.IsActivated && aurora.ChargesLeft > 0) aurora.Activate();
            else if (!use && aurora.IsActivated) aurora.Pause();
        }
        catch (Exception ex) { log($"Could not activate or pause the aurora: {ex.Message}"); }
    }
}
