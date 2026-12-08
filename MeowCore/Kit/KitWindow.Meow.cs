using System;
using Godot;

namespace Astrolabe.UI;

// MeowCore's additions to Astrolabe's KitWindow. They live in this file of our own, so the kit's files in this
// folder stay exactly as Astrolabe publishes them and can be replaced with a newer copy as they are.
sealed partial class KitWindow
{
    /// <summary>Fixed size: forget a size the player dragged it to, no scroll bars on the body, no corner grip.
    /// MeowCore windows always fit their content.</summary>
    internal void MeowFixedSize()
    {
        WindowPrefs.SetSize(SizeKey, null);
        _scroll.VerticalScrollMode = ScrollContainer.ScrollMode.ShowNever;
        _scroll.HorizontalScrollMode = ScrollContainer.ScrollMode.ShowNever;
        HideGrips(Root);
    }

    // The corner grip is the control whose tooltip says "Drag to resize".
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

    /// <summary>The middle of the window's top edge, in the window's own units (null while closed).</summary>
    internal Vector2? MeowAnchor => Visible ? Root.Position + new Vector2(Root.Size.X / 2, 0) : null;

    /// <summary>Move the window so the middle of its top edge is at <paramref name="anchor"/>, kept on screen.
    /// Saved as the window's remembered place, as if the player had dragged it there.</summary>
    internal void MeowPlaceAt(Vector2 anchor)
    {
        Vector2 screen = Screen, size = Root.Size;
        var at = new Vector2(anchor.X - size.X / 2, anchor.Y);
        at = new Vector2(Mathf.Clamp(at.X, 0, Math.Max(0, screen.X - size.X)), Mathf.Clamp(at.Y, 0, Math.Max(0, screen.Y - size.Y))).Floor();
        WindowPrefs.SetPosition(_key, at);
        _placed = false;
        if (Visible) Center();
    }

    /// <summary>Put the window in the middle of the screen (and remember that place).</summary>
    internal void MeowCenter()
    {
        Vector2 at = ((Screen - Root.Size) / 2).Floor();
        WindowPrefs.SetPosition(_key, at);
        _placed = false;
        if (Visible) Center();
    }

    TextureRect? _meowIcon;

    /// <summary>An icon in the title ribbon, before the title (null takes it away).</summary>
    internal void MeowIcon(Texture2D? icon)
    {
        if (_meowIcon == null || !GodotObject.IsInstanceValid(_meowIcon))
        {
            if (_title.GetParent() is not HBoxContainer row) return;
            _meowIcon = new TextureRect
            {
                CustomMinimumSize = new Vector2(28, 28), MouseFilter = Control.MouseFilterEnum.Ignore,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            };
            row.AddThemeConstantOverride("separation", 8);
            row.AddChild(_meowIcon);
            row.MoveChild(_meowIcon, 0);
        }
        _meowIcon.Texture = icon;
        _meowIcon.Visible = icon != null;
    }

    /// <summary>The game's red "X" close button (theme variation "TexturedButtonCancel2x", as on its tutorial
    /// popups) in place of the kit's "Close" text button, on the window's top-right corner, half outside the edge,
    /// as the game places it. The kit window has its own theme, so the variation's styles, font and colours are
    /// copied from the game's theme. Kept as the text button in the title bar if it isn't found.</summary>
    internal void MeowCloseX()
    {
        const string Variation = "TexturedButtonCancel2x";
        Theme? game = ThemeDB.GetProjectTheme();
        if (game == null || !game.HasStylebox("normal", Variation)) return;
        foreach (string style in new[] { "normal", "hover", "pressed", "hover_pressed", "disabled", "focus" })
            if (game.HasStylebox(style, Variation)) _close.AddThemeStyleboxOverride(style, game.GetStylebox(style, Variation));
        foreach (string color in new[] { "font_color", "font_hover_color", "font_pressed_color", "font_hover_pressed_color", "font_focus_color", "font_outline_color" })
            if (game.HasColor(color, Variation)) _close.AddThemeColorOverride(color, game.GetColor(color, Variation));
        if (game.HasFont("font", Variation)) _close.AddThemeFontOverride("font", game.GetFont("font", Variation));
        if (game.HasFontSize("font_size", Variation)) _close.AddThemeFontSizeOverride("font_size", game.GetFontSize("font_size", Variation));
        if (game.HasConstant("outline_size", Variation)) _close.AddThemeConstantOverride("outline_size", game.GetConstant("outline_size", Variation));
        _close.AddThemeFontSizeOverride("font_size", 20);
        _close.Text = "X";
        _close.Icon = null;
        _close.FocusMode = Control.FocusModeEnum.None;

        // An overlay over the whole window (a plain Control, so the button keeps its own anchors), with the button
        // pinned to the top-right corner. The overlay sits inside the panel's margins, so they are added back.
        const float Size = 30, OutRight = -7, OutTop = 18;   // as the game's Bank Statistics panel: 7px in from the right edge, 18px above the top
        StyleBox panel = Kit.Theme.GetStylebox("panel", "PanelContainer");
        float right = panel.GetMargin(Side.Right) + OutRight, top = panel.GetMargin(Side.Top) + OutTop;
        var overlay = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
        _close.GetParent()?.RemoveChild(_close);
        overlay.AddChild(_close);
        Root.AddChild(overlay);
        _close.SetAnchorsPreset(Control.LayoutPreset.TopRight);
        _close.OffsetLeft = right - Size;
        _close.OffsetRight = right;
        _close.OffsetTop = -top;
        _close.OffsetBottom = Size - top;
        _close.GrowHorizontal = Control.GrowDirection.Begin;   // a wider minimum grows it inwards
    }
}
