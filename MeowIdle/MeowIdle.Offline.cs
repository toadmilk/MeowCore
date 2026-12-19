using System;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Core.SleepDetection;   // SleepDetector
using GamesByMalcs.Melvor2.OfflineProgress;       // OfflineView, ProgressCounter
using MelvorModLoader;
using Meowcore;

namespace MeowIdle;

// Unlimited offline time (off by default). Everything that needs the game's offline and sleep code is in OfflineLimit
// and only reached through TryOffline, so if a game update removes a part of it, only this option stops working.
public partial class MeowIdle
{
    void HookSleep() => TryOffline(() => OfflineLimit.HookSleep(TryOffline));

    // Main thread, just before the first offline tick.
    void OnOfflineStarted(Game game) => TryOffline(() => OfflineLimit.Started(game, _settings.UnlimitedOffline));

    void OnOfflineEnded() => TryOffline(() => OfflineLimit.Ended());

    // The work has to be a lambda: a part of the game that's gone then fails in here.
    void TryOffline(Action work)
    {
        try { work(); }
        catch (Exception ex) { _ctx.Log($"Unlimited offline time isn't working (game updated?), the normal limit applies: {ex.GetBaseException().Message}"); }
    }
}

/// <summary>
/// The game works out at most 24 hours of offline progress (plus your upgrades) and drops the rest. The catch-up runs
/// on a ProgressCounter: a length, and a cap the length is cut to. As the catch-up starts, the counter's cap is lifted
/// with its own SetMaxCap and the part that was cut is put back. Nothing is stored in the save or added to your stats,
/// and it is never longer than you were really away.
/// </summary>
static class OfflineLimit
{
    static SleepDetector? s_sleep;
    static double? s_cutTo;   // the catch-up was cut to this many ms and how long the PC slept isn't known yet (see Woke)

    /// <summary>Follows the PC waking up. <paramref name="guard"/> runs the work and catches what it throws.</summary>
    public static void HookSleep(Action<Action> guard)
    {
        if (GameAccess.FindNode<SleepDetector>(Ui.Tree.Root) is not { } sleep || ReferenceEquals(sleep, s_sleep)) return;
        s_sleep = sleep;
        sleep.Wake += (_, e) => guard(() => Woke(e.SleepTime));   // one for the whole run of the game, after the game's own handler
    }

    public static void Started(Game game, bool unlimited)
    {
        s_cutTo = null;
        if (!unlimited) return;
        ProgressCounter counter = Counter() ?? throw new InvalidOperationException("offline counter not found");
        double length = counter.GetProgress().Item2;
        bool cut = length >= game.OfflineProgress.Component.MaxOfflineTime;
        // The app only switches to the game's state once the save's own catch-up has started: not there yet
        // means the character is loading, and the time away is counted from its save, as the game does.
        bool loading = !ReferenceEquals((GameAccess.FindNode<Main>(Ui.Tree.Root)?.State as IGameState)?.Game, game);
        double away = (DateTime.Now - game.LoadedSaveTimestamp).TotalMilliseconds;
        counter.SetMaxCap(double.PositiveInfinity);   // also for time added while it runs (the PC sleeping again)
        if (!cut) return;
        if (loading) counter.SetMax(Math.Max(length, away));
        else s_cutTo = length;
    }

    public static void Ended() => s_cutTo = null;

    // The PC woke up. The game's own handler ran first and started the catch-up: add what the limit cut off.
    static void Woke(double seconds)
    {
        if (s_cutTo is not { } cutTo) return;
        s_cutTo = null;
        double missing = seconds * 1000 - cutTo;
        if (missing > 0) Counter()?.AddMax(missing);
    }

    static ProgressCounter? Counter() =>
        GameAccess.FindNode<OfflineView>(Ui.Tree.Root) is { } view ? Hidden.Get(view, "Counter") as ProgressCounter : null;
}
