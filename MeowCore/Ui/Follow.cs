using System;
using System.Collections.Generic;
using Godot;

namespace Meowcore;

/// <summary>
/// Runs <c>changed</c> (once, at the end of the frame) whenever a watched control of the game's moves, changes size,
/// is shown or hidden, or redraws. For a mod's control that sits on top of a game page and has to stay lined up with
/// it, without checking every frame. Watching a control also watches its parents (one of them moving moves it too).
/// </summary>
public sealed class Follow
{
    readonly Action _changed;
    readonly List<(GodotObject node, Action undo)> _hooks = new();
    readonly HashSet<Control> _moving = new();   // watched for moving: two controls can share parents
    bool _queued;

    public Follow(Action changed) => _changed = changed;

    /// <param name="control">The game's control (null: nothing).</param>
    /// <param name="redraws">Also when it redraws (a label whose text changes without it changing size).</param>
    public void Watch(Control? control, bool redraws = false)
    {
        if (control == null) return;
        for (Control? c = control; c != null; c = c.GetParentControl())
        {
            if (!_moving.Add(c)) break;   // then its parents are watched too
            Control at = c;
            at.ItemRectChanged += Queue;
            _hooks.Add((at, () => at.ItemRectChanged -= Queue));
        }
        control.VisibilityChanged += Queue;
        _hooks.Add((control, () => control.VisibilityChanged -= Queue));
        if (redraws)
        {
            control.Draw += Queue;
            _hooks.Add((control, () => control.Draw -= Queue));
        }
        if (control is Container box)
        {
            box.SortChildren += Queue;   // its children were laid out again
            _hooks.Add((box, () => box.SortChildren -= Queue));
        }
        Queue();
    }

    /// <summary>Stop watching everything.</summary>
    public void Clear()
    {
        foreach (var (node, undo) in _hooks)
            if (GodotObject.IsInstanceValid(node)) undo();
        _hooks.Clear();
        _moving.Clear();
    }

    /// <summary>Run <c>changed</c> at the end of this frame (several changes in one frame run it once).</summary>
    public void Queue()
    {
        if (_queued) return;
        _queued = true;
        Callable.From(() => { _queued = false; _changed(); }).CallDeferred();
    }
}
