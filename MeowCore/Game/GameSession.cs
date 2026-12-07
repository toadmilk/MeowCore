using System;
using GamesByMalcs.Melvor2;
using MelvorModLoader;

namespace Meowcore;

/// <summary>
/// Which character is open. MeowCore checks twice a second and tells every mod when a character opens or closes,
/// so feature mods don't each poll for it.
/// <code>
/// GameSession.Opened += game => { load settings, set up };
/// GameSession.Closed += game => { save under that character, close windows, clean up };
/// </code>
/// On a switch from one character straight to another, <see cref="Closed"/> runs for the old one first.
/// Both run on the main thread. A mod that subscribes while a character is already open can check
/// <see cref="Current"/>. <see cref="GameBank"/> is attached before Opened and detached after Closed.
/// </summary>
public static class GameSession
{
    /// <summary>The open character's game (save loaded), or null on the main menu.</summary>
    public static Game? Current { get; private set; }

    /// <summary>A character was opened (its save is loaded).</summary>
    public static event Action<Game>? Opened;

    /// <summary>A character was closed (back to the main menu, or switching): the game that was open.</summary>
    public static event Action<Game>? Closed;

    // Called by MeowCore every 30 frames. Returns true when the open character changed.
    internal static bool Tick()
    {
        Game? now = GameAccess.CurrentGame;
        if (now is not { IsSaveLoaded: true }) now = null;
        if (ReferenceEquals(now, Current)) return false;

        if (Current is Game old)
        {
            Raise(Closed, old, "closed");
            GameBank.Detach();
            MainThread.Clear();
        }
        Current = now;
        if (now != null)
        {
            GameBank.Attach(now);
            Raise(Opened, now, "opened");
        }
        return true;
    }

    // each handler on its own, so one mod failing doesn't stop the others
    static void Raise(Action<Game>? handlers, Game game, string what)
    {
        if (handlers == null) return;
        foreach (Action<Game> h in handlers.GetInvocationList())
        {
            try { h(game); }
            catch (Exception ex) { MeowcoreApi.Log($"A 'character {what}' handler failed: {ex.GetBaseException().Message}"); }
        }
    }
}
