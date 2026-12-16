using System;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Entities.CharacterStatistics;   // the per-tick event
using GamesByMalcs.Melvor2.GameMenus;   // GameView
using GamesByMalcs.Melvor2.OfflineProgress;   // OfflineView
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
    static bool s_unseen;                    // the character changed outside a frame (offline start): MeowCore not told yet
    static OfflineView? s_offlineView;
    static CharacterStatisticsComponent? s_ticks;
    static volatile bool s_offline;

    /// <summary>True while the game catches up offline time ("Loading Offline Progress..."), from just before its
    /// first tick to just after its last. The game then runs on a thread of its own, game events you subscribed to
    /// are raised there, and ctx.Frame stops. See <see cref="OfflineTick"/>.</summary>
    public static bool Offline => s_offline;

    /// <summary>The offline catch-up is about to start (main thread, before its first tick). The character is already
    /// opened.</summary>
    public static event Action<Game>? OfflineStarted;

    /// <summary>
    /// Raised once per game tick during the offline catch-up, on the game's own thread, between the game's own
    /// steps. The place to act on what your game-event handlers noted, with the game's own methods, the same as
    /// ctx.Frame does online. No user-interface calls here (Recent Events entries are held until it ends). A
    /// handler that throws is removed.
    /// <code>
    /// GameSession.OfflineTick += game => { if (_due) { _due = false; DoTheWork(); } };
    /// </code>
    /// </summary>
    public static event Action<Game>? OfflineTick;

    /// <summary>The offline catch-up ended (main thread); frames run again.</summary>
    public static event Action<Game>? OfflineEnded;

    // Called by MeowCore once: hook the game's signals.
    internal static void Hook()
    {
        if (s_hooked) return;
        s_hooked = true;
        SceneTree tree = Ui.Tree;
        MainThread.Init();
        tree.NodeAdded += n =>
        {
            if (n is GameView) s_changed = true;
            else if (n is Main main) HookMain(main);
            else if (n is OfflineView view) HookOffline(view);
        };
        tree.NodeRemoved += n => { if (n is GameView) s_changed = true; };
        if (GameAccess.FindNode<Main>(tree.Root) is { } existing) HookMain(existing);
        if (GameAccess.FindNode<OfflineView>(tree.Root) is { } offline) HookOffline(offline);
    }

    // The game shows its "Loading Offline Progress" screen on the main thread just before it pauses and starts
    // ticking on its own thread, and hides it once that is done. A character whose save just loaded is opened
    // here (mods are told and watch the game's events), so the mods can work during the catch-up.
    static void HookOffline(OfflineView view)
    {
        if (ReferenceEquals(view, s_offlineView)) return;
        s_offlineView = view;
        view.VisibilityChanged += () =>
        {
            if (!GodotObject.IsInstanceValid(view) || view.Visible == s_offline) return;
            if (view.Visible) OfflineStarting();
            else OfflineDone();
        };
    }

    static void OfflineStarting()
    {
        s_changed = true;
        if (Look()) s_unseen = true;   // MeowCore's next frame does the rest of its upkeep
        if (Current is not Game game) return;
        Raise(OfflineStarted, game, "offline starting");
        try
        {
            s_ticks = game.CharacterStatistics.Statistics;
            s_ticks.Ticked += TickedHandler;
            GameBank.OfflineStarting();
        }
        catch (Exception ex) { MeowcoreApi.Log($"Could not follow the offline catch-up: {ex.GetBaseException().Message}"); s_ticks = null; }
        s_offline = true;
    }

    static void OfflineDone()
    {
        s_offline = false;
        if (s_ticks != null) s_ticks.Ticked -= TickedHandler;
        s_ticks = null;
        GameBank.OfflineDone();
        if (Current is Game game) Raise(OfflineEnded, game, "offline ended");
    }

    static void TickedHandler(object? sender, TickedEventArgs e)
    {
        if (!s_offline || Current is not Game game) return;
        GameBank.OfflineTicked();
        if (OfflineTick is not { } handlers) return;
        foreach (Action<Game> h in handlers.GetInvocationList())
        {
            try { h(game); }
            catch (Exception ex)
            {
                OfflineTick -= h;   // once, not every tick
                MeowcoreApi.Log($"An offline handler failed and was removed: {ex.GetBaseException().Message}");
            }
        }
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
        bool changed = Look();
        if (!s_unseen) return changed;
        s_unseen = false;
        return true;
    }

    static bool Look()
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
