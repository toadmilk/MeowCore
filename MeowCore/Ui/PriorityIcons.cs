using System;
using System.Collections.Generic;
using Godot;

namespace Meowcore;

/// <summary>
/// A priority list shown as rows of icon tiles (first tile = highest priority). Drag a tile onto another to move it
/// there; click a tile to switch it off (grey) or on (green). The order and the off list are the caller's id lists,
/// changed in place; <c>changed</c> runs after every change.
/// Dragging is done by hand from the tiles' own input (a press gives the tile the mouse until it is released),
/// so it needs no Godot script class.
/// </summary>
public sealed class PriorityIcons
{
    public sealed record Entry(string Id, Texture2D? Icon, string Tooltip, bool Dim = false);

    /// <summary>The note that explains the icons, for under or beside them.</summary>
    public const string HowTo = "First icon = highest priority. Drag icons to reorder, click one to turn it off.";

    const float DragStart = 6f;   // pixels the mouse moves before a press becomes a drag

    readonly List<string> _order, _disabled;
    readonly Func<string, Entry?> _entry;
    readonly Action _changed;
    readonly int _tile;
    readonly bool _reorder, _locked;
    readonly Container _grid;
    readonly List<(string id, Button tile)> _tiles = new();

    // the press being handled
    int _pressed = -1;
    Vector2 _pressAt;
    bool _dragging;
    TextureRect? _ghost;

    public PriorityIcons(List<string> order, List<string> disabled, Func<string, Entry?> entry, Action changed, int columns = 10, int tileSize = 48, bool reorder = true, int gap = 4, bool locked = false)
    {
        _reorder = reorder;   // false: click only (the order doesn't matter)
        _locked = locked;     // true: nothing can be clicked (the tooltips still show)
        _order = order;
        _disabled = disabled;
        _entry = entry;
        _changed = changed;
        _tile = tileSize;
        // columns 0: as many a row as fit in the width it is given, then the next row
        _grid = columns > 0
            ? new GridContainer { Columns = columns, SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin }
            : new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _grid.AddThemeConstantOverride("h_separation", gap);
        _grid.AddThemeConstantOverride("v_separation", gap);
        Build();
    }

    public Control Root => _grid;

    void Build()
    {
        foreach (Node old in _grid.GetChildren()) { _grid.RemoveChild(old); old.QueueFree(); }
        _tiles.Clear();
        foreach (string id in _order)
        {
            if (_entry(id) is not { } e) continue;
            var tile = new Button
            {
                ToggleMode = true, ButtonPressed = !_disabled.Contains(id),
                CustomMinimumSize = new Vector2(_tile, _tile),
            }.Tip(e.Tooltip);
            Ui.StyleToggle(tile);
            TextureRect pic = TileIcon(tile, e.Icon);
            if (e.Dim) pic.Modulate = new Color(1, 1, 1, 0.45f);
            int index = _tiles.Count;
            tile.GuiInput += ev => OnTileInput(index, tile, ev);
            _grid.AddChild(tile);
            _tiles.Add((id, tile));
        }
    }

    /// <summary>The picture on a tile, filling it but for a small edge. Drawn as a child of the button rather than
    /// as the button's own icon, because the button's style keeps a wide margin that shrinks the icon to a speck.</summary>
    public static TextureRect TileIcon(Button tile, Texture2D? icon, int edge = 3)
    {
        var pic = new TextureRect
        {
            Texture = icon,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        pic.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        pic.OffsetLeft = pic.OffsetTop = edge;
        pic.OffsetRight = pic.OffsetBottom = -edge;
        tile.AddChild(pic);
        return pic;
    }

    // All mouse handling is ours (the event is accepted before the button sees it), so the button never toggles itself.
    void OnTileInput(int index, Button tile, InputEvent ev)
    {
        switch (ev)
        {
            case InputEventMouseButton { ButtonIndex: MouseButton.Left } mb:
                tile.AcceptEvent();
                if (_locked) break;
                if (mb.Pressed)
                {
                    _pressed = index;
                    _pressAt = mb.GlobalPosition;
                    _dragging = false;
                }
                else if (_pressed == index)
                {
                    if (_dragging) Drop(index, mb.GlobalPosition);
                    else Toggle(index);
                    EndPress();
                }
                break;

            case InputEventMouseMotion mm when _pressed == index:
                tile.AcceptEvent();
                if (!_dragging && _reorder && mm.GlobalPosition.DistanceTo(_pressAt) >= DragStart) StartDrag(tile);
                if (_dragging && _ghost != null) _ghost.GlobalPosition = mm.GlobalPosition - _ghost.Size / 2;
                break;
        }
    }

    void Toggle(int index)
    {
        string id = _tiles[index].id;
        bool on = _disabled.Contains(id);
        _disabled.Remove(id);
        if (!on) _disabled.Add(id);
        _tiles[index].tile.SetPressedNoSignal(on);
        _changed();
    }

    void StartDrag(Button tile)
    {
        _dragging = true;
        tile.Modulate = new Color(1, 1, 1, 0.35f);   // the tile being moved
        _ghost = new TextureRect
        {
            Texture = _pressed >= 0 && _pressed < _tiles.Count ? _entry(_tiles[_pressed].id)?.Icon : null,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Size = new Vector2(_tile, _tile) * 0.8f,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            TopLevel = true,
            ZIndex = 100,
        };
        _grid.AddChild(_ghost);
    }

    // Move the dragged tile to where the tile under the mouse is (the ones in between shift over by one).
    void Drop(int from, Vector2 at)
    {
        int to = -1;
        for (int i = 0; i < _tiles.Count; i++)
            if (_tiles[i].tile.GetGlobalRect().HasPoint(at)) { to = i; break; }
        if (to < 0 || to == from) return;

        string id = _tiles[from].id;
        int fromAt = _order.IndexOf(id), toAt = _order.IndexOf(_tiles[to].id);
        if (fromAt < 0 || toAt < 0) return;
        _order.RemoveAt(fromAt);
        _order.Insert(toAt, id);
        _changed();
        Callable.From(Build).CallDeferred();   // not while the tile's own input is still being handled
    }

    void EndPress()
    {
        if (_pressed >= 0 && _pressed < _tiles.Count && GodotObject.IsInstanceValid(_tiles[_pressed].tile))
            _tiles[_pressed].tile.Modulate = Colors.White;
        if (_ghost != null && GodotObject.IsInstanceValid(_ghost)) _ghost.QueueFree();
        _ghost = null;
        _pressed = -1;
        _dragging = false;
    }
}
