using System;
using Godot;

namespace Meowcore;

/// <summary>
/// A mod's button on a game page, opening and closing the mod's window: the look of the game's category buttons,
/// their dark green while the window is open. By default it sits left of the first button of the category bar
/// <typeparamref name="T"/> (e.g. FarmingCategorySelect); <see cref="Beside"/> and <see cref="Right"/> put it elsewhere.
///
/// How (game 0.11.8): the game rebuilds its bars from their children, so nothing is added inside them. The button
/// is a top-level child of <typeparamref name="T"/> instead (shown and hidden with it, but outside its layout) and
/// is moved next to its control whenever the page moves, changes size or is shown (no checking every frame).
/// Nothing in the game's own controls changes.
/// </summary>
public sealed class PageButton<T> where T : Control
{
    const int Size = 50;   // smallest square size; it grows to the control's height
    const int Gap = 4;     // the same gap as between the category buttons

    readonly string _name;
    readonly Func<Texture2D?> _icon;
    readonly Func<bool> _isOpen;   // the window is open: the button shows green
    readonly Action _toggle;
    readonly Action<string> _log;
    readonly PageFinder<T> _finder;   // the page, when the game builds it
    readonly Follow _follow;          // keeps the button next to its control

    T? _select;
    Button? _button;
    TextureRect? _pic;
    Control? _row;   // icon and words (with Text)
    PanelContainer? _status;   // the box after the button (with Status), in the button's own look
    Label? _statusText;
    bool _logged;
    bool _looked;   // the category buttons' look has been copied onto the button

    /// <summary>Only pages it says yes to (null: all), for a view the game uses on more than one page.</summary>
    public Func<T, bool>? Accept { get; init; }

    /// <summary>The control to sit beside (default: the leftmost button of <typeparamref name="T"/>'s CategoryContainer).</summary>
    public Func<T, Control?> Beside { get; init; } = s => Leftmost(Categories(s));

    /// <summary>Right of that control (default: left).</summary>
    public bool Right { get; init; }

    /// <summary>The container of the category buttons whose look is copied (default: <typeparamref name="T"/>'s CategoryContainer).</summary>
    public Func<T, Control?> Looks { get; init; } = Categories;

    /// <summary>Words after the icon (null: a square icon button).</summary>
    public string? Text { get; init; }

    /// <summary>A word or two beside the button, on the side away from the control, and its colour (null: none).
    /// Read again on <see cref="Refresh"/>.</summary>
    public Func<(string text, Color color)?>? Status { get; init; }

    /// <summary>Runs when the page is shown: when it is found while visible, and each time it becomes visible.</summary>
    public Action? Shown { get; init; }
    T? _shownHooked;

    /// <param name="name">The mod's name, for the node name and the log.</param>
    /// <param name="icon">The button's picture.</param>
    /// <param name="isOpen">The mod's window is open.</param>
    /// <param name="toggle">Opens or closes the mod's window.</param>
    /// <param name="log">The mod's log.</param>
    public PageButton(string name, Func<Texture2D?> icon, Func<bool> isOpen, Action toggle, Action<string> log)
    {
        _name = name;
        _icon = icon;
        _isOpen = isOpen;
        _toggle = toggle;
        _log = log;
        _finder = new PageFinder<T>(Attach, p => Accept == null || Accept(p));
        _follow = new Follow(Place);
    }

    /// <summary>A character opened: the page may already be there.</summary>
    public void Search() => _finder.Search();

    /// <summary>The mod's window opened or closed, or the status changed: the button follows it.</summary>
    public void Refresh() => _follow.Queue();

    /// <summary>Take the button away (the character closed).</summary>
    public void Remove()
    {
        if (_button != null && GodotObject.IsInstanceValid(_button)) _button.QueueFree();
        if (_status != null && GodotObject.IsInstanceValid(_status)) _status.QueueFree();
        _button = null;
        _status = null;
        _pic = null;
        _row = null;
        _select = null;
        _follow.Clear();
    }

    /// <summary>A bar's non-public CategoryContainer, which holds its category buttons.</summary>
    public static Control? Categories(Node bar) => Hidden.Get(bar, "CategoryContainer") as Control;

    static Control? Leftmost(Control? box)
    {
        Control? first = null;
        if (box != null && GodotObject.IsInstanceValid(box))
            foreach (Node n in box.GetChildren())
                if (n is Control c && c.Visible && (first == null || c.GlobalPosition.X < first.GlobalPosition.X)) first = c;
        return first;
    }

    void Attach(T select)
    {
        if (Shown != null && !ReferenceEquals(select, _shownHooked))
        {
            _shownHooked = select;   // the page's own visibility event, hooked once per page
            select.VisibilityChanged += () => { if (GodotObject.IsInstanceValid(select) && select.IsVisibleInTree()) Shown(); };
            if (select.IsVisibleInTree()) Shown();
        }
        if (ReferenceEquals(select, _select) && _button != null && GodotObject.IsInstanceValid(_button)) return;
        _select = select;
        if (Looks(select) == null && !_logged) { _logged = true; _log($"{_name} page button: no category buttons in {typeof(T).Name} (game updated?)."); }
        if (_button != null && GodotObject.IsInstanceValid(_button)) _button.QueueFree();
        _button = new Button
        {
            Name = _name + "PageButton",
            TopLevel = true,
            ToggleMode = true,
            CustomMinimumSize = new Vector2(Size, Size),
            Size = new Vector2(Size, Size),
            FocusMode = Control.FocusModeEnum.None,
        };
        Ui.StyleToggle(_button);
        _looked = false;
        CopyCategoryLook(_button);
        if (Text == null) _pic = PriorityIcons.TileIcon(_button, _icon(), 8);
        else AddIconAndText(_button);
        Button b = _button;
        b.Pressed += () =>
        {
            _toggle();
            b.SetPressedNoSignal(_isOpen());   // green only while the window is open
        };
        select.AddChild(b);
        if (_status != null && GodotObject.IsInstanceValid(_status)) _status.QueueFree();
        _status = null;
        _statusBox = null;
        if (Status != null)
        {
            _status = new PanelContainer { TopLevel = true, MouseFilter = Control.MouseFilterEnum.Ignore };
            _statusText = new Label
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                SizeFlagsVertical = Control.SizeFlags.ExpandFill,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _status.AddChild(_statusText);
            select.AddChild(_status);
        }
        _follow.Clear();
        _follow.Watch(select);
        _follow.Watch(Looks(select));   // its buttons, laid out again
        if (Text != null || Right) _follow.Watch(Beside(select));
    }

    // Icon and words, centred (drawn as children: the game's box keeps a wide margin that shrinks a button's own icon).
    void AddIconAndText(Button b)
    {
        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
        row.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        row.AddThemeConstantOverride("separation", 6);
        _pic = new TextureRect
        {
            Texture = _icon(),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(20, 20),
        };
        row.AddChild(_pic);
        row.AddChild(new Label { Text = Text, VerticalAlignment = VerticalAlignment.Center, MouseFilter = Control.MouseFilterEnum.Ignore });
        b.AddChild(row);
        _row = row;
    }

    // The category buttons' own look (BaseCategoryButton's NormalStyleBox, SelectedStyleBox and hover boxes);
    // if they can't be found the button keeps MeowCore's grey / green tile look.
    void CopyCategoryLook(Button b)
    {
        if (_select == null || Looks(_select) is not { } box) return;
        foreach (Node cat in box.GetChildren())
        {
            if (Hidden.Get(cat, "NormalStyleBox") is not StyleBox normal) continue;
            if (Hidden.Get(cat, "SelectedStyleBox") is not StyleBox selected) return;
            StyleBox hover = Hidden.Get(cat, "HoverStyle") as StyleBox ?? normal;
            b.AddThemeStyleboxOverride("normal", normal);
            b.AddThemeStyleboxOverride("hover", hover);
            b.AddThemeStyleboxOverride("pressed", selected);
            // hovered while open: the game's own hover-pressed look if it has one, else the selected box a bit brighter
            StyleBox? hoverPressed = Hidden.Get(cat, "HoverPressedStyle") as StyleBox;
            if (hoverPressed == null || ReferenceEquals(hoverPressed, selected)) hoverPressed = Brighter(selected);
            b.AddThemeStyleboxOverride("hover_pressed", hoverPressed);
            _looked = true;
            return;
        }
    }

    // A copy of a box drawn a little lighter (for hover).
    static StyleBox Brighter(StyleBox box)
    {
        if (box.Duplicate() is not StyleBox copy) return box;
        switch (copy)
        {
            case StyleBoxTexture t: t.ModulateColor = t.ModulateColor * new Color(1.25f, 1.25f, 1.25f, 1f); break;
            case StyleBoxFlat f: f.BgColor = f.BgColor.Lightened(0.15f); break;
        }
        return copy;
    }

    void Place()
    {
        try { PlaceNow(); }
        catch (Exception ex)
        {
            if (!_logged) { _logged = true; _log($"{_name} page button failed: {ex.Message}"); }
        }
    }

    void PlaceNow()
    {
        if (_button == null || !GodotObject.IsInstanceValid(_button) || _select == null || !GodotObject.IsInstanceValid(_select)) return;
        Button b = _button;
        // while the page is hidden the button is hidden with it (it is the page's child): nothing to do
        if (!_select.IsVisibleInTree()) return;
        Control? at = Beside(_select);
        bool show = at != null && GodotObject.IsInstanceValid(at) && at.IsVisibleInTree();
        if (b.Visible != show) b.Visible = show;
        if (_status != null && GodotObject.IsInstanceValid(_status) && !show) _status.Visible = false;
        if (!show) return;

        Rect2 r = at!.GetGlobalRect();
        Vector2 size;
        if (Text == null)
        {
            float side = Math.Max(Size, r.Size.Y);   // as tall as the control, and square
            size = new Vector2(side, side);
        }
        else
        {
            Vector2 min = _row?.GetCombinedMinimumSize() ?? Vector2.Zero;
            size = new Vector2(min.X + 24, Math.Max(r.Size.Y, min.Y + 8));
        }
        if (b.Size != size) { b.CustomMinimumSize = size; b.Size = size; }
        float x = Right ? r.End.X + Gap : r.Position.X - Gap - size.X;
        b.GlobalPosition = new Vector2(x, r.Position.Y + (r.Size.Y - size.Y) / 2f);

        if (!_looked) CopyCategoryLook(b);   // the bar may have had no buttons yet when this one was made
        bool open = _isOpen();
        if (b.ButtonPressed != open) b.SetPressedNoSignal(open);
        if (_pic != null && _pic.Texture == null) _pic.Texture = _icon();
        PlaceStatus(b);
    }

    // The status box beside the button, centred on it.
    StyleBox? _statusBox;

    void PlaceStatus(Button b)
    {
        if (_status == null || !GodotObject.IsInstanceValid(_status)) return;
        var status = Status?.Invoke();
        _status.Visible = status != null;
        if (status is not { } st || _statusText == null) return;
        _statusText.Text = st.text;
        _statusText.AddThemeColorOverride("font_color", st.color);
        if (_statusBox == null && b.GetThemeStylebox("normal").Duplicate() is StyleBox box)
        {
            // the same box as the button, without its inner margins (they made the box taller than the button)
            box.ContentMarginLeft = box.ContentMarginRight = box.ContentMarginTop = box.ContentMarginBottom = 0;
            _statusBox = box;
            _status.AddThemeStyleboxOverride("panel", box);
        }
        // exactly as tall as the button, a little wider than its words (at least 48, so On and Off match)
        var size = new Vector2(Math.Max(48, _statusText.GetCombinedMinimumSize().X + 20), b.Size.Y);
        _status.CustomMinimumSize = size;
        _status.Size = size;
        float x = Right ? b.GlobalPosition.X + b.Size.X + Gap : b.GlobalPosition.X - Gap - size.X;
        _status.GlobalPosition = new Vector2(x, b.GlobalPosition.Y);   // top and bottom level with the button
    }
}
