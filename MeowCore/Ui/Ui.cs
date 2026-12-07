using System;
using System.Collections.Generic;
using GamesByMalcs.Melvor2.Data.Items;
using Godot;
using MelvorModLoader;

namespace Meowcore;

/// <summary>Fallback colours (used when the game's or the kit's styles can't be read).</summary>
public static class Palette
{
    public static readonly Color PanelBg = new(0.067f, 0.086f, 0.114f, 0.98f);
    public static readonly Color PanelBorder = new(0.26f, 0.33f, 0.40f);
    public static readonly Color DarkBg = new(0.118f, 0.149f, 0.200f);
    public static readonly Color DarkBgHover = new(0.157f, 0.196f, 0.255f);
    public static readonly Color DarkBorder = new(0.36f, 0.41f, 0.48f);
    public static readonly Color GreenBg = new(0.10f, 0.36f, 0.16f);
    public static readonly Color GreenBgHover = new(0.13f, 0.44f, 0.20f);
    public static readonly Color GreenBorder = new(0.25f, 0.85f, 0.32f);
    public static readonly Color GreenTint = new(0.55f, 1.0f, 0.62f);        // modulate for textured game styles
    public static readonly Color GreenTintHover = new(0.70f, 1.0f, 0.75f);
    public static readonly Color Title = new(0.93f, 0.80f, 0.45f);
    public static readonly Color DimText = new(0.62f, 0.68f, 0.75f);
}

/// <summary>
/// Building blocks for mod windows that look like the game: the Astrolabe kit's controls when the loader has
/// them (see <see cref="AKit"/>), otherwise plain Godot controls in the fallback palette. Main thread only.
/// </summary>
public static class Ui
{
    /// <summary>The game's scene tree.</summary>
    public static SceneTree Tree => (SceneTree)Engine.GetMainLoop();

    /// <summary>The game's padlock, as on locked bank items.</summary>
    public const string LockIconPath = "res://Assets/Icons/lock_icon.png";

    // ================= windows =================
    static bool s_kitLogged;

    /// <summary>
    /// A window titled <paramref name="title"/>, at least <paramref name="width"/> wide (0 = fit the content).
    /// Fixed size: no resize grip, no scroll bar. <paramref name="onClosed"/> runs once each time it closes.
    /// Meowcore tracks it, so the top-bar button closes it with everything else.
    /// <paramref name="subtitle"/> is optional dim text right of the title (the kit's subtitle).
    /// </summary>
    public static IWin MakeWindow(string title, float width, Action? onClosed = null, string subtitle = "")
    {
        IWin? w = null;
        if (AKit.Available)
        {
            try
            {
                w = new KitWin(title, width, onClosed, subtitle);
                if (!s_kitLogged) { s_kitLogged = true; MeowcoreApi.Log("Windows use the Astrolabe UI kit."); }
            }
            catch (Exception ex) { MeowcoreApi.Log($"Astrolabe kit window failed ({ex.GetBaseException().Message}): using the plain window."); }
        }
        w ??= new PlainWin(title, width, onClosed, subtitle);
        MeowcoreApi.Track(w);
        return w;
    }

    // ================= small controls =================
    /// <summary>A plain Godot button with the game theme's default look.</summary>
    public static Button PlainButton(string text, Action onPressed)
    {
        var b = new Button { Text = text };
        b.Pressed += onPressed;
        return b;
    }

    /// <summary>Space between a check box (or a button's icon) and its text, in pixels: every MeowCore control gets it.</summary>
    public const int IconGap = 8;

    /// <summary>A kit button (<paramref name="action"/> = the game's green action button). An icon set on it later
    /// sits <see cref="IconGap"/> px from the text.</summary>
    public static Button Btn(string text, Action onPress, bool action = false)
    {
        Button b = AKit.Btn(text, onPress, action) ?? PlainButton(text, onPress);
        b.AddThemeConstantOverride("h_separation", IconGap);
        return b;
    }

    public static Control Heading(string text)
    {
        if (AKit.Heading(text) is Label kit) return kit;
        var l = new Label { Text = text.ToUpperInvariant() };
        l.AddThemeColorOverride("font_color", Palette.Title);
        return l;
    }

    /// <summary>A dim line of detail that wraps at <paramref name="width"/> pixels.</summary>
    public static Control Hint(string text, int width = 560)
    {
        if (AKit.Hint(text, width) is Label kit) return kit;
        var l = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(width, 0) };
        l.AddThemeColorOverride("font_color", Palette.DimText);
        return l;
    }

    /// <summary>A dim one-line label.</summary>
    public static Label Dim(string text)
    {
        var l = new Label { Text = text };
        if (AKit.Available) l.ThemeTypeVariation = "Dim";
        else l.AddThemeColorOverride("font_color", Palette.DimText);
        return l;
    }

    /// <summary>A check box (the kit's when available). Use SetPressedNoSignal to change it from code.</summary>
    public static BaseButton Check(string label, bool on, Action<bool> changed)
    {
        if (AKit.Check(label, on, changed) is CheckBox kit)
        {
            kit.AddThemeConstantOverride("h_separation", IconGap);   // the text clear of the box
            return kit;
        }
        var b = new Button { Text = label, ToggleMode = true, ButtonPressed = on };
        StyleToggle(b);
        b.Toggled += v => changed(v);
        return b;
    }

    /// <summary>A margin box: <paramref name="child"/> moved <paramref name="left"/> px right (and so on).</summary>
    public static MarginContainer Indent(Control child, int left, int top = 0, int right = 0, int bottom = 0)
    {
        var m = new MarginContainer();
        m.AddThemeConstantOverride("margin_left", left);
        m.AddThemeConstantOverride("margin_top", top);
        m.AddThemeConstantOverride("margin_right", right);
        m.AddThemeConstantOverride("margin_bottom", bottom);
        m.AddChild(child);
        return m;
    }

    public static TextureRect Icon(Texture2D? tex, float size) => new()
    {
        Texture = tex, CustomMinimumSize = new Vector2(size, size), MouseFilter = Control.MouseFilterEnum.Ignore,
        ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
    };

    // ================= toggle look (item tiles and the like) =================
    // With the kit: off = the game's button texture, on = the game's green action-button texture.
    static (StyleBox normal, StyleBox hover, StyleBox on, StyleBox onHover)? s_kitTiles;
    static bool s_kitTilesTried;

    static (StyleBox normal, StyleBox hover, StyleBox on, StyleBox onHover)? KitTileStyles()
    {
        if (s_kitTilesTried) return s_kitTiles;
        s_kitTilesTried = true;
        if (!AKit.Available) return null;

        StyleBox? normal = AKit.Box(AKit.ButtonTex, 6, 6);
        StyleBox? hover = AKit.Box(AKit.ButtonHoverTex, 6, 6) ?? normal;
        StyleBox? on = AKit.Box(AKit.ActionButtonTex, 6, 6);
        if (normal == null || hover == null || on == null)
        {
            MeowcoreApi.Log("Astrolabe kit button textures not available: toggles use the game's Button styles.");
            return null;
        }
        var onHover = (StyleBox)on.Duplicate();
        if (onHover is StyleBoxTexture t) t.ModulateColor = new Color(1.15f, 1.15f, 1.15f);   // a touch brighter
        s_kitTiles = (normal, hover, on, onHover);
        return s_kitTiles;
    }

    // Without the kit: the game's Button style, its pressed state tinted green.
    static (StyleBox pressed, StyleBox hoverPressed)? s_gameToggle;
    static bool s_gameToggleTried;

    static (StyleBox pressed, StyleBox hoverPressed)? GameToggleStyles()
    {
        if (s_gameToggleTried) return s_gameToggle;
        Control? src = ThemeSource();
        if (src == null) return null;           // game screen not ready yet: try again next time
        s_gameToggleTried = true;

        StyleBox? n = ThemeBox(src, "normal", "Button");
        StyleBox? h = ThemeBox(src, "hover", "Button") ?? n;
        if (n == null || n is StyleBoxEmpty || h == null) return null;
        s_gameToggle = (Tinted(n, Palette.GreenBg, Palette.GreenBorder, Palette.GreenTint),
                        Tinted(h, Palette.GreenBgHover, Palette.GreenBorder, Palette.GreenTintHover));
        return s_gameToggle;
    }

    /// <summary>A toggle button's look: off = the game's normal button, on = green.
    /// <paramref name="alwaysOn"/> shows the on look in both states (for legends).</summary>
    public static void StyleToggle(Button b, bool alwaysOn = false)
    {
        if (KitTileStyles() is { } k)
        {
            b.AddThemeStyleboxOverride("normal", alwaysOn ? k.on : k.normal);
            b.AddThemeStyleboxOverride("hover", alwaysOn ? k.onHover : k.hover);
            b.AddThemeStyleboxOverride("pressed", k.on);
            b.AddThemeStyleboxOverride("hover_pressed", k.onHover);
        }
        else if (GameToggleStyles() is { } s)
        {
            b.AddThemeStyleboxOverride("pressed", s.pressed);
            b.AddThemeStyleboxOverride("hover_pressed", s.hoverPressed);
            if (alwaysOn)
            {
                b.AddThemeStyleboxOverride("normal", s.pressed);
                b.AddThemeStyleboxOverride("hover", s.hoverPressed);
            }
        }
        else
        {
            b.AddThemeStyleboxOverride("normal", alwaysOn ? Flat(Palette.GreenBg, Palette.GreenBorder, 8) : Flat(Palette.DarkBg, Palette.DarkBorder, 8));
            b.AddThemeStyleboxOverride("hover", alwaysOn ? Flat(Palette.GreenBgHover, Palette.GreenBorder, 8) : Flat(Palette.DarkBgHover, Palette.DarkBorder, 8));
            b.AddThemeStyleboxOverride("pressed", Flat(Palette.GreenBg, Palette.GreenBorder, 8));
            b.AddThemeStyleboxOverride("hover_pressed", Flat(Palette.GreenBgHover, Palette.GreenBorder, 8));
        }
        b.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
    }

    // ================= lock badge =================
    static Texture2D? s_lockTex;

    /// <summary>The game's padlock for the top-right corner of a tile (16x16, 3 px in), as the bank marks
    /// locked items. Add it as a child of the tile.</summary>
    public static Control LockBadge()
    {
        if (s_lockTex == null && ResourceLoader.Exists(LockIconPath)) s_lockTex = ResourceLoader.Load<Texture2D>(LockIconPath);
        if (s_lockTex != null)
        {
            var tr = Icon(s_lockTex, 16);
            tr.SetAnchorsPreset(Control.LayoutPreset.TopRight);
            tr.OffsetLeft = -19; tr.OffsetTop = 3; tr.OffsetRight = -3; tr.OffsetBottom = 19;
            return tr;
        }

        var c = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };   // drawn padlock
        c.SetAnchorsPreset(Control.LayoutPreset.TopRight);
        c.OffsetLeft = -19; c.OffsetTop = 3; c.OffsetRight = -3; c.OffsetBottom = 19;
        c.Draw += () =>
        {
            var red = new Color(0.86f, 0.22f, 0.22f);
            c.DrawArc(new Vector2(8, 6), 4f, Mathf.Pi, Mathf.Tau, 16, red, 2f, true);   // shackle
            c.DrawRect(new Rect2(1, 6, 14, 10), red);                                    // body
            c.DrawCircle(new Vector2(8, 11), 1.5f, new Color(0.25f, 0.05f, 0.05f));      // keyhole
        };
        return c;
    }

    // ================= toast (fallback notice, bottom left) =================
    static VBoxContainer? s_toasts;

    /// <summary>An on-screen notice for 8 s: a heading with an icon and a row of item icons with counts.
    /// Prefer <see cref="RecentEvents.Post"/>; this is the fallback.</summary>
    public static void Toast(string head, Texture2D? icon, IList<(Item item, long qty)>? found = null, int more = 0)
    {
        if (s_toasts == null || !GodotObject.IsInstanceValid(s_toasts))
        {
            var layer = new CanvasLayer { Layer = 108 };
            s_toasts = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore, GrowVertical = Control.GrowDirection.Begin };
            s_toasts.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomLeft);
            s_toasts.OffsetLeft = 16; s_toasts.OffsetBottom = -90;
            s_toasts.AddThemeConstantOverride("separation", 4);
            layer.AddChild(s_toasts);
            Tree.Root.AddChild(layer);
        }
        if (s_toasts.GetChildCount() >= 4) s_toasts.GetChild(0).QueueFree();

        var panel = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore, CustomMinimumSize = new Vector2(380, 0) };
        panel.AddThemeStyleboxOverride("panel", PanelStyle(10));
        var col = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        col.AddThemeConstantOverride("separation", 6);
        panel.AddChild(col);

        var headRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        headRow.AddThemeConstantOverride("separation", 8);
        if (icon != null) headRow.AddChild(Icon(icon, 24));
        headRow.AddChild(new Label { Text = head, MouseFilter = Control.MouseFilterEnum.Ignore });
        col.AddChild(headRow);

        if (found is { Count: > 0 })
        {
            var flow = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            flow.AddThemeConstantOverride("h_separation", 10);
            flow.AddThemeConstantOverride("v_separation", 4);
            foreach (var (it, q) in found)
            {
                var chip = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Pass, TooltipText = it.DisplayName.GetPluralText((int)q) };
                chip.AddThemeConstantOverride("separation", 3);
                chip.AddChild(Icon(it.Icon, 22));
                chip.AddChild(new Label { Text = q.ToString("N0"), MouseFilter = Control.MouseFilterEnum.Ignore });
                flow.AddChild(chip);
            }
            if (more > 0) flow.AddChild(Dim($"and {more} more"));
            col.AddChild(flow);
        }
        s_toasts.AddChild(panel);

        Tree.CreateTimer(8.0).Timeout += () => { if (GodotObject.IsInstanceValid(panel)) panel.QueueFree(); };
    }

    // ================= the game's own theme =================
    // GameView is not a Control, so take the first plain (non-button) Control below it: it sees the game's theme.
    /// <summary>A control inside the game screen, to read the game's theme from (null on the main menu).</summary>
    public static Control? ThemeSource()
    {
        var view = GameAccess.FindGameView();
        return view == null ? null : FindPlainControl(view);
    }

    static Control? FindPlainControl(Node root)
    {
        foreach (Node c in root.GetChildren())
        {
            if (c is Control ctl && ctl is not BaseButton && ctl.IsInsideTree()) return ctl;
            Control? deeper = FindPlainControl(c);
            if (deeper != null) return deeper;
        }
        return null;
    }

    static StyleBox? ThemeBox(Control ctx, string name, string type)
    {
        try { return ctx.HasThemeStylebox(name, type) ? ctx.GetThemeStylebox(name, type) : null; }
        catch { return null; }
    }

    static StyleBox Tinted(StyleBox src, Color bg, Color border, Color modulate)
    {
        var copy = (StyleBox)src.Duplicate();
        switch (copy)
        {
            case StyleBoxFlat f:
                f.BgColor = bg;
                f.BorderColor = border;
                if (f.BorderWidthTop < 2) f.SetBorderWidthAll(2);
                if (f.CornerRadiusTopLeft < 4) f.SetCornerRadiusAll(8);
                break;
            case StyleBoxTexture t:
                t.ModulateColor = modulate;
                break;
            default:
                return Flat(bg, border, 8);
        }
        return copy;
    }

    static StyleBox? s_panelStyle;
    static bool s_panelStyleTried;

    /// <summary>A panel frame with <paramref name="margin"/> px inside: the kit's tooltip box, the game's own
    /// panel style if it is opaque, or the fallback palette.</summary>
    public static StyleBox PanelStyle(int margin)
    {
        if (!s_panelStyleTried)
        {
            if (AKit.Available && AKit.Box(AKit.TooltipTex, margin, margin) is StyleBox kit)
            {
                s_panelStyleTried = true;
                s_panelStyle = kit;
            }
            else if (ThemeSource() is Control src)
            {
                s_panelStyleTried = true;
                foreach (var (name, type) in new[] { ("panel", "PopupPanel"), ("panel", "PanelContainer"), ("panel", "Panel") })
                {
                    StyleBox? sb = ThemeBox(src, name, type);
                    if (sb is StyleBoxTexture || (sb is StyleBoxFlat f && f.BgColor.A > 0.6f)) { s_panelStyle = sb; break; }
                }
            }
        }

        if (s_panelStyle == null) return Flat(Palette.PanelBg, Palette.PanelBorder, 8, 2, margin);
        var copy = (StyleBox)s_panelStyle.Duplicate();
        foreach (Side side in new[] { Side.Left, Side.Top, Side.Right, Side.Bottom }) copy.SetContentMargin(side, margin);
        return copy;
    }

    public static StyleBoxFlat Flat(Color bg, Color border, int radius, int borderWidth = 2, int margin = 0)
    {
        var s = new StyleBoxFlat { BgColor = bg, BorderColor = border };
        s.SetBorderWidthAll(borderWidth);
        s.SetCornerRadiusAll(radius);
        s.SetContentMarginAll(margin);
        return s;
    }
}
