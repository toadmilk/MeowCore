using System;
using System.Collections.Generic;
using Godot;

namespace Meowcore;

/// <summary>
/// The header of a priority list: an on/off checkbox, a dropdown of ways to sort, and a Reset button.
/// Put a <see cref="PriorityIcons"/> under it for the custom order.
/// </summary>
public static class PriorityRow
{
    /// <param name="label">The checkbox's text.</param>
    /// <param name="on">Whether the checkbox starts ticked.</param>
    /// <param name="setOn">Runs when the checkbox changes.</param>
    /// <param name="sorts">The dropdown's choices (none: no dropdown).</param>
    /// <param name="selected">The dropdown's starting choice.</param>
    /// <param name="pick">Runs when the dropdown changes.</param>
    /// <param name="reset">Puts the list back to its defaults (null: no Reset button); the panel is redrawn after.</param>
    /// <param name="saved">Runs after every change.</param>
    /// <param name="redraw">Redraws the panel.</param>
    /// <param name="tooltip">What each choice in the dropdown does.</param>
    /// <param name="checkWidth">The checkbox's width, so rows above each other line up (0: as wide as its text).</param>
    public static HBoxContainer Make(string label, bool on, Action<bool> setOn,
        IReadOnlyList<string> sorts, int selected, Action<int> pick,
        Action? reset, Action saved, Action redraw, string? tooltip = null, int checkWidth = 0)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        BaseButton check = Ui.Check(label, on, v => { setOn(v); saved(); });
        check.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        if (checkWidth > 0) check.CustomMinimumSize = new Vector2(checkWidth, check.CustomMinimumSize.Y);
        row.AddChild(check);
        if (sorts.Count > 0)
        {
            var dropdown = new OptionButton { TooltipText = tooltip ?? "" };
            foreach (string s in sorts) dropdown.AddItem(s);
            dropdown.Selected = Math.Clamp(selected, 0, sorts.Count - 1);
            dropdown.ItemSelected += i => { pick((int)i); saved(); };
            row.AddChild(dropdown);
        }
        if (reset != null) row.AddChild(Ui.Btn("Reset", () => { reset(); saved(); redraw(); }));
        return row;
    }
}
