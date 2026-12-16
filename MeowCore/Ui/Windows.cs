using System;
using Astrolabe.UI;
using Godot;

namespace Meowcore;

/// <summary>
/// A window made by <see cref="Ui.MakeWindow"/>: the Astrolabe kit's game-styled window.
/// The onClosed callback given to MakeWindow runs exactly once each time an open window closes, whoever closes
/// it (its Close button, <see cref="Close"/>, the Meowcore top-bar button).
/// </summary>
public interface IWin
{
    /// <summary>Where the window's content goes.</summary>
    VBoxContainer Body { get; }
    /// <summary>Extra title-bar buttons (left of Close).</summary>
    HBoxContainer Header { get; }
    bool Visible { get; }
    /// <summary>False once the window's nodes are gone.</summary>
    bool Valid { get; }
    void Open();
    void Close();
    /// <summary>Size the window to its content (call after changing what it shows).</summary>
    void Fit();
    /// <summary>Forget where it was dragged to and put it in the middle of the screen (now if it is open,
    /// else when it next opens).</summary>
    void Recenter();
    /// <summary>Where it is: the middle of its top edge, in screen pixels (null while closed).</summary>
    Vector2? Anchor { get; }
    /// <summary>Move it so the middle of its top edge is at <paramref name="anchor"/>, kept on screen.</summary>
    void PlaceAt(Vector2 anchor);
    /// <summary>An icon in the title bar, before the title (null takes it away).</summary>
    void SetIcon(Texture2D? icon);
    /// <summary>The title it was made with.</summary>
    string Title { get; }
}

abstract class WinBase : IWin
{
    readonly Action? _onClosed;
    bool _open;

    protected WinBase(Action? onClosed) { _onClosed = onClosed; }

    public string Title { get; protected init; } = "";

    // Set by MeowCore just before it switches windows (menu -> feature, feature -> Back -> menu): the next window
    // to open takes the place of the one closing, same top edge and same middle, so the menu and the feature
    // windows move together wherever the player drags them. Feature mods get this without doing anything.
    internal static Vector2? NextAnchor;

    public abstract VBoxContainer Body { get; }
    public abstract HBoxContainer Header { get; }
    public abstract bool Visible { get; }
    public abstract bool Valid { get; }
    public abstract void Fit();
    public abstract void Recenter();
    public abstract Vector2? Anchor { get; }
    public abstract void PlaceAt(Vector2 anchor);
    public abstract void SetIcon(Texture2D? icon);
    protected abstract void Show();
    protected abstract void Hide();
    protected abstract Control Root { get; }

    Action? _stopSettling;

    // The kit sizes a window a moment after it opens, and again when its content changes: place it again each time
    // it changes size (its Resized signal), until the player grabs it or it closes. No timers.
    protected void SettleWith(Action place)
    {
        StopSettling();
        Control root = Root;
        Action resized = () => { if (Valid && Visible) place(); };
        Control.GuiInputEventHandler input = e => { if (e is InputEventMouseButton { Pressed: true }) StopSettling(); };
        root.Resized += resized;
        root.GuiInput += input;
        _stopSettling = () =>
        {
            if (!GodotObject.IsInstanceValid(root)) return;
            root.Resized -= resized;
            root.GuiInput -= input;
        };
        Callable.From(() => { if (Valid && Visible) place(); }).CallDeferred();
    }

    void StopSettling()
    {
        _stopSettling?.Invoke();
        _stopSettling = null;
    }

    public void Open()
    {
        Vector2? anchor = NextAnchor;
        NextAnchor = null;
        _open = true;
        Show();
        Fit();
        if (anchor is Vector2 at) SettleWith(() => PlaceAt(at));   // once the window has its final size
    }

    public void Close()
    {
        Hide();
        Closed();
    }

    // the window went from open to closed
    protected void Closed()
    {
        if (!_open) return;
        _open = false;
        StopSettling();
        try { _onClosed?.Invoke(); }
        catch (Exception ex) { MeowcoreApi.Log($"A window's close handler failed: {ex.GetBaseException().Message}"); }
    }
}

// The kit's window (Astrolabe.UI.KitWindow, compiled into MeowCore from MeowCore\Kit), always fitted to its
// content. The few things it needs from the window's insides are in Kit\KitWindow.Meow.cs.
sealed class KitWin : WinBase
{
    readonly KitWindow _w;
    bool _recenter;   // Recenter() while closed: centre it when it next opens

    public KitWin(string title, float width, Action? onClosed, string subtitle = "") : base(onClosed)
    {
        Title = title;
        // size = the smallest the window may be: just the width asked for (0 = none), so it hugs its content
        _w = new KitWindow(title, subtitle, new Vector2(width, 0));
        _w.Closed += Closed;   // its own Close button, or Close() below
        _w.MeowFixedSize();
        _w.MeowCloseX();   // the game's red X instead of a "Close" button
        GameTips.HookAll(_w.Root);   // the kit's own buttons
    }

    public override VBoxContainer Body => _w.Body;
    public override HBoxContainer Header => _w.HeaderExtras;
    public override bool Visible => _w.Visible;
    public override bool Valid => GodotObject.IsInstanceValid(_w.Root);
    protected override Control Root => _w.Root;

    protected override void Show()
    {
        _w.Open();
        if (!_recenter) return;
        _recenter = false;
        SettleWith(_w.MeowCenter);   // once the window has its final size (the kit sizes it a moment after opening)
    }

    protected override void Hide() => _w.Close();
    public override void Fit() { _w.MeowFixedSize(); _w.Refit(); }   // fit to the content, shrinking too

    public override void Recenter()
    {
        if (Visible) _w.MeowCenter();
        else _recenter = true;
    }

    public override Vector2? Anchor => _w.MeowAnchor;
    public override void PlaceAt(Vector2 anchor) => _w.MeowPlaceAt(anchor);
    public override void SetIcon(Texture2D? icon) => _w.MeowIcon(icon);
}
