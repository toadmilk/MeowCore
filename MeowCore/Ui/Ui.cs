using System;
using System.Collections.Generic;
using Astrolabe.UI;
using GamesByMalcs.Melvor2.Data.Items;
using Godot;

namespace Meowcore;

/// <summary>
/// Building blocks for mod windows that look like the game, made with the Astrolabe UI kit (Astrolabe.UI.Kit,
/// compiled into MeowCore from MeowCore\Kit, so it looks the same on Astrolabe Loader and Melvor Mod Loader).
/// Main thread only.
/// </summary>
public static class Ui
{
    /// <summary>The game's scene tree.</summary>
    public static SceneTree Tree => (SceneTree)Engine.GetMainLoop();

    /// <summary>The game's padlock, as on locked bank items.</summary>
    public const string LockIconPath = "res://Assets/Icons/lock_icon.png";

    // ================= windows =================
    /// <summary>
    /// A window titled <paramref name="title"/>, at least <paramref name="width"/> wide (0 = fit the content).
    /// Fixed size: no resize grip, no scroll bar. <paramref name="onClosed"/> runs once each time it closes.
    /// Meowcore tracks it, so the top-bar button closes it with everything else.
    /// <paramref name="subtitle"/> is optional dim text right of the title (the kit's subtitle).
    /// </summary>
    public static IWin MakeWindow(string title, float width, Action? onClosed = null, string subtitle = "")
    {
        IWin w = new KitWin(title, width, onClosed, subtitle);
        MeowcoreApi.Track(w);
        return w;
    }

    // ================= small controls =================
    /// <summary>Space between a check box (or a button's icon) and its text, in pixels: every MeowCore control gets it.</summary>
    public const int IconGap = 8;

    /// <summary>A kit button (<paramref name="action"/> = the game's green action button). An icon set on it later
    /// sits <see cref="IconGap"/> px from the text.</summary>
    public static Button Btn(string text, Action onPress, bool action = false)
    {
        Button b = Kit.Btn(text, onPress, action);
        b.AddThemeConstantOverride("h_separation", IconGap);
        return b;
    }

    /// <summary>The reset button's side, about a dropdown's height.</summary>
    public const int ResetSize = 32;

    /// <summary>A small square reset button with a round arrow, like the ⟲ symbol.</summary>
    public static Button ResetBtn(Action onPress)
    {
        Button b = Btn("", onPress);
        // one fixed square size everywhere, centred in its row (not stretched to a dropdown's height beside it)
        b.CustomMinimumSize = new Vector2(ResetSize, ResetSize);
        b.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        // the arrow is drawn, centred by its own geometry (the font's symbol sat off centre whatever was tried);
        // the button redraws itself on hover and disable, and this is drawn after it
        b.Draw += () =>
        {
            Color color = b.GetThemeColor(b.Disabled ? "font_disabled_color" : b.IsHovered() ? "font_hover_color" : "font_color");
            Vector2 centre = b.Size / 2;
            const float r = 7, start = -Mathf.Pi / 3;   // the gap at the top; the arrowhead at its right end, pointing into it
            b.DrawArc(centre, r, start, start + Mathf.Tau * 0.8f, 32, color, 2, true);
            var radial = new Vector2(Mathf.Cos(start), Mathf.Sin(start));
            Vector2 at = centre + radial * r, ahead = new(radial.Y, -radial.X);   // anticlockwise along the circle
            b.DrawColoredPolygon(new[] { at + ahead * 4, at + radial * 3.5f, at - radial * 3.5f }, color);
        };
        return b;
    }

    /// <summary>A heading in the game's bold face.</summary>
    public static Control Heading(string text) => Kit.Heading(text);

    /// <summary>A dim line of detail that wraps at <paramref name="width"/> pixels.</summary>
    public static Control Hint(string text, int width = 560) => Kit.Hint(text, width);

    /// <summary>The width at which a <see cref="Hint"/> just fits on one line.</summary>
    public static int HintWidth(string text) => Kit.TextWidth(text, Kit.HintSize);

    /// <summary>A dim one-line label.</summary>
    public static Label Dim(string text) => Kit.Label(text, variation: "Dim");

    /// <summary>A plain label in the game's font.</summary>
    public static Label Text(string text) => Kit.Label(text);

    /// <summary>A kit check box. Use SetPressedNoSignal to change it from code.</summary>
    public static BaseButton Check(string label, bool on, Action<bool> changed)
    {
        CheckBox box = Kit.Check(label, on, changed);
        box.AddThemeConstantOverride("h_separation", IconGap);   // the text clear of the box
        return box;
    }

    /// <summary>A dropdown for entries with small icons (AddIconItem), as wide as its text.</summary>
    public static OptionButton Dropdown()
    {
        var box = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin };
        box.AddThemeConstantOverride("icon_max_width", 22);
        box.GetPopup().AddThemeConstantOverride("icon_max_width", 22);
        return box;
    }

    /// <summary>A kit number box: takes what is typed straight away (no Enter needed).</summary>
    public static SpinBox Number(double min, double max, double value)
    {
        var box = new SpinBox { MinValue = min, MaxValue = max, Step = 1, Rounded = true, Value = value };
        return Kit.Spin(box);
    }

    /// <summary>"Keep at least [N]": a label and a number box, for how many of each item a mod leaves in the bank.
    /// <paramref name="changed"/> gets the new amount (never below 0). Returns the row and the box (to set it later).</summary>
    public static (Control row, SpinBox box) KeepAtLeast(int value, Action<int> changed)
    {
        var row = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        row.AddThemeConstantOverride("separation", IconGap);
        row.AddChild(new Label { Text = "Keep at least", VerticalAlignment = VerticalAlignment.Center });
        SpinBox box = Number(0, 1_000_000_000, value);
        box.CustomMinimumSize = new Vector2(96, 0);
        box.ValueChanged += v => changed(Math.Max(0, (int)v));
        row.AddChild(box);
        return (row, box);
    }

    /// <summary>Empty space that takes up the rest of a row (pushes what follows to the right).</summary>
    public static Control Spacer() => Kit.Spacer();

    /// <summary>A texture from the game's files, or null if there is none at <paramref name="path"/>.</summary>
    public static Texture2D? LoadTexture(string? path) =>
        !string.IsNullOrEmpty(path) && ResourceLoader.Exists(path) ? ResourceLoader.Load<Texture2D>(path) : null;

    /// <summary>For a page button: closes <paramref name="win"/> (it saves) when it is showing, otherwise runs
    /// <paramref name="show"/>.</summary>
    public static void Toggle(IWin? win, Action show)
    {
        if (win is { Valid: true, Visible: true }) win.Close();
        else show();
    }

    /// <summary>Gives a control (and what is inside it) the kit's look, for controls added to the game's own panels,
    /// which don't have the kit's theme around them as MeowCore windows do.</summary>
    public static void UseKitTheme(Control control) => control.Theme = Kit.Theme;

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

    /// <summary>A section: an icon and a title on top (in a panel of its own when <paramref name="boxed"/>), added to
    /// <paramref name="parent"/>. Add the section's rows to the box it returns. <paramref name="pic"/> is the icon, to
    /// change it later.</summary>
    public static VBoxContainer Section(Container parent, Texture2D? icon, string title, out TextureRect pic, bool boxed = false)
    {
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 8);
        Control panel = box;
        if (boxed)
        {
            panel = CardPanel();
            panel.AddChild(Indent(box, 8, 6, 8, 8));
        }
        var head = new HBoxContainer();
        head.AddThemeConstantOverride("separation", IconGap);
        pic = Icon(icon, 32);
        head.AddChild(pic);
        head.AddChild(new Label { Text = title, VerticalAlignment = VerticalAlignment.Center });
        box.AddChild(head);
        parent.AddChild(panel);
        return box;
    }

    /// <summary>A panel in the game's worn card look (like the Meow Core menu's cards and the mill panel), the same
    /// size as a plain panel: the window's own panel texture made every box a flat black one on the black window.</summary>
    public static PanelContainer CardPanel()
    {
        var panel = new PanelContainer();
        panel.AddThemeStyleboxOverride("panel", s_card ??= Kit.Box(Kit.Tooltip, 14, 12));   // a plain panel's room inside
        return panel;
    }
    static StyleBox? s_card;

    /// <summary>A card: a panel added to <paramref name="parent"/>, with a box inside for its rows.</summary>
    public static VBoxContainer Card(Container parent)
    {
        var panel = CardPanel();
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 10);
        panel.AddChild(Indent(box, 8, 6, 8, 8));
        parent.AddChild(panel);
        return box;
    }

    public static VBoxContainer Section(Container parent, Texture2D? icon, string title, bool boxed = false) =>
        Section(parent, icon, title, out _, boxed);

    public static TextureRect Icon(Texture2D? tex, float size) => new()
    {
        Texture = tex, CustomMinimumSize = new Vector2(size, size), MouseFilter = Control.MouseFilterEnum.Ignore,
        ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
    };

    // ================= toggle look (item tiles and the like) =================
    // off = the game's button texture, on = the game's green action-button texture
    static (StyleBox normal, StyleBox hover, StyleBox on, StyleBox onHover)? s_tiles;

    static (StyleBox normal, StyleBox hover, StyleBox on, StyleBox onHover) TileStyles()
    {
        if (s_tiles is { } t) return t;
        StyleBox normal = Kit.Box(Kit.Button, 6, 6);
        StyleBox hover = Kit.Box(Kit.ButtonHover, 6, 6);
        StyleBox on = Kit.Box(Kit.ActionButton, 6, 6);
        var onHover = (StyleBox)on.Duplicate();
        if (onHover is StyleBoxTexture tex) tex.ModulateColor = new Color(1.15f, 1.15f, 1.15f);   // a touch brighter
        s_tiles = (normal, hover, on, onHover);
        return s_tiles.Value;
    }

    /// <summary>A toggle button's look: off = the game's normal button, on = green.
    /// <paramref name="alwaysOn"/> shows the on look in both states (for legends).</summary>
    public static void StyleToggle(Button b, bool alwaysOn = false)
    {
        var k = TileStyles();
        b.AddThemeStyleboxOverride("normal", alwaysOn ? k.on : k.normal);
        b.AddThemeStyleboxOverride("hover", alwaysOn ? k.onHover : k.hover);
        b.AddThemeStyleboxOverride("pressed", k.on);
        b.AddThemeStyleboxOverride("hover_pressed", k.onHover);
        b.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
    }

    // ================= red mark =================
    const string MarkName = "MeowMark";
    static Texture2D? s_markTex;

    /// <summary>Shows or hides the game's red exclamation mark (as on its rare events button) over the top right corner
    /// of a button or tile, also one that lays out its own children. Nothing happens for a control that is gone.
    /// <paramref name="reused"/>: the game takes the control off the page and uses it again elsewhere, so the mark hides then.</summary>
    public static void Mark(Control? target, bool on, bool reused = false)
    {
        if (target == null || !GodotObject.IsInstanceValid(target)) return;
        var mark = target.GetNodeOrNull<Control>(MarkName);
        if (mark == null)
        {
            if (!on) return;
            // a container stretches its children, so the mark sits in a clear box that may be stretched
            mark = new Control { Name = MarkName, MouseFilter = Control.MouseFilterEnum.Ignore };
            mark.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            s_markTex ??= LoadTexture("res://Assets/Icons/notification_64.png");
            TextureRect icon = Icon(s_markTex, 16);
            icon.SetAnchorsPreset(Control.LayoutPreset.TopRight);
            icon.OffsetLeft = -12; icon.OffsetTop = -4; icon.OffsetRight = 4; icon.OffsetBottom = 12;
            mark.AddChild(icon);
            if (reused) { Control own = mark; own.TreeExiting += () => own.Visible = false; }
            target.AddChild(mark);
        }
        mark.Visible = on;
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
        panel.Theme = Kit.Theme;
        panel.AddThemeStyleboxOverride("panel", Kit.Box(Kit.Tooltip, 10, 10));
        var col = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        col.AddThemeConstantOverride("separation", 6);
        panel.AddChild(col);

        var headRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        headRow.AddThemeConstantOverride("separation", 8);
        if (icon != null) headRow.AddChild(Icon(icon, 24));
        headRow.AddChild(Kit.Label(head));
        col.AddChild(headRow);

        if (found is { Count: > 0 })
        {
            var flow = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            flow.AddThemeConstantOverride("h_separation", 10);
            flow.AddThemeConstantOverride("v_separation", 4);
            foreach (var (it, q) in found)
            {
                var chip = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Pass }.Tip(ItemText.Name(it, q));
                chip.AddThemeConstantOverride("separation", 3);
                chip.AddChild(Icon(it.Icon, 22));
                chip.AddChild(Kit.Label($"{q:N0}x"));
                flow.AddChild(chip);
            }
            if (more > 0) flow.AddChild(Dim($"and {more} more"));
            col.AddChild(flow);
        }
        s_toasts.AddChild(panel);

        Tree.CreateTimer(8.0).Timeout += () => { if (GodotObject.IsInstanceValid(panel)) panel.QueueFree(); };
    }
}
