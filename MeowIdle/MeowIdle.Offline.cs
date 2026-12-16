using System;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Core.SleepDetection;   // SleepDetector, SleepWakeEventArgs
using GamesByMalcs.Melvor2.OfflineProgress;       // OfflineView, ProgressCounter
using MelvorModLoader;
using Meowcore;

namespace MeowIdle;

/// <summary>
/// Unlimited offline time (off by default): the game works out at most 24 hours of offline progress (plus your
/// upgrades) and drops the rest. The catch-up runs on a ProgressCounter: a length, and a cap the length is cut to.
/// As the catch-up starts, the counter's cap is lifted with its own SetMaxCap and the part that was cut is put back.
/// Nothing is stored in the save or added to your stats, and it is never longer than you were really away.
/// </summary>
public partial class MeowIdle
{
    SleepDetector? _sleep;
    double? _cutTo;   // the catch-up was cut to this many ms and how long the PC slept isn't known yet (see OnWake)

    void HookSleep()
    {
        if (GameAccess.FindNode<SleepDetector>(Ui.Tree.Root) is not { } sleep || ReferenceEquals(sleep, _sleep)) return;
        _sleep = sleep;
        sleep.Wake += OnWake;   // one for the whole run of the game, added after the game's own handler
    }

    // Main thread, just before the first offline tick.
    void OnOfflineStarted(Game game)
    {
        _cutTo = null;
        if (!_settings.UnlimitedOffline) return;
        try
        {
            if (OfflineCounter() is not { } counter) { _ctx.Log("Offline counter not found (game updated?): the normal limit applies."); return; }
            double length = counter.GetProgress().Item2;
            bool cut = length >= game.OfflineProgress.Component.MaxOfflineTime;
            counter.SetMaxCap(double.PositiveInfinity);   // also for time added while it runs (the PC sleeping again)
            if (!cut) return;
            // The app only switches to the game's state once the save's own catch-up has started: not there yet
            // means the character is loading, and the time away is counted from its save, as the game does.
            bool loading = !ReferenceEquals((GameAccess.FindNode<Main>(Ui.Tree.Root)?.State as IGameState)?.Game, game);
            if (loading) counter.SetMax(Math.Max(length, (DateTime.Now - game.LoadedSaveTimestamp).TotalMilliseconds));
            else _cutTo = length;
        }
        catch (Exception ex) { _ctx.Log($"Could not lift the offline limit: {ex.Message}"); }
    }

    // The PC woke up. The game's own handler ran first and started the catch-up: add what the limit cut off.
    void OnWake(object? sender, SleepWakeEventArgs e)
    {
        if (_cutTo is not { } cutTo) return;
        _cutTo = null;
        double missing = e.SleepTime * 1000 - cutTo;
        if (missing > 0) OfflineCounter()?.AddMax(missing);
    }

    static ProgressCounter? OfflineCounter() =>
        GameAccess.FindNode<OfflineView>(Ui.Tree.Root) is { } view ? Hidden.Get(view, "Counter") as ProgressCounter : null;
}
