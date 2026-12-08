using System;
using System.Collections.Generic;
using Godot;

namespace Meowcore;

/// <summary>
/// Lets the player drag items (panels, rows) onto each other to change their order. Each item has a handle (its
/// title, say) to grab. The order is the caller's id list, changed in place; <c>moved</c> runs after a move, at the
/// end of the frame (redraw the items there).
/// </summary>
public sealed class DragReorder
{
    const float DragStart = 6f;   // pixels the mouse moves before a press becomes a drag

    readonly List<string> _order;
    readonly Action _moved;
    readonly List<(string id, Control item)> _items = new();
    int _pressed = -1;
    Vector2 _pressAt;
    bool _dragging;

    public DragReorder(List<string> order, Action moved)
    {
        _order = order;
        _moved = moved;
    }

    /// <summary>An item, grabbed by <paramref name="handle"/> (the item itself, or a part of it).</summary>
    public void Add(string id, Control item, Control handle)
    {
        int index = _items.Count;
        _items.Add((id, item));
        handle.MouseFilter = Control.MouseFilterEnum.Stop;
        handle.MouseDefaultCursorShape = Control.CursorShape.Move;
        handle.GuiInput += ev => OnInput(index, handle, ev);
    }

    void OnInput(int index, Control handle, InputEvent ev)
    {
        switch (ev)
        {
            case InputEventMouseButton { ButtonIndex: MouseButton.Left } mb:
                handle.AcceptEvent();
                if (mb.Pressed) { _pressed = index; _pressAt = mb.GlobalPosition; _dragging = false; }
                else if (_pressed == index)
                {
                    if (_dragging) Drop(index, mb.GlobalPosition);
                    End();
                }
                break;
            case InputEventMouseMotion mm when _pressed == index:
                handle.AcceptEvent();
                if (!_dragging && mm.GlobalPosition.DistanceTo(_pressAt) >= DragStart)
                {
                    _dragging = true;
                    _items[index].item.Modulate = new Color(1, 1, 1, 0.5f);   // the one being moved
                }
                break;
        }
    }

    // Move the dragged item to where the item under the mouse is (the ones in between shift over by one).
    void Drop(int from, Vector2 at)
    {
        int to = _items.FindIndex(x => GodotObject.IsInstanceValid(x.item) && x.item.GetGlobalRect().HasPoint(at));
        if (to < 0 || to == from) return;
        string id = _items[from].id;
        int fromAt = _order.IndexOf(id), toAt = _order.IndexOf(_items[to].id);
        if (fromAt < 0 || toAt < 0) return;
        _order.RemoveAt(fromAt);
        _order.Insert(toAt, id);
        Callable.From(_moved).CallDeferred();   // not while the handle's own input is still being handled
    }

    void End()
    {
        if (_pressed >= 0 && _pressed < _items.Count && GodotObject.IsInstanceValid(_items[_pressed].item))
            _items[_pressed].item.Modulate = Colors.White;
        _pressed = -1;
        _dragging = false;
    }
}
