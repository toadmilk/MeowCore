using Godot;
using MelvorModLoader;   // GameAccess.FindNode

namespace Meowcore;

/// <summary>
/// Finds one of the game's pages (or other views) of type <typeparamref name="T"/> without searching every frame:
/// the game builds a page when it is opened, and the scene tree's NodeAdded hands it over the moment it is added.
/// One search of the whole scene is made per character (in case the page was already there), after that only
/// NodeAdded. Call <see cref="Reset"/> when a character closes.
/// </summary>
public sealed class PageFinder<T> where T : Node
{
    T? _added;
    bool _searched;

    public PageFinder() => Ui.Tree.NodeAdded += n => { if (n is T page) _added = page; };

    /// <summary>A page that has just been added (and is ready), or the one search's result; otherwise null.</summary>
    public T? Next()
    {
        if (_added != null && GodotObject.IsInstanceValid(_added) && _added.IsInsideTree() && _added.IsNodeReady())
        {
            T page = _added;
            _added = null;
            return page;
        }
        if (_searched) return null;
        _searched = true;
        return GameAccess.FindNode<T>(Ui.Tree.Root);
    }

    /// <summary>Allows the one search again (a new character).</summary>
    public void Reset() => _searched = false;
}
