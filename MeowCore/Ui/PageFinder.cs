using System;
using System.Collections.Generic;
using Godot;
using MelvorModLoader;   // GameAccess.FindNode

namespace Meowcore;

/// <summary>
/// Hands over one of the game's pages (or other views) of type <typeparamref name="T"/> when the game builds it:
/// the scene tree's NodeAdded says so, and <c>found</c> runs once the page is ready. Nothing is polled.
/// Call <see cref="Search"/> when a character opens, for a page that was already there.
/// </summary>
public sealed class PageFinder<T> : IPageFinder where T : Node
{
    readonly Action<T> _found;
    readonly Func<T, bool>? _accept;

    /// <param name="found">Runs with the page once it is ready.</param>
    /// <param name="accept">Only pages it says yes to (null: all), for a view the game uses on more than one page.</param>
    public PageFinder(Action<T> found, Func<T, bool>? accept = null)
    {
        _found = found;
        _accept = accept;
        PageFinders.Add(this);
    }

    /// <summary>One search of the scene, for a page that is already built.</summary>
    public void Search()
    {
        if (_accept == null)
        {
            if (GameAccess.FindNode<T>(Ui.Tree.Root) is { } page) Hand(page);
            return;
        }
        foreach (T page in All(Ui.Tree.Root)) Hand(page);
    }

    void IPageFinder.Offer(Node node) { if (node is T page) Hand(page); }

    static IEnumerable<T> All(Node node)
    {
        if (node is T page) yield return page;
        foreach (Node child in node.GetChildren())
            foreach (T p in All(child)) yield return p;
    }

    void Hand(T page)
    {
        if (page.IsNodeReady()) { Give(page); return; }
        void Ready() { page.Ready -= Ready; if (GodotObject.IsInstanceValid(page)) Give(page); }
        page.Ready += Ready;
    }

    void Give(T page)
    {
        if (_accept == null || _accept(page)) _found(page);
    }

    /// <summary>The node sits somewhere inside a <typeparamref name="TPage"/> (for <c>accept</c>).</summary>
    public static bool Inside<TPage>(Node node) where TPage : Node
    {
        for (Node? n = node.GetParent(); n != null; n = n.GetParent())
            if (n is TPage) return true;
        return false;
    }
}

/// <summary>A <see cref="PageFinder{T}"/> of any type.</summary>
public interface IPageFinder
{
    /// <summary>Hands the node over if it is of the finder's type.</summary>
    internal void Offer(Node node);
}

/// <summary>All page finders, behind one NodeAdded handler: the game adds thousands of nodes when a page opens, and
/// every handler of its own would be called for each of them.</summary>
public static class PageFinders
{
    static readonly List<IPageFinder> s_all = new();

    internal static void Add(IPageFinder finder)
    {
        s_all.Add(finder);
        if (s_all.Count == 1) Ui.Tree.NodeAdded += n => Offer(n, s_all);
    }

    /// <summary>One search of the scene for several finders together (every node of their types, not just the first).</summary>
    public static void Search(params IPageFinder[] finders)
    {
        var left = new Stack<Node>();
        left.Push(Ui.Tree.Root);
        while (left.TryPop(out Node? node))
        {
            foreach (Node child in node.GetChildren()) left.Push(child);
            Offer(node, finders);
        }
    }

    static void Offer(Node node, IReadOnlyList<IPageFinder> finders)
    {
        for (int i = 0; i < finders.Count; i++)
        {
            try { finders[i].Offer(node); }   // one that fails doesn't stop the others
            catch (Exception ex) { MeowcoreApi.Log($"A page could not be handed over: {ex.Message}"); }
        }
    }
}
