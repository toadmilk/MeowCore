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
    /// <param name="sorts">The dropdown's choices (none: no dropdown).</param>
    /// <param name="reset">Puts the list back to its defaults (null: no Reset button); the panel is redrawn after.</param>
    public static HBoxContainer Make(string label, bool on, Action<bool> setOn,
        IReadOnlyList<string> sorts, int selected, Action<int> pick,
        Action? reset, Action saved, Action redraw)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        BaseButton check = Ui.Check(label, on, v => { setOn(v); saved(); });
        check.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(check);
        if (sorts.Count > 0)
        {
            var dropdown = new OptionButton();
            foreach (string s in sorts) dropdown.AddItem(s);
            dropdown.Selected = Math.Clamp(selected, 0, sorts.Count - 1);
            dropdown.ItemSelected += i => { pick((int)i); saved(); };
            row.AddChild(dropdown);
        }
        if (reset != null) row.AddChild(Ui.Btn("Reset", () => { reset(); saved(); redraw(); }));
        return row;
    }
}
