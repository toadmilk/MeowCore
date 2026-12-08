namespace Meowcore;

/// <summary>The game's ids ("MelvorBase:Wine").</summary>
public static class Ids
{
    /// <summary>An id without its namespace: "MelvorBase:Wine" gives "Wine".</summary>
    public static string Local(string id) => id[(id.IndexOf(':') + 1)..];
}
