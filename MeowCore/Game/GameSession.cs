using System;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.GameMenus;   // GameView
using Godot;
using MelvorModLoader;

namespace Meowcore;

/// <summary>
/// Which character is open. MeowCore tells every mod when a character opens or closes. Nothing is polled: it
/// looks again only after the game's own signals (the app switching state between main menu and game, the game
/// screen being added or removed, a save finishing loading).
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

    static volatile bool s_changed = true;   // look again (the first frame: whatever is already open)
    static bool s_hooked;
    static Main? s_main;
    static Game? s_waiting;                  // a game whose save is still loading: its SaveLoaded is hooked

    // Called by MeowCore once: hook the game's signals.
    internal static void Hook()
    {
        if (s_hooked) return;
        s_hooked = true;
        SceneTree tree = Ui.Tree;
        tree.NodeAdded += n =>
        {
            if (n is GameView) s_changed = true;
            else if (n is Main main) HookMain(main);
        };
        tree.NodeRemoved += n => { if (n is GameView) s_changed = true; };
        if (GameAccess.FindNode<Main>(tree.Root) is { } existing) HookMain(existing);
    }

    static void HookMain(Main main)
    {
        if (ReferenceEquals(main, s_main)) return;
        s_main = main;
        main.StateChanged += (_, _) => s_changed = true;   // main menu <-> game, or a character switch
        s_changed = true;
    }

    static void SaveLoadedHandler(object? sender, EventArgs e) => s_changed = true;

    // Called by MeowCore every frame (a flag check unless a signal came). Returns true when the open character changed.
    internal static bool Update()
    {
        if (!s_changed) return false;
        s_changed = false;
        Game? now = GameAccess.CurrentGame;
        if (now != null && !now.IsSaveLoaded && !ReferenceEquals(now, s_waiting))
        {
            if (s_waiting != null) s_waiting.SaveLoaded -= SaveLoadedHandler;
            s_waiting = now;
            now.SaveLoaded += SaveLoadedHandler;   // look again once it has loaded
        }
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
