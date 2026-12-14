using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Data.Items;
using GamesByMalcs.Melvor2.EventLog;
using Godot;

namespace Meowcore;

/// <summary>
/// Posts entries to the game's Recent Events list (the bell in the top bar), the same list the game uses for
/// "New Item Found", level ups and so on. Part of Meowcore: feature mods call it through their reference.
///
/// <code>
/// // on the main thread (ctx.Frame, a button press), with the open character's game:
/// RecentEvents.Post(game, "Meow Open", "5x Bird Nest opened", nest.Icon,
///                   items: new[] { (egg, 3L), (feather, 12L) }, log: ctx.Log);
/// </code>
///
/// Returns false when the game refused the entry (logged through <c>log</c>); show your own notice then.
///
/// How it works (game 0.11.8): the game's entries all derive from the public abstract
/// <see cref="EventLogEntry"/> (protected ctor taking the icon; abstract EventTitle and GetDescription), and
/// <see cref="EventLogManager.LogEvent"/> inserts any IEventLogEntry at the top of the list. The description is
/// shown in a RichTextLabel, so it is BBCode: the game itself writes item icons as
/// <c>[img height=1.25em]res://...png[/img]</c>. Recent Events are not written to the save file
/// (EventLogManager.WriteTo stores only the filter settings), so mod entries cannot affect saves.
/// </summary>
public static class RecentEvents
{
    /// <summary>Adds an entry. <paramref name="text"/> is BBCode (use <see cref="Escape"/> for plain text);
    /// <paramref name="items"/> are listed under it with their icons, followed by "and N more" when
    /// <paramref name="more"/> is above zero.</summary>
    /// <remarks>All MeowCore entries share one row in the game's own "Event Filtering" list, "MeowCore
    /// notifications" (see <see cref="EventFilter"/>). Entries the player filters out are still added but hidden,
    /// like the game's own, and show again when ticked.</remarks>
    public static bool Post(Game game, string title, string text, Texture2D? icon = null,
                            IEnumerable<(Item item, long qty)>? items = null, int more = 0, Action<string>? log = null)
    {
        if (!MainThread.IsCurrent)   // the game's thread (offline catch-up): shown once it ends
        {
            MainThread.Post(() => Post(game, title, text, icon, items, more, log));
            return true;
        }
        MeowcoreApi.NoteEventSource(title);
        try
        {
            string description = text;
            string list = items == null ? "" : ItemList(items);
            if (list.Length > 0) description += "\n" + list + (more > 0 ? $", and {more:N0} more" : "");
            game.EventLog.LogEvent(new ModEventLogEntry(title, description, icon));   // the title is a plain Label
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"Recent Events: could not add an entry ({ex.GetBaseException().Message}).");
            return false;
        }
    }

    /// <summary>A one-line notice: <paramref name="icon"/> inline before the plain <paramref name="text"/>, in Recent
    /// Events, or a toast if the game refused it.</summary>
    public static void Notice(Game game, string title, string text, Texture2D? icon, Action<string>? log = null)
    {
        if (!Post(game, title, Icon(icon) + Escape(text), icon, log: log)) Ui.Toast(text, icon);
    }

    /// <summary>"[icon] <b>1,234x</b> Name" for each item, comma separated, as BBCode.</summary>
    public static string ItemList(IEnumerable<(Item item, long qty)> items) =>
        string.Join(", ", items.Select(x => $"{ItemIcon(x.item)}{Count(x.item, x.qty)}"));

    /// <summary>"<b>1,234x</b> Name" as BBCode: the quantity in bold, the name escaped.</summary>
    public static string Count(Item item, long qty) => $"[b]{qty:N0}x[/b] {Escape(ItemText.Name(item, qty))}";

    /// <summary>The item's icon inline, sized like the game's own entries ("" if it has none).</summary>
    public static string ItemIcon(Item item) => Icon(item.Icon);

    /// <summary>Any texture inline (a currency's icon, say), sized like the game's own entries ("" if null or
    /// not loaded from a file). A no-break space follows it. The label can still wrap right after an inline image,
    /// so put an icon at the start of a line where that matters.</summary>
    public static string Icon(Texture2D? texture)
    {
        string? path = texture?.ResourcePath;
        return string.IsNullOrEmpty(path) ? "" : $"[img height=1.25em]{path}[/img]\u00A0";
    }

    /// <summary>Makes plain text safe for BBCode ("[" becomes the [lb] tag).</summary>
    public static string Escape(string text) => text.Replace("[", "[lb]");

    /// <summary>An entry with a fixed title, description and icon, in MeowCore's own category
    /// (<see cref="EventFilter.Category"/>), so the "Meow Core" filter row hides it.</summary>
    public sealed class ModEventLogEntry : EventLogEntry
    {
        readonly string _title;
        readonly string _description;

        public ModEventLogEntry(string title, string description, Texture2D? icon) : base(icon!)
        {
            _title = title;
            _description = description;
            Category = EventFilter.Category;
        }

        public override string EventTitle => _title;
        public override string GetDescription() => _description;
        public override EventLogEntryTypeEnum Category { get; }
    }
}
