using System;
using Godot;
using MelvorModLoader;   // GameAccess.FindNode

namespace Meowcore;

/// <summary>
/// Hands over one of the game's pages (or other views) of type <typeparamref name="T"/> when the game builds it:
/// the scene tree's NodeAdded says so, and <c>found</c> runs once the page is ready. Nothing is polled.
/// Call <see cref="Search"/> when a character opens, for a page that was already there.
/// </summary>
public sealed class PageFinder<T> where T : Node
{
    readonly Action<T> _found;

    public PageFinder(Action<T> found)
    {
        _found = found;
        Ui.Tree.NodeAdded += n => { if (n is T page) Hand(page); };
    }

    /// <summary>One search of the scene, for a page that is already built.</summary>
    public void Search()
    {
        if (GameAccess.FindNode<T>(Ui.Tree.Root) is { } page) Hand(page);
    }

    void Hand(T page)
    {
        if (page.IsNodeReady()) { _found(page); return; }
        void Ready() { page.Ready -= Ready; if (GodotObject.IsInstanceValid(page)) _found(page); }
        page.Ready += Ready;
    }
}
