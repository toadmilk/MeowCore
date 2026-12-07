using System;
using System.Collections.Concurrent;

namespace Meowcore;

/// <summary>
/// Runs work on the game's main thread. The game can raise its events (bank changes, for example) on a background
/// thread, where touching the UI or the game is unsafe; <see cref="Post"/> from there and MeowCore runs the action
/// at its next frame.
/// <code>
/// someGameEvent += (_, e) => MainThread.Post(() => Handle(e));
/// </code>
/// Actions run in the order posted. One that throws is logged and the rest still run.
/// </summary>
public static class MainThread
{
    static readonly ConcurrentQueue<Action> s_queue = new();

    /// <summary>Run <paramref name="action"/> at MeowCore's next frame, on the main thread. Safe from any thread.</summary>
    public static void Post(Action action) => s_queue.Enqueue(action);

    // Called by MeowCore every frame. Cheap when nothing is waiting.
    internal static void Drain()
    {
        if (s_queue.IsEmpty) return;
        int budget = s_queue.Count;   // only what was waiting at the start; posts made now run next frame
        while (budget-- > 0 && s_queue.TryDequeue(out Action? a))
        {
            try { a(); }
            catch (Exception ex) { MeowcoreApi.Log($"A queued action failed: {ex.GetBaseException().Message}"); }
        }
    }

    // A character closed: what was queued for it no longer applies.
    internal static void Clear()
    {
        while (s_queue.TryDequeue(out _)) { }
    }
}
