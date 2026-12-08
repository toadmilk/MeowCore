using System;
using System.Reflection;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.EventLog;
using Godot;
using MelvorModLoader;

namespace Meowcore;

/// <summary>
/// Puts one row, "Meow Core", into the game's own Recent Events filter ("Event Filtering": Skill
/// Level Up, ..., Item Lost due to Bank Full). It shows or hides every entry any MeowCore mod posts through
/// <see cref="RecentEvents"/>, the same way the game's rows do.
///
/// How (game 0.11.8): the game filters by category. EventLogManager.ToggleEventFilter(category, on) keeps a set
/// of hidden categories (saved with the character) and every entry view hides itself while
/// IsEventCategoryFiltered(entry.Category) is true. MeowCore's entries all report one category number of their
/// own, far above the game's eight (<see cref="Category"/>). So the row hides and shows MeowCore entries already
/// in the list as well as new ones. The row is a copy of the game's "Item Lost due to Bank Full" check box
/// (EventLogView.ItemLostBankFull), without its signal connections or tooltip, placed right under it.
/// </summary>
public static class EventFilter
{
    /// <summary>The row's text.</summary>
    public const string RowText = "Meow Core";
    const string RowName = "MeowcoreFilter";

    static Node? s_view;           // the game's EventLogView, found once
    static BaseButton? s_template; // its "Item Lost due to Bank Full" row
    static BaseButton? s_row;      // the row MeowCore added
    static bool s_logged, s_errorLogged;
    static Game? s_migrated;       // the character whose old per-mod setting was carried over

    /// <summary>The category number every MeowCore entry uses: stable across sessions.</summary>
    public static readonly EventLogEntryTypeEnum Category = CategoryFor("MeowCore");

    // FNV-1a: the same number every run (string.GetHashCode is not)
    static EventLogEntryTypeEnum CategoryFor(string key)
    {
        uint h = 2166136261;
        foreach (char c in key) { h ^= c; h *= 16777619; }
        return (EventLogEntryTypeEnum)(1000 + (int)(h % 1_000_000));
    }

    /// <summary>Whether the player has hidden MeowCore's entries.</summary>
    public static bool IsHidden(Game game) => game.EventLog.IsEventCategoryFiltered(Category);

    // The previous version had one row (and category) per mod, keyed by its title. A character that had one of
    // those unticked starts with the new row unticked; the old numbers are taken out of the save's filter set.
    static void Migrate(Game game)
    {
        if (ReferenceEquals(s_migrated, game)) return;
        s_migrated = game;
        foreach (string source in MeowcoreApi.EventSources)
        {
            EventLogEntryTypeEnum old = CategoryFor(source);
            if (!game.EventLog.IsEventCategoryFiltered(old)) continue;
            game.EventLog.ToggleEventFilter(old, false);
            if (!IsHidden(game)) game.EventLog.ToggleEventFilter(Category, true);
        }
    }

    /// <summary>The game's row this copies, or the copy: when one is removed, the row is looked after again.</summary>
    internal static bool Owns(Node n) => ReferenceEquals(n, s_template) || ReferenceEquals(n, s_row);

    // Called by MeowCore when a character opened or the event log was (re)built: add the row if missing, keep its tick right.
    internal static void Tick(Game game)
    {
        if (MeowcoreApi.EventSources.Count == 0) return;   // no MeowCore mod posts anything
        try
        {
            Migrate(game);

            // The scene-tree search runs only until the panel is found (then only if it is freed and rebuilt).
            if (s_template == null || !GodotObject.IsInstanceValid(s_template) || !s_template.IsInsideTree())
            {
                s_template = null;
                if (s_view == null || !GodotObject.IsInstanceValid(s_view) || !s_view.IsInsideTree())
                {
                    s_view = GameAccess.FindNode<EventLogView>(Ui.Tree.Root);
                    if (s_view == null) return;
                }
                s_template = Template(s_view);
                if (s_template == null) { s_view = null; return; }
            }

            BaseButton template = s_template;
            if (template.GetParent() is not Node list) return;
            bool shown = !IsHidden(game);

            if (list.GetNodeOrNull(RowName) is BaseButton existing)
            {
                s_row = existing;
                if (existing.ButtonPressed != shown) existing.SetPressedNoSignal(shown);   // another character, say
                return;
            }

            // a copy of the game's row: same font, size and check box; no signal connections, no tooltip
            if (template.Duplicate(0) is not BaseButton row) return;
            row.Name = RowName;
            if (row is Button b) b.Text = RowText;
            NoTooltips(row);
            row.SetPressedNoSignal(shown);
            row.Toggled += on => GameAccess.CurrentGame?.EventLog.ToggleEventFilter(Category, !on);
            list.AddChild(row);
            s_row = row;
            list.MoveChild(row, Math.Min(template.GetIndex() + 1, list.GetChildCount() - 1));

            // rows from the previous version (one per mod), if this panel still has them
            foreach (Node old in list.GetChildren())
                if (old != row && old.Name.ToString().StartsWith(RowName + "_")) { list.RemoveChild(old); old.QueueFree(); }

            if (!s_logged)
            {
                s_logged = true;
                MeowcoreApi.Log($"Event filter row added after {template.GetPath()}");
            }
        }
        catch (Exception ex)
        {
            if (!s_errorLogged) { s_errorLogged = true; MeowcoreApi.Log($"Event filter: could not add the row ({ex.GetBaseException().Message})."); }
            s_view = null;
            s_template = null;
        }
    }

    static void NoTooltips(Node n)
    {
        if (n is Control c) c.TooltipText = "";
        foreach (Node child in n.GetChildren()) NoTooltips(child);
    }

    // EventLogView.ItemLostBankFull (the last of the game's rows), else the row with that text.
    static BaseButton? Template(Node view)
    {
        const BindingFlags I = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        if (view.GetType().GetProperty("ItemLostBankFull", I)?.GetValue(view) is BaseButton b && GodotObject.IsInstanceValid(b)) return b;
        return FindButton(view, "Item Lost due to Bank Full");
    }

    static BaseButton? FindButton(Node root, string text)
    {
        foreach (Node c in root.GetChildren())
        {
            if (c is Button btn && btn.Text.Trim() == text) return btn;
            BaseButton? deeper = FindButton(c, text);
            if (deeper != null) return deeper;
        }
        return null;
    }
}
