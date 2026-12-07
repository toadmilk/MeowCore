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
}
