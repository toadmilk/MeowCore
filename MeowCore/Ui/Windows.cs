using System;
using System.Reflection;
using Godot;

namespace Meowcore;

/// <summary>
/// A window made by <see cref="Ui.MakeWindow"/>: the kit's game-styled one, or a plain modal without the kit.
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
}

abstract class WinBase : IWin
{
    readonly Action? _onClosed;
    bool _open;

    protected WinBase(Action? onClosed) { _onClosed = onClosed; }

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
    protected abstract void Show();
    protected abstract void Hide();

    public void Open()
    {
        Vector2? anchor = NextAnchor;
        NextAnchor = null;
        _open = true;
        Show();
        Fit();
        if (anchor is Vector2 at)
        {
            // after the window has its final size and the kit has placed it (both happen a moment later)
            Callable.From(() => { if (Visible) PlaceAt(at); }).CallDeferred();
            foreach (double delay in new[] { 0.12, 0.3 })
                Ui.Tree.CreateTimer(delay).Timeout += () => { if (Valid && Visible) PlaceAt(at); };
        }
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
        try { _onClosed?.Invoke(); }
        catch (Exception ex) { MeowcoreApi.Log($"A window's close handler failed: {ex.GetBaseException().Message}"); }
    }
}

// Astrolabe.UI.KitWindow: ctor(string title, string subtitle = "", Vector2? size = null, int layer = 64);
// Root, Body, HeaderExtras, Visible; Open(), Close(), BringToFront(), Refit(); event Action Closed (its Close button).
sealed class KitWin : WinBase
{
    const BindingFlags I = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    readonly object _w;
    readonly Type _t;
    readonly PanelContainer _root;
    readonly Node _top;
    readonly VBoxContainer _body;
    readonly HBoxContainer _header;

    public KitWin(string title, float width, Action? onClosed, string subtitle = "") : base(onClosed)
    {
        _t = AKit.WindowType!;
        ConstructorInfo ctor = _t.GetConstructor(new[] { typeof(string), typeof(string), typeof(Vector2?), typeof(int) })
            ?? throw new MissingMethodException("KitWindow(string, string, Vector2?, int)");
        _w = ctor.Invoke(new object?[] { title, subtitle, null, 64 });   // the subtitle shows dim, right of the title ribbon
        _root = (PanelContainer)_t.GetProperty("Root")!.GetValue(_w)!;
        _body = (VBoxContainer)_t.GetProperty("Body")!.GetValue(_w)!;
        _header = (HBoxContainer)_t.GetProperty("HeaderExtras")!.GetValue(_w)!;
        _t.GetEvent("Closed")?.AddEventHandler(_w, new Action(Closed));

        _root.CustomMinimumSize = new Vector2(width, 0);
        // KitWindow.Fit() sets the window's minimum size back to its default size (_baseMin) each time it fits,
        // which left empty space below and to the right of small content. Our minimum is just the width asked for
        // (0 = none), so the window hugs its content on every side. Private to the kit: best effort.
        try { _t.GetField("_baseMin", I)?.SetValue(_w, new Vector2(width, 0)); }
        catch { /* keep the kit's default size */ }
        if (_root.Theme == null && AKit.Theme is Theme th) _root.Theme = th;

        // the window should add itself to the scene; make sure it is there
        _top = _root;
        while (_top.GetParent() is Node p) _top = p;
        if (!_top.IsInsideTree()) Ui.Tree.Root.AddChild(_top);
        NoResize();
    }

    public override VBoxContainer Body => _body;
    public override HBoxContainer Header => _header;
    public override bool Visible => _t.GetProperty("Visible")?.GetValue(_w) is true;
    public override bool Valid => GodotObject.IsInstanceValid(_root);
    protected override void Show() { Call("Open"); Call("BringToFront"); }
    protected override void Hide() => Call("Close");
    public override void Fit() { NoResize(); Call("Refit"); }   // KitWindow.Refit(): fit to content, shrinking too

    void Call(string name) => _t.GetMethod(name, I, Type.EmptyTypes)?.Invoke(_w, null);

    // KitWindow remembers where it was dragged (WindowPrefs "Positions", keyed by KitWindow._key) and places
    // itself there on open unless _placed is false, when Center() runs after layout. So: clear the saved spot,
    // mark it unplaced, and centre now if it is already showing. All private to the kit: best effort.
    public override void Recenter()
    {
        try
        {
            if (_t.GetField("_key", I)?.GetValue(_w) is string key)
                AKit.PrefsType?.GetMethod("SetPair", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
                    ?.Invoke(null, new object?[] { "Positions", key, null });
            _t.GetField("_placed", I)?.SetValue(_w, false);
            if (Visible) Call("Center");
        }
        catch (Exception ex) { MeowcoreApi.Log($"Could not re-centre a window: {ex.GetBaseException().Message}"); }
    }

    public override Vector2? Anchor => Visible ? _root.GlobalPosition + new Vector2(_root.Size.X / 2, 0) : null;

    // Saves the spot as the kit's remembered position for this window and lets the kit place it there
    // (KitWindow.Center() uses the remembered position, then KeepOnScreen() keeps it fully on screen).
    public override void PlaceAt(Vector2 anchor)
    {
        try
        {
            Vector2 screen = _root.GetViewportRect().Size;
            Vector2 size = _root.Size;
            var at = new Vector2(anchor.X - size.X / 2, anchor.Y);
            at = new Vector2(Mathf.Clamp(at.X, 0, Math.Max(0, screen.X - size.X)), Mathf.Clamp(at.Y, 0, Math.Max(0, screen.Y - size.Y))).Floor();
            if (_t.GetField("_key", I)?.GetValue(_w) is string key)
                AKit.PrefsType?.GetMethod("SetPosition", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
                    ?.Invoke(null, new object?[] { key, at });
            Call("Center");
        }
        catch (Exception ex) { MeowcoreApi.Log($"Could not move a window: {ex.GetBaseException().Message}"); }
    }

    // Fixed size: forget a size saved by dragging (WindowPrefs.SetSize(SizeKey, null)), hide the body's scroll bar
    // (KitWindow._scroll) and the corner grip ("Drag to resize"). All private to the kit, so best effort.
    void NoResize()
    {
        try
        {
            if (_t.GetProperty("SizeKey", I)?.GetValue(_w) is string key)
                AKit.PrefsType?.GetMethod("SetSize", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    ?.Invoke(null, new object?[] { key, null });
        }
        catch { /* keep whatever size it has */ }

        try
        {
            if (_t.GetField("_scroll", I)?.GetValue(_w) is ScrollContainer sc)
            {
                sc.VerticalScrollMode = ScrollContainer.ScrollMode.ShowNever;
                sc.HorizontalScrollMode = ScrollContainer.ScrollMode.ShowNever;
            }
        }
        catch { }

        HideGrips(_top);
    }

    static void HideGrips(Node n)
    {
        foreach (Node c in n.GetChildren())
        {
            if (c is Control ctl && ctl.TooltipText.Contains("resize", StringComparison.OrdinalIgnoreCase))
            {
                ctl.Visible = false;
                ctl.MouseFilter = Control.MouseFilterEnum.Ignore;
            }
            HideGrips(c);
        }
    }
}

// Without the kit: a dimmed full-screen layer with a centred panel.
sealed class PlainWin : WinBase
{
    readonly CanvasLayer _layer;
    readonly VBoxContainer _body;
    readonly HBoxContainer _header;

    public PlainWin(string title, float width, Action? onClosed, string subtitle = "") : base(onClosed)
    {
        _layer = new CanvasLayer { Layer = 110, Visible = false };

        var shade = new ColorRect { Color = new Color(0, 0, 0, 0.55f), MouseFilter = Control.MouseFilterEnum.Stop };
        shade.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _layer.AddChild(shade);

        var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _layer.AddChild(center);

        var panel = new PanelContainer { CustomMinimumSize = new Vector2(width, 0) };
        panel.AddThemeStyleboxOverride("panel", Ui.PanelStyle(16));
        center.AddChild(panel);

        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", 10);
        panel.AddChild(col);

        var header = new HBoxContainer();
        header.AddThemeConstantOverride("separation", 8);
        col.AddChild(header);
        var titleLabel = new Label { Text = title.ToUpperInvariant(), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        titleLabel.AddThemeFontSizeOverride("font_size", 20);
        titleLabel.AddThemeColorOverride("font_color", Palette.Title);
        header.AddChild(titleLabel);
        if (subtitle.Length > 0)
        {
            titleLabel.SizeFlagsHorizontal = Control.SizeFlags.Fill;
            var sub = new Label { Text = subtitle, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, VerticalAlignment = VerticalAlignment.Center };
            sub.AddThemeColorOverride("font_color", Palette.DimText);
            header.AddChild(sub);
        }
        _header = new HBoxContainer();
        _header.AddThemeConstantOverride("separation", 6);
        header.AddChild(_header);
        header.AddChild(Ui.PlainButton("Close", Close));   // the kit window has its own Close button

        col.AddChild(new HSeparator());
        _body = new VBoxContainer();
        _body.AddThemeConstantOverride("separation", 10);
        col.AddChild(_body);

        Ui.Tree.Root.AddChild(_layer);
    }

    public override VBoxContainer Body => _body;
    public override HBoxContainer Header => _header;
    public override bool Visible => _layer.Visible;
    public override bool Valid => GodotObject.IsInstanceValid(_layer);
    protected override void Show() => _layer.Visible = true;
    protected override void Hide() => _layer.Visible = false;
    public override void Recenter() { }   // always centred
    public override Vector2? Anchor => null;
    public override void PlaceAt(Vector2 anchor) { }
    public override void Fit() { }   // containers already fit their content
}
