using System;
using System.Collections.Generic;
using GamesByMalcs.Melvor2.Data.Items;
using Godot;

namespace Meowcore;

/// <summary>
/// A grid of item tiles that switch on (green) and off, as in Meow Open and Meow Sell. Locked bank items get the
/// game's padlock in the top-right corner and a slight grey; the whole grid can be dimmed (a mod switched off).
/// Tiles are built once by <see cref="SetItems"/>; after that <see cref="Refresh"/> updates their state and
/// <see cref="Filter"/> only shows or hides them, so even the full item list stays quick. Main thread only.
/// <code>
/// var grid = new ItemGrid(10, isSelected: i => sel.Contains(i.Id), onToggle: (i, on) => ...);
/// body.AddChild(grid.Root);                // or grid.Scrolled(rows: 6) for a long list
/// grid.SetItems(items);                    // when the item list changes (a character opens)
/// grid.Refresh();                          // after the selection or the bank's locks changed
/// grid.Filter(i => matches(i));            // show only some tiles
/// </code>
/// </summary>
public sealed class ItemGrid
{
    const string LockName = "MeowLock";

    readonly Func<Item, bool> _isSelected;
    readonly Action<Item, bool> _onToggle;
    readonly Func<Item, string>? _tooltip;
    readonly int _tile, _gap, _columns;
    readonly GridContainer _grid;
    readonly List<(Item item, Button tile)> _tiles = new();
    Func<Item, bool>? _filter;

    /// <param name="columns">Tiles per row.</param>
    /// <param name="isSelected">Whether a tile is on.</param>
    /// <param name="onToggle">The player switched a tile (the item, and whether it is now on).</param>
    /// <param name="tileSize">Tile width and height in pixels.</param>
    /// <param name="gap">Space between tiles in pixels.</param>
    /// <param name="tooltip">A tile's tooltip, worked out each time the mouse moves onto it (null: none).</param>
    public ItemGrid(int columns, Func<Item, bool> isSelected, Action<Item, bool> onToggle, int tileSize = 64, int gap = 6,
        Func<Item, string>? tooltip = null)
    {
        _tooltip = tooltip;
        _columns = columns;
        _isSelected = isSelected;
        _onToggle = onToggle;
        _tile = tileSize;
        _gap = gap;
        _grid = new GridContainer { Columns = columns, SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin };
        _grid.AddThemeConstantOverride("h_separation", gap);
        _grid.AddThemeConstantOverride("v_separation", gap);
    }

    /// <summary>The grid itself, to add to a window (it grows with its tiles).</summary>
    public GridContainer Root => _grid;

    /// <summary>The grid inside a scroll area <paramref name="rows"/> tiles high (vertical scrolling only),
    /// for lists too long to show whole. Add the returned control instead of <see cref="Root"/>.</summary>
    public ScrollContainer Scrolled(int rows)
    {
        var scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.ShowAlways,
            CustomMinimumSize = new Vector2(_columns * (_tile + _gap) - _gap + 14, rows * (_tile + _gap) - _gap),
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin,
        };
        scroll.AddChild(_grid);
        return scroll;
    }

    /// <summary>How many tiles the filter lets through.</summary>
    public int ShownCount { get; private set; }

    /// <summary>Dim the tiles (the mod is switched off) or show them normally.</summary>
    public bool Dimmed
    {
        set { if (GodotObject.IsInstanceValid(_grid)) _grid.Modulate = new Color(1, 1, 1, value ? 0.6f : 1f); }
    }

    /// <summary>Replace the tiles with one per item, in this order.</summary>
    public void SetItems(IEnumerable<Item> items)
    {
        if (!GodotObject.IsInstanceValid(_grid)) return;
        // take the old tiles out now (not only at the end of the frame), so the window fits the new ones
        foreach (Node old in _grid.GetChildren()) { _grid.RemoveChild(old); old.QueueFree(); }
        _tiles.Clear();

        foreach (Item item in items)
        {
            Item captured = item;
            var tile = new Button
            {
                Icon = item.Icon, ExpandIcon = true, IconAlignment = HorizontalAlignment.Center,
                ToggleMode = true, ButtonPressed = _isSelected(item),
                CustomMinimumSize = new Vector2(_tile, _tile),
            };
            tile.AddThemeConstantOverride("icon_max_width", _tile * 44 / 64);
            Ui.StyleToggle(tile);
            tile.Toggled += on => _onToggle(captured, on);
            if (_tooltip != null) tile.MouseEntered += () => tile.TooltipText = _tooltip(captured);   // fresh bank counts
            _grid.AddChild(tile);
            _tiles.Add((item, tile));
        }
        Refresh();
    }

    /// <summary>Bring every tile up to date: on/off, padlock, filter.</summary>
    public void Refresh()
    {
        if (!GodotObject.IsInstanceValid(_grid)) return;
        HashSet<Item> locked = GameBank.LockedItems();   // one pass over the bank, not one per tile
        int shown = 0;
        foreach (var (item, tile) in _tiles)
        {
            if (!GodotObject.IsInstanceValid(tile)) continue;
            bool on = _isSelected(item);
            if (tile.ButtonPressed != on) tile.SetPressedNoSignal(on);

            bool isLocked = locked.Contains(item);
            Node? badge = tile.GetNodeOrNull(LockName);
            if (isLocked && badge == null)
            {
                Control b = Ui.LockBadge();
                b.Name = LockName;
                tile.AddChild(b);
            }
            else if (!isLocked && badge != null) { tile.RemoveChild(badge); badge.QueueFree(); }
            tile.Modulate = isLocked ? new Color(0.85f, 0.85f, 0.85f) : Colors.White;

            bool visible = _filter == null || _filter(item);
            if (tile.Visible != visible) tile.Visible = visible;
            if (visible) shown++;
        }
        ShownCount = shown;
    }

    /// <summary>Show only the tiles <paramref name="visible"/> accepts (null = all of them).</summary>
    public void Filter(Func<Item, bool>? visible)
    {
        _filter = visible;
        Refresh();
    }
}
