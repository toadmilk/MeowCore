using System;

namespace Meowcore;

/// <summary>
/// Tells a start by a mod apart from a start by the player. A mod that starts a skill by itself wraps the call in
/// <see cref="Run"/>; a handler of the game's ActionStarted event (raised during that call) can then read <see cref="Active"/>.
/// </summary>
public static class AutoStart
{
    [ThreadStatic] static bool s_active;   // the game's offline thread has its own

    /// <summary>A mod is starting a skill right now, on this thread.</summary>
    public static bool Active => s_active;

    public static void Run(Action start)
    {
        bool before = s_active;
        s_active = true;
        try { start(); }
        finally { s_active = before; }
    }
}
