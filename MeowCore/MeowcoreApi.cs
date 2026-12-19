using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using MelvorModLoader;

namespace Meowcore;

/// <summary>
/// What feature mods use to plug into Meowcore. Call it from your mod's OnLoad (any order: registrations made
/// before Meowcore has started are kept and shown once it has).
/// <code>
/// MeowcoreApi.RegisterFeature("meowopen", "Meow Open", "Automatically open chests.",
///     icon: () => someItem?.Icon, open: ShowMyWindow, status: () => enabled ? "On" : "Off");
/// </code>
/// </summary>
public static class MeowcoreApi
{
    /// <summary>A feature listed in the Meowcore menu.</summary>
    public sealed record Feature(string Id, string Title, string Hint, Func<Texture2D?>? Icon, Action Open, Func<string>? Status, Func<bool>? Enabled = null);

    static readonly List<Feature> s_features = new();
    static readonly List<IWin> s_windows = new();
    static readonly List<string> s_sources = new();
    static readonly List<string> s_earlyLog = new();
    static MeowcoreMod? s_mod;

    /// <summary>Raised (main thread) when a feature registers, so the menu can refresh.</summary>
    public static event Action? FeaturesChanged;

    public static IReadOnlyList<Feature> Features => s_features;

    /// <summary>
    /// Lists a feature in the Meowcore menu: an entry with <paramref name="icon"/> and <paramref name="title"/>
    /// that runs <paramref name="open"/>, the <paramref name="hint"/> under it, and <paramref name="status"/>
    /// (asked each time the menu opens). With <paramref name="enabled"/> the entry is green while the feature is
    /// on and grey while it is off (asked each time the menu opens). Registering the same id again replaces the entry.
    /// The title also names the feature's Recent Events entries in the event filter.
    /// </summary>
    public static void RegisterFeature(string id, string title, string hint, Func<Texture2D?>? icon, Action open,
                                       Func<string>? status = null, Func<bool>? enabled = null)
    {
        s_features.RemoveAll(f => f.Id == id);
        s_features.Add(new Feature(id, title, hint, icon, open, status, enabled));
        NoteEventSource(title);
        FeaturesChanged?.Invoke();
    }

    // ---- alerts ----
    static readonly HashSet<string> s_alerts = new();

    /// <summary>Puts a red mark on the Meow Core button in the top bar (while any feature has one) and on the feature's
    /// entry in the menu. <paramref name="id"/> is the one it registered with. Main thread only.</summary>
    public static void SetAlert(string id, bool on)
    {
        if (on ? s_alerts.Add(id) : s_alerts.Remove(id)) s_mod?.Upkeep();
    }

    internal static bool HasAlert(string id) => s_alerts.Contains(id);
    internal static bool AnyAlert => s_alerts.Count > 0;

    /// <summary>Meowcore's folder (mods\Meowcore): its settings live here.</summary>
    public static string Directory => Path.GetDirectoryName(typeof(MeowcoreApi).Assembly.Location) ?? ".";

    /// <summary>Writes "[Meowcore] message" to the loader log.</summary>
    public static void Log(string message)
    {
        if (s_mod != null) s_mod.Log(message);
        else lock (s_earlyLog) s_earlyLog.Add(message);
    }

    // ---- keys ----
    /// <summary>
    /// Gives a mod window a key: <paramref name="key"/> opens it with <paramref name="open"/>, and closes it again
    /// while a window titled <paramref name="title"/> is showing. Both loaders list it in their Mods menu (F1),
    /// where the player can change the key. Skipped if the game itself uses that key, or the loader has no Mods menu.
    /// </summary>
    public static void AddKey(ModContext ctx, string title, Action open, Key key)
    {
        foreach (StringName action in InputMap.GetActions())
        {
            if (key == Key.None) break;   // no key to start with: the player can pick one in the Mods menu
            if (action.ToString().StartsWith("ui_")) continue;   // Godot's built-in UI actions (F5 refreshes file dialogs), not game keys
            foreach (InputEvent ev in InputMap.ActionGetEvents(action))
                if (ev is InputEventKey k && (k.Keycode == key || k.PhysicalKeycode == key))
                {
                    ctx.Log($"{key} is the game's \"{action}\" key, so {title} has no key.");
                    return;
                }
        }
        void Toggle()
        {
            if (GameSession.Current == null) return;
            if (OpenWindows().Any(w => w.Title == title)) CloseAll();
            else open();
        }
        // looked up rather than called, so a loader that predates it still loads
        var add = typeof(ModContext).GetMethod("AddWindow", new[] { typeof(string), typeof(Action), typeof(Key) });
        if (add != null) add.Invoke(ctx, new object[] { title, (Action)Toggle, key });
        else ctx.Log($"This loader has no Mods menu, so {title} has no key.");
    }

    // ---- windows ----
    /// <summary>Opens the Meowcore menu (closing any open mod window).</summary>
    public static void ShowMenu() => s_mod?.ShowMenu();

    /// <summary>Closes the Meowcore menu only.</summary>
    public static void CloseMenu() => s_mod?.CloseMenu();

    /// <summary>Closes every window made by <see cref="Ui.MakeWindow"/> (each runs its onClosed).</summary>
    public static void CloseAll()
    {
        foreach (IWin w in OpenWindows().ToList()) w.Close();
    }

    /// <summary>True while any window made by <see cref="Ui.MakeWindow"/> is showing.</summary>
    public static bool AnyOpen => OpenWindows().Any();

    static IEnumerable<IWin> OpenWindows() => s_windows.Where(w => w.Valid && w.Visible);

    // Where the open MeowCore window is (middle of its top edge), if one is open.
    internal static Vector2? OpenAnchor() => OpenWindows().Select(w => w.Anchor).FirstOrDefault(a => a != null);

    internal static void Track(IWin w)
    {
        s_windows.RemoveAll(x => !x.Valid);
        s_windows.Add(w);
    }

    // ---- Recent Events sources (for the filter) ----
    internal static void NoteEventSource(string source)
    {
        if (!string.IsNullOrEmpty(source) && !s_sources.Contains(source)) s_sources.Add(source);
    }

    /// <summary>Every source that posted (or may post) to Recent Events through Meowcore.</summary>
    public static IReadOnlyList<string> EventSources => s_sources;

    // ---- start-up ----
    internal static void Started(MeowcoreMod mod)
    {
        s_mod = mod;
        lock (s_earlyLog)
        {
            foreach (string m in s_earlyLog) mod.Log(m);
            s_earlyLog.Clear();
        }
    }
}
