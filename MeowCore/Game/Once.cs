using System.Collections.Generic;

namespace Meowcore;

/// <summary>
/// Remembers which problems were already reported, so a notice is sent once when a problem starts and again only
/// after it was resolved:
/// <code>
/// if (bankFull) { if (_once.First("full")) Notice(...); } else _once.Resolved("full");
/// </code>
/// </summary>
public sealed class Once
{
    readonly HashSet<object> _sent = new();

    /// <summary>True the first time a problem is seen (send the notice), false while it lasts.</summary>
    public bool First(object key) => _sent.Add(key);

    /// <summary>The problem is over: the next time it happens is reported again. True if it had been reported.</summary>
    public bool Resolved(object key) => _sent.Remove(key);

    /// <summary>Forget every problem (a new run, another character).</summary>
    public void Clear() => _sent.Clear();
}
