using System;
using System.Runtime.CompilerServices;
using GamesByMalcs.Melvor2.Tooltips;
using Godot;

namespace Meowcore;

/// <summary>
/// Tooltips shown with the game's own tooltip (its TextTooltip, as on the farming page's Wine estimate), so they look,
/// wrap and follow the mouse the same way. <c>control.Tip("text")</c> sets one. Main thread only.
/// </summary>
public static class GameTips
{
    sealed class Entry { public Func<string?> Text = () => null; }

    static readonly ConditionalWeakTable<Control, Entry> s_tips = new();
    static CanvasLayer? s_layer;
    static TextTooltip? s_tooltip;   // one for every control: only one shows at a time
    static bool s_failed;

    /// <summary>Sets the control's tooltip (empty: none). Returns the control.</summary>
    public static T Tip<T>(this T control, string? text) where T : Control => control.Tip(() => text);

    /// <summary>The same, with the text worked out each time the mouse moves onto the control.</summary>
    public static T Tip<T>(this T control, Func<string?> text) where T : Control
    {
        control.TooltipText = "";
        Hook(control).Text = text;
        return control;
    }

    /// <summary>The kit's own window buttons (Tour, Help) and anything else with a tooltip under <paramref name="root"/>.</summary>
    internal static void HookAll(Node root)
    {
        foreach (Node n in root.GetChildren())
        {
            if (n is Control c && (c is BaseButton || c.TooltipText.Length > 0)) Hook(c);
            HookAll(n);
        }
    }

    static Entry Hook(Control control)
    {
        if (s_tips.TryGetValue(control, out Entry? entry)) return entry;
        entry = new Entry();
        s_tips.Add(control, entry);
        Entry captured = entry;
        control.MouseEntered += () => Show(control, captured);
        control.MouseExited += Hide;   // also raised when the control is hidden or removed under the mouse
        return entry;
    }

    static void Show(Control control, Entry entry)
    {
        // the kit sets Godot's own tooltip text: take it over, so it isn't shown twice
        if (!s_failed && control.TooltipText is { Length: > 0 } set)
        {
            entry.Text = () => set;
            control.TooltipText = "";
        }
        if (entry.Text() is not { Length: > 0 } text) return;
        if (Tooltip() is not { } tooltip) { control.TooltipText = text; return; }   // Godot shows it instead
        tooltip.ClearContent();
        tooltip.SetContent(text.Replace("[", "[lb]"));   // plain text: no BBCode
        s_layer!.ProcessMode = Node.ProcessModeEnum.Inherit;
        tooltip.ShowForTarget(control, false, false, 0);
    }

    static void Hide()
    {
        if (!GodotObject.IsInstanceValid(s_tooltip)) return;
        s_tooltip!.SetHidden(false);
        s_layer!.ProcessMode = Node.ProcessModeEnum.Disabled;   // it only follows the mouse while it's shown
    }

    static TextTooltip? Tooltip()
    {
        if (GodotObject.IsInstanceValid(s_tooltip)) return s_tooltip;
        if (s_failed) return null;
        try
        {
            var tooltip = ResourceLoader.Load<PackedScene>(TextTooltip.ScenePath).Instantiate<TextTooltip>();
            s_layer = new CanvasLayer { Layer = 128, Name = "MeowTooltip" };   // above every window (they use up to 127)
            s_layer.AddChild(tooltip);
            Ui.Tree.Root.AddChild(s_layer);
            return s_tooltip = tooltip;
        }
        catch (Exception e)
        {
            s_failed = true;
            MeowcoreApi.Log("Game tooltip not available, using plain ones: " + e.Message);
            return null;
        }
    }
}
