using System;
using System.Collections.Generic;
using Godot;

namespace Meowcore;

/// <summary>
/// A window's check boxes, each tied to a setting, so they can all be set from the settings again when the window
/// reopens (another character's settings, or a switch changed elsewhere).
/// </summary>
public sealed class CheckBoxes
{
    readonly List<(BaseButton box, Func<bool> get)> _boxes = new();

    /// <summary>A kit check box showing <paramref name="get"/>, centred in its row.</summary>
    public Control Add(string label, Func<bool> get, Action<bool> changed)
    {
        BaseButton box = Ui.Check(label, get(), changed);
        box.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _boxes.Add((box, get));
        return box;
    }

    /// <summary>Forget the boxes (the window is being built again).</summary>
    public void Clear() => _boxes.Clear();

    /// <summary>Every box set from its setting again.</summary>
    public void Refresh()
    {
        foreach (var (box, get) in _boxes)
            if (GodotObject.IsInstanceValid(box)) box.SetPressedNoSignal(get());
    }
}
