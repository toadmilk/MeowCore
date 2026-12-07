using System;
using GamesByMalcs.Melvor2.Entities.Farming;   // FarmingCategorySelect
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowFarm;

/// <summary>
/// A Meow Farm button on the farming page, in the empty space left of the first plot type (Allotments) in the
/// game's plot type bar: grey like the game's own buttons, green while the Meow Farm window is open; a click opens or closes it.
///
/// How (game 0.11.8): the bar is FarmingCategorySelect, whose CategoryContainer (an HFlowContainer) holds one
/// FarmingCategoryButton per plot type. The game's Clear() takes every child of that container as a category
/// button, so nothing may be added to it. The button is a top-level child of FarmingCategorySelect instead
/// (shown and hidden with the bar, but outside its layout) and is moved next to the first plot type every frame.
/// Nothing in the game's own controls changes.
/// </summary>
sealed class PageButton
{
    const string ContainerPath = "PanelContainer2/VBoxContainer/MarginContainer2/CategoryContainer";
    const int Size = 50;   // smallest size; it grows to the plot type buttons' height
    const int Gap = 4;    // the same gap as between the plot type buttons

    readonly Func<Texture2D?> _icon;
    readonly Action _open;
    readonly Func<string> _tooltip;
    readonly Func<bool> _isOpen;   // the Meow Farm window is open: the button shows green
    readonly Action<string> _log;

    FarmingCategorySelect? _select;
    Control? _categories;
    Button? _button;
    TextureRect? _pic;
    int _frame, _misses;
    FarmingCategorySelect? _added;   // a plot type bar the game just added (the farming page was opened)
    bool _logged;
    bool _looked;   // the plot type buttons' look has been copied onto the button

    public PageButton(Func<Texture2D?> icon, Func<bool> on, Func<string> tooltip, Action open, Action<string> log)
    {
        _icon = icon;
        _tooltip = tooltip;
        _isOpen = on;
        _open = open;
        _log = log;
        // the game builds the farming page when it is opened: pick the bar up the moment it is added, instead of
        // waiting for the next search
        Ui.Tree.NodeAdded += n => { if (n is FarmingCategorySelect bar) _added = bar; };
    }

    /// <summary>Every frame while a character is open.</summary>
    public void Tick()
    {
        try
        {
            if (!Find()) return;
            Place();
        }
        catch (Exception ex)
        {
            if (!_logged) { _logged = true; _log($"Farming page button failed: {ex.Message}"); }
        }
    }

    /// <summary>Take the button away (the character closed).</summary>
    public void Remove()
    {
        if (_button != null && GodotObject.IsInstanceValid(_button)) _button.QueueFree();
        _button = null;
        _pic = null;
        _select = null;
        _categories = null;
    }

    // Find the plot type bar (searched for at most every second, less often after misses) and put the button on it.
    bool Find()
    {
        if (_select != null && GodotObject.IsInstanceValid(_select) && _select.IsInsideTree()
            && _button != null && GodotObject.IsInstanceValid(_button) && _button.GetParent() == _select)
            return true;

        if (_added != null && GodotObject.IsInstanceValid(_added) && _added.IsInsideTree() && _added.IsNodeReady())
        {
            _select = _added;
            _added = null;
        }
        else
        {
            if (++_frame % (60 * Math.Min(1 + _misses / 10, 5)) != 0) return false;
            _select = GameAccess.FindNode<FarmingCategorySelect>(Ui.Tree.Root);
        }
        if (_select == null) { _misses++; return false; }
        _misses = 0;
        _categories = _select.GetNodeOrNull<Control>(ContainerPath);
        if (_categories == null)
        {
            if (!_logged) { _logged = true; _log($"Farming page button: no {ContainerPath} in the plot type bar (game updated?)."); }
            _select = null;
            return false;
        }

        if (_button != null && GodotObject.IsInstanceValid(_button)) _button.QueueFree();
        _button = new Button
        {
            Name = "MeowFarmPageButton",
            TopLevel = true,
            ToggleMode = true,
            CustomMinimumSize = new Vector2(Size, Size),
            Size = new Vector2(Size, Size),
            FocusMode = Control.FocusModeEnum.None,
        };
        Ui.StyleToggle(_button);
        _looked = false;
        CopyCategoryLook(_button);
        _pic = PriorityIcons.TileIcon(_button, _icon(), 8);
        _button.Pressed += () =>
        {
            _open();
            _button.SetPressedNoSignal(_isOpen());   // green only while the window is open
        };
        _select.AddChild(_button);
        return true;
    }

    // The plot type buttons' own look: their normal box, and their selected (dark green) box for while the window
    // is open. Read from one of the game's FarmingCategoryButtons (BaseCategoryButton's NormalStyleBox and
    // SelectedStyleBox); if they can't be found the button keeps MeowCore's grey / green tile look.
    void CopyCategoryLook(Button b)
    {
        if (_categories == null) return;
        foreach (Node n in _categories.GetChildren())
        {
            if (n is not FarmingCategoryButton cat) continue;
            StyleBox? normal = Hidden(cat, "NormalStyleBox") as StyleBox;
            StyleBox? selected = Hidden(cat, "SelectedStyleBox") as StyleBox;
            StyleBox? hover = Hidden(cat, "HoverStyle") as StyleBox ?? normal;
            if (normal == null || selected == null) return;
            b.AddThemeStyleboxOverride("normal", normal);
            b.AddThemeStyleboxOverride("hover", hover!);
            b.AddThemeStyleboxOverride("pressed", selected);
            b.AddThemeStyleboxOverride("hover_pressed", selected);
            _looked = true;
            return;
        }
    }

    // A property of the game's control that isn't public (only read), looked up through its base classes.
    static object? Hidden(object target, string name)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        for (Type? t = target.GetType(); t != null; t = t.BaseType)
            if (t.GetProperty(name, flags | System.Reflection.BindingFlags.DeclaredOnly) is { } prop)
                return prop.GetValue(target);
        return null;
    }

    // Left of the leftmost plot type button, centred on it; hidden while there are none.
    void Place()
    {
        Button b = _button!;
        Control? first = null;
        if (_categories != null && GodotObject.IsInstanceValid(_categories))
            foreach (Node n in _categories.GetChildren())
                if (n is Control c && c.Visible && (first == null || c.GlobalPosition.X < first.GlobalPosition.X)) first = c;

        bool show = first != null && _select!.IsVisibleInTree();
        if (b.Visible != show) b.Visible = show;
        if (!show) return;

        Rect2 r = first!.GetGlobalRect();
        // as tall as the plot type buttons, and square
        float side = Math.Max(Size, r.Size.Y);
        var size = new Vector2(side, side);
        if (b.Size != size) { b.CustomMinimumSize = size; b.Size = size; }
        b.GlobalPosition = new Vector2(r.Position.X - Gap - side, r.Position.Y + (r.Size.Y - side) / 2f);

        if (!_looked) CopyCategoryLook(b);   // the bar may have had no buttons yet when this one was made
        bool open = _isOpen();
        if (b.ButtonPressed != open) b.SetPressedNoSignal(open);
        string tip = _tooltip();
        if (b.TooltipText != tip) b.TooltipText = tip;
        if (_pic != null && _pic.Texture == null) _pic.Texture = _icon();
    }
}
