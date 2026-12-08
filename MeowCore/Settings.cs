using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Saves;   // SaveManager

namespace Meowcore;

/// <summary>
/// Settings kept per character in one JSON file, keyed by the save's ID: { "save ID": { ...T... }, ... }.
/// Each save also writes a "Character name" entry, used when a save has no entry of its own yet: older settings
/// (from before the ID was used) and copies made in the game's save menu (a copy gets a new ID).
/// <code>
/// var store = new CharacterSettings&lt;MySettings&gt;(ctx.Directory);   // mods\MyMod\settings.json
/// MySettings s = store.Load(game);  ...  store.Save(game, s);
/// </code>
/// A missing or broken file gives new T(). Saving keeps the other characters' entries.
/// </summary>
public sealed class CharacterSettings<T> where T : class, new()
{
    static readonly JsonSerializerOptions s_write = new() { WriteIndented = true };
    readonly string _file;

    public CharacterSettings(string directory, string fileName = "settings.json") => _file = Path.Combine(directory, fileName);

    public string FilePath => _file;

    public T Load(Game game)
    {
        Dictionary<string, T> all = ReadAll();
        if (SaveId() is { } id && all.TryGetValue(id, out T? mine) && mine != null) return mine;
        return all.TryGetValue(game.CharacterName, out T? named) && named != null ? named : new T();
    }

    public void Save(Game game, T value)
    {
        try
        {
            Dictionary<string, T> all = ReadAll();
            if (SaveId() is { } id) all[id] = value;
            all[game.CharacterName] = value;
            File.WriteAllText(_file, JsonSerializer.Serialize(all, s_write));
        }
        catch (Exception ex) { MeowcoreApi.Log($"Could not save {_file}: {ex.Message}"); }
    }

    static PropertyInfo? s_activeSaveId;

    // The open save's ID (SaveManager.ActiveSaveId, not public), or null if it can't be read.
    static string? SaveId()
    {
        try
        {
            if (!SaveManager.HasActiveSaveId) return null;
            s_activeSaveId ??= typeof(SaveManager).GetProperty("ActiveSaveId", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            return s_activeSaveId?.GetValue(null) is Guid g && g != Guid.Empty ? g.ToString() : null;
        }
        catch { return null; }
    }

    Dictionary<string, T> ReadAll()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, T>>(File.ReadAllText(_file)) ?? new(); }
        catch { return new(); }   // no file yet, or broken: defaults
    }
}

/// <summary>MeowCore's own settings, the same for every character: mods\Meowcore\settings.json.</summary>
public sealed class MeowcoreSettings
{
    // Global MeowCore options go here as properties. (The Recent Events filter is not one: it lives in the
    // game's own Event Filtering list and is saved with the character, see EventFilter.)

    static readonly JsonSerializerOptions s_write = new() { WriteIndented = true };
    static MeowcoreSettings? s_current;

    static string FilePath => Path.Combine(MeowcoreApi.Directory, "settings.json");

    public static MeowcoreSettings Current
    {
        get
        {
            if (s_current != null) return s_current;
            try { s_current = JsonSerializer.Deserialize<MeowcoreSettings>(File.ReadAllText(FilePath)); }
            catch { /* no file yet */ }
            return s_current ??= new MeowcoreSettings();
        }
    }

    public static void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, s_write)); }
        catch (Exception ex) { MeowcoreApi.Log($"Could not save MeowCore settings: {ex.Message}"); }
    }
}
