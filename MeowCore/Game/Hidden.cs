using System;
using System.Reflection;

namespace Meowcore;

/// <summary>Reads a property of the game's that isn't public (only reads, never sets).</summary>
public static class Hidden
{
    /// <summary>The property's value, looked up through the object's base classes (null: no such property).</summary>
    public static object? Get(object target, string name)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly;
        for (Type? t = target.GetType(); t != null; t = t.BaseType)
            if (t.GetProperty(name, flags) is { } prop)
                return prop.GetValue(target);
        return null;
    }
}
