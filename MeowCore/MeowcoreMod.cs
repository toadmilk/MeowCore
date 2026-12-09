using System;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.CustomControls;   // BaseButtonContainer, PanelButtonContainer: the top-bar entries
using GamesByMalcs.Melvor2.EventLog;         // EventLogView
using GamesByMalcs.Melvor2.GameMenus;        // GameView
using Godot;
using MelvorModLoader;

namespace Meowcore;

/// <summary>
/// MeowCore itself: the "MeowCore" entry in the game's top bar (a copy of the Guide entry, with the cat icon), the
/// MeowCore menu, which lists the features registered through <see cref="MeowcoreApi"/>, and the mods' rows in the
/// game's Recent Events filter (<see cref="EventFilter"/>).
/// </summary>
public class MeowcoreMod : IMod
{
    ModContext _ctx = null!;
    Game? _game;
    // The top-bar entry and the Recent Events filter row are looked after only when something happened: a
    // character opened or closed, the game screen or the event log was added, one of them was removed, the copied
    // entry redrew (a script may have changed its text) or the Guide entry changed size. Nothing runs on a timer.
    volatile bool _upkeep = true;
    bool _placedLogged;

    Control? _button;   // the clickable part of the top-bar entry
    CanvasLayer? _fallbackLayer;
    IWin? _menu;

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        MeowcoreApi.Started(this);
        ctx.Frame += OnFrame;
        GameSession.Hook();
        ctx.Tree.NodeAdded += n =>
        {
            if (n is GameView view) { view.Ready += () => _upkeep = true; _upkeep = true; }   // look once it is built
            else if (n is EventLogView) _upkeep = true;
        };
        ctx.Tree.NodeRemoved += n =>
        {
            if (ReferenceEquals(n, _button) || ReferenceEquals(n, _keep?.Copy) || EventFilter.Owns(n)) _upkeep = true;
        };
        MenuKey();
    }

    // F2 opens and closes the menu. Both loaders list mod windows in their Mods menu (F1) with a key the player can
    // change there; F2 is the default. Left alone if the game
    // uses F2. A loader without that menu has no key: the top-bar entry still opens the menu.
    void MenuKey()
    {
        foreach (StringName action in InputMap.GetActions())
            foreach (InputEvent ev in InputMap.ActionGetEvents(action))
                if (ev is InputEventKey key && (key.Keycode == Key.F2 || key.PhysicalKeycode == Key.F2))
                {
                    _ctx.Log($"F2 is the game's \"{action}\" key, so the Meow Core menu has no key.");
                    return;
                }
        // looked up rather than called, so a loader that predates it still loads Meow Core
        var add = typeof(ModContext).GetMethod("AddWindow", new[] { typeof(string), typeof(Action), typeof(Key) });
        if (add != null) add.Invoke(_ctx, new object[] { "Meow Core", (Action)ToggleMenu, Key.F2 });
        else _ctx.Log("This loader has no Mods menu, so the Meow Core menu has no key; use the top-bar entry.");
    }

    void Upkeep() => _upkeep = true;

    internal void Log(string message) => _ctx.Log(message);

    // ================= frame loop =================
    void OnFrame()
    {
        MainThread.Drain();                        // work handed over from the game's background threads
        if (GameSession.Update())                  // a character opened or closed (mods were told)
        {
            _game = GameSession.Current;
            DropTables.Clear();                          // its items belonged to the character that closed
            if (_game == null) MeowcoreApi.CloseAll();   // back to the main menu
            _upkeep = true;
        }
        if (!_upkeep) return;
        _upkeep = false;

        if (_fallbackLayer != null && GodotObject.IsInstanceValid(_fallbackLayer))
            _fallbackLayer.Visible = _game != null;

        if (_game != null)
        {
            EnsureButton();
            KeepEntry();
            AlignEntry();
            EventFilter.Tick(_game);
        }
    }

    // ================= the menu =================
    void ToggleMenu()
    {
        if (_game == null) return;
        if (MeowcoreApi.AnyOpen) MeowcoreApi.CloseAll();
        else ShowMenu(recenter: true);   // from the top bar: back in the middle, in case it was dragged off screen
    }

    // recenter: from the top-bar entry, the menu opens in the middle (in case it was dragged off screen).
    // Otherwise (Back from a feature window) it opens where that window is: same top edge, same middle.
    internal void ShowMenu(bool recenter = false)
    {
        if (_game == null) return;
        Vector2? from = recenter ? null : MeowcoreApi.OpenAnchor();
        MeowcoreApi.CloseAll();                    // a feature window that is open closes (and saves)
        if (_menu is not { Valid: true }) { _menu = Ui.MakeWindow("Meow Core", 550, subtitle: "Made by toadmilk. Inspired by SEMI."); _menu.SetIcon(CatIcon()); }
        BuildMenu(_menu);
        if (recenter) _menu.Recenter();
        WinBase.NextAnchor = from;
        try { _menu.Open(); }
        finally { WinBase.NextAnchor = null; }
    }

    internal void CloseMenu()
    {
        if (_menu is { Valid: true, Visible: true }) _menu.Close();
    }

    // Rebuilt each time it opens, so statuses and new features show.
    void BuildMenu(IWin menu)
    {
        VBoxContainer body = menu.Body;
        foreach (Node old in body.GetChildren()) { body.RemoveChild(old); old.QueueFree(); }
        body.AddThemeConstantOverride("separation", 10);

        if (MeowcoreApi.Features.Count == 0)
            body.AddChild(Ui.Dim("No Meow Core mods are installed."));

        foreach (MeowcoreApi.Feature f in MeowcoreApi.Features)
        {
            var col = new VBoxContainer();
            col.AddThemeConstantOverride("separation", 6);

            MeowcoreApi.Feature feature = f;
            bool on = SafeEnabled(f) ?? true;   // green while the feature is on, grey while it is off
            Button open = Ui.Btn(f.Title, () =>
            {
                WinBase.NextAnchor = _menu?.Anchor;   // the feature's window opens where the menu is
                CloseMenu();
                try { feature.Open(); }
                finally { WinBase.NextAnchor = null; }
            }, action: on);
            open.TooltipText = "";   // no hover popup
            open.Icon = SafeIcon(f);
            open.ExpandIcon = false;
            open.Alignment = HorizontalAlignment.Left;
            open.CustomMinimumSize = new Vector2(0, 56);
            open.AddThemeConstantOverride("icon_max_width", 36);
            open.Ready += () => PadLeft(open, 8);   // icon and text a little in from the button's left edge
            col.AddChild(open);
            col.AddChild(Ui.Hint(f.Hint, 470));
            string? status = SafeStatus(f);
            if (!string.IsNullOrEmpty(status)) col.AddChild(Ui.Dim(status));

            var card = new PanelContainer { ThemeTypeVariation = "Card" };
            card.AddChild(Ui.Indent(col, 10, 4, 4, 4));   // entries sit a little in from the card's left edge
            body.AddChild(card);
        }
    }

    // Moves a button's contents right by adding to the left content margin of each of its styleboxes (copies, so
    // the shared theme is untouched). Run once it is in the tree, where it sees the styles it really uses.
    static void PadLeft(Button b, int px)
    {
        foreach (string state in new[] { "normal", "hover", "pressed", "focus", "disabled", "hover_pressed" })
        {
            if (b.GetThemeStylebox(state)?.Duplicate() is not StyleBox box) continue;
            box.ContentMarginLeft = Math.Max(box.ContentMarginLeft, 0) + px;
            b.AddThemeStyleboxOverride(state, box);
        }
    }

    Texture2D? SafeIcon(MeowcoreApi.Feature f)
    {
        try { return f.Icon?.Invoke(); }
        catch (Exception ex) { Log($"{f.Title}: icon failed ({ex.Message})"); return null; }
    }

    string? SafeStatus(MeowcoreApi.Feature f)
    {
        try { return f.Status?.Invoke(); }
        catch (Exception ex) { Log($"{f.Title}: status failed ({ex.Message})"); return null; }
    }

    bool? SafeEnabled(MeowcoreApi.Feature f)
    {
        try { return f.Enabled?.Invoke(); }
        catch (Exception ex) { Log($"{f.Title}: on/off failed ({ex.Message})"); return null; }
    }

    // ================= the cat icon =================
    // Candidates from the game's own files, best first (game 0.11.8): the cat NPC, then the paw (Hunting skill).
    static readonly string[] IconPaths = { "res://Assets/NPCs/Cat.png", "res://Assets/Icons/Hunting.png" };
    Texture2D? _icon;
    bool _iconTried;

    /// <summary>MeowCore's icon (the game's cat), or the first feature's icon if neither candidate loads.</summary>
    internal Texture2D? CatIcon()
    {
        if (_iconTried) return _icon ?? MeowcoreApi.Features.Select(SafeIcon).FirstOrDefault(t => t != null);
        _iconTried = true;
        foreach (string path in IconPaths)
        {
            bool exists = ResourceLoader.Exists(path);
            Log($"Icon candidate {path}: {(exists ? "found" : "missing")}");
            if (_icon == null && exists) _icon = GD.Load<Texture2D>(path);
        }
        Log(_icon != null ? $"Using icon {_icon.ResourcePath}" : "No cat icon found: using the first feature's icon.");
        return _icon ?? MeowcoreApi.Features.Select(SafeIcon).FirstOrDefault(t => t != null);
    }

    // ================= top-bar entry (next to Guide) =================
    // _button is the clickable part: the copied entry itself when it is a button, else a clear button laid over it.
    void EnsureButton()
    {
        if (_button != null && GodotObject.IsInstanceValid(_button) && _button.IsInsideTree()) return;
        _button = null;

        var view = GameAccess.FindGameView();
        if (view == null || !view.IsNodeReady()) return;

        // game 0.11.8: the Guide entry is the node 'TutorialButton' in the top bar's EntityOptionsContainer2
        Node? entry = FindByName(view, "TutorialButton");
        if (entry == null)
        {
            Node? guide = FindText(view, "Guide") ?? FindByName(view, "guide", "help");
            entry = guide != null ? ClimbToEntry(guide) : null;
        }

        if (entry?.GetParent() is Node row)
        {
            if (row.GetNodeOrNull("MeowcoreEntry") is Node stale) { row.RemoveChild(stale); stale.QueueFree(); }
            if (!CloneEntry(entry, row, withScripts: true) && !CloneEntry(entry, row, withScripts: false)) PlaceNextTo(entry, row);
            return;
        }

        // the game screen is built (this runs again on its Ready) and has no Guide entry: float the button
        if (_fallbackLayer == null || !GodotObject.IsInstanceValid(_fallbackLayer))
        {
            _fallbackLayer = new CanvasLayer { Layer = 105 };
            _ctx.Tree.Root.AddChild(_fallbackLayer);
        }
        Button floating = MakeEntry(null, null, null, CatIcon());
        floating.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopRight);
        floating.OffsetLeft = -110; floating.OffsetTop = 70; floating.OffsetRight = -8;
        _fallbackLayer.AddChild(floating);
        _button = floating;
        Log("Guide entry not found: the MeowCore button floats at the top right, below the top bar.");
    }

    // A copy of the Guide entry (same dark tile, icon above, label below), relabelled "MeowCore" with the cat icon.
    //
    // game 0.11.8: the Guide entry is a HeaderMilestonesButton, a PanelButtonContainer: a C# Container that draws
    // its dark tile itself (_Draw with its NormalStyle/HoverStyle...), lays out its icon and label inside the tile's
    // margins, and grows on hover. All of that is its script, so the copy keeps the scripts (withScripts): it then
    // is a real entry like the others, a direct sibling in the same row. What the Guide does when clicked is
    // hooked up by the game from outside (C# events, signal connections) and is not copied: MeowCore's menu is.
    // Without scripts (the fallback) the copy is plain nodes: no tile, so it is lined up by hand (AlignEntry).
    bool CloneEntry(Node entry, Node row, bool withScripts)
    {
        try
        {
            int flags = withScripts ? (int)(Node.DuplicateFlags.Scripts | Node.DuplicateFlags.UseInstantiation) : 0;
            if (entry.Duplicate(flags) is not Control copy) return false;
            copy.Name = withScripts ? "MeowcoreEntry" : "MeowcoreTile";
            Label? copyLabel = null;

            Texture2D? cat = CatIcon();
            Texture2D? guideIcon = null;
            int labels = 0, icons = 0;
            foreach (Node n in AllNodes(copy))
            {
                switch (n)
                {
                    case Label l when string.Equals(l.Text.Trim(), "Guide", StringComparison.OrdinalIgnoreCase):
                        l.Text = "Meow Core"; labels++; copyLabel ??= l; break;
                    case Button b when string.Equals(b.Text.Trim(), "Guide", StringComparison.OrdinalIgnoreCase):
                        b.Text = "Meow Core"; labels++; break;
                }
                if (n is Control c) { c.TooltipText = c.TooltipText.Length > 0 ? "Meow Core" : ""; }
            }
            // the icon: the TextureRect showing the guide book, else the first TextureRect with a texture
            TextureRect? iconRect = AllNodes(copy).OfType<TextureRect>().FirstOrDefault(t => t.Texture?.ResourcePath.Contains("GuideBook", StringComparison.OrdinalIgnoreCase) == true)
                                 ?? AllNodes(copy).OfType<TextureRect>().FirstOrDefault(t => t.Texture != null);
            if (iconRect != null && cat != null)
            {
                guideIcon = iconRect.Texture;
                iconRect.Texture = cat;
                iconRect.ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize;   // the cat is bigger than the book
                iconRect.StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered;
                if (iconRect.CustomMinimumSize == Vector2.Zero && iconRect.Size.X > 4) iconRect.CustomMinimumSize = iconRect.Size;
                icons++;
            }
            if (copy is Button cb && cb.Icon != null && cat != null) { guideIcon ??= cb.Icon; cb.Icon = cat; icons++; }

            // anything in the copy that looks like the Guide's own notice dot stays hidden
            foreach (Control c in AllNodes(copy).OfType<Control>())
            {
                string nm = c.Name.ToString();
                if (new[] { "Notif", "Badge", "Indicator", "Alert", "Unread", "Pip" }.Any(k => nm.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    c.Visible = false;
            }

            if (withScripts)
            {
                row.AddChild(copy);
                if (row is Container) row.MoveChild(copy, entry.GetIndex() + 1);   // right after Guide
                switch (copy)
                {
                    case BaseButtonContainer bc: bc.Pressed += ToggleMenu; _button = bc; break;
                    case BaseButton bb: bb.Pressed += ToggleMenu; _button = bb; break;
                    default: _button = AddOverlay(copy); break;
                }
                _keep = new KeepState { Copy = copy, Label = copyLabel, Icon = iconRect, IconTexture = cat, Guide = entry as Control };
                _align = null;
                Log($"MeowCore entry copied from '{entry.Name}' ({entry.GetType().Name}, with its scripts) into {row.GetPath()}: " +
                    $"{labels} label(s) renamed, {icons} icon(s) replaced (was {guideIcon?.ResourcePath ?? "none"}).");
                return true;
            }

            // The copy sits in a plain holder the size of the Guide entry, so MeowCore can line it up with the
            // Guide exactly (AlignEntry): a container would place it by its own rules, which put it higher.
            var holder = new Control { Name = "MeowcoreEntry", MouseFilter = Control.MouseFilterEnum.Ignore };
            if (entry is Control ge)
            {
                holder.SizeFlagsHorizontal = ge.SizeFlagsHorizontal;
                holder.SizeFlagsVertical = ge.SizeFlagsVertical;
                holder.CustomMinimumSize = ge.Size;
            }
            copy.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
            holder.AddChild(copy);
            row.AddChild(holder);
            if (row is Container) row.MoveChild(holder, entry.GetIndex() + 1);   // right after Guide
            else if (entry is Control ec) holder.Position = ec.Position + new Vector2(ec.Size.X + 6, 0);

            _align = new EntryAlignment
            {
                Guide = entry as Control, Holder = holder, Copy = copy, CopyLabel = copyLabel, CopyIcon = iconRect,
                GuideLabel = AllNodes(entry).OfType<Label>().FirstOrDefault(l => string.Equals(l.Text.Trim(), "Guide", StringComparison.OrdinalIgnoreCase)),
                GuideIcon = AllNodes(entry).OfType<TextureRect>().FirstOrDefault(t => t.Texture?.ResourcePath.Contains("GuideBook", StringComparison.OrdinalIgnoreCase) == true)
                         ?? AllNodes(entry).OfType<TextureRect>().FirstOrDefault(t => t.Texture != null),
            };

            if (copy is Button btn)
            {
                btn.Pressed += ToggleMenu;
                _button = btn;
            }
            else _button = AddOverlay(copy);
            _keep = new KeepState { Copy = copy, Label = copyLabel, Icon = iconRect, IconTexture = cat, Guide = entry as Control };

            Log($"MeowCore entry copied from '{entry.Name}' ({entry.GetType().Name}, plain nodes) into {row.GetPath()}: " +
                $"{labels} label(s) renamed, {icons} icon(s) replaced (was {guideIcon?.ResourcePath ?? "none"}).");
            return true;
        }
        catch (Exception ex)
        {
            Log($"Could not copy the Guide entry {(withScripts ? "with" : "without")} its scripts ({ex.GetBaseException().Message}).");
            return false;
        }
    }

    // ---- keeping the copy's text and icon ----
    // A script inside the copy (a translated label, say) may put "Guide" or the book back once it is in the tree.
    sealed class KeepState
    {
        public Control? Copy, Guide;
        public Label? Label;
        public TextureRect? Icon;
        public Texture2D? IconTexture;
        public bool Hooked;
    }
    KeepState? _keep;

    // After the copy's label or icon redrew (a script may have changed it): two property reads, and a fix-up.
    void KeepEntry()
    {
        KeepState? k = _keep;
        if (k?.Copy == null) return;
        if (!GodotObject.IsInstanceValid(k.Copy)) { _keep = null; return; }
        if (k.Label != null && GodotObject.IsInstanceValid(k.Label) && k.Label.Text != "Meow Core") k.Label.Text = "Meow Core";
        if (k.Icon != null && k.IconTexture != null && GodotObject.IsInstanceValid(k.Icon) && k.Icon.Texture != k.IconTexture) k.Icon.Texture = k.IconTexture;

        if (!k.Hooked)
        {
            k.Hooked = true;
            if (k.Label != null) k.Label.Draw += Upkeep;
            if (k.Icon != null) k.Icon.Draw += Upkeep;
        }
    }

    // ---- lining the copy up with the Guide entry ----
    sealed class EntryAlignment
    {
        public Control? Guide, Holder, Copy;
        public Label? GuideLabel, CopyLabel;
        public TextureRect? GuideIcon, CopyIcon;
        public bool Hooked;
    }
    EntryAlignment? _align;

    // After the Guide entry, the copy or their labels moved or changed size (window resized, layout settling): the copy gets
    // the Guide's size, its icon the Guide icon's size, and it is moved so its label sits level with the Guide's.
    void AlignEntry()
    {
        EntryAlignment? a = _align;
        if (a?.Guide == null || a.Holder == null || a.Copy == null) return;
        if (!GodotObject.IsInstanceValid(a.Guide) || !GodotObject.IsInstanceValid(a.Copy) || !a.Copy.IsInsideTree()) { _align = null; return; }

        if (!a.Hooked)
        {
            a.Hooked = true;
            a.Guide.ItemRectChanged += Upkeep;
            a.Copy.ItemRectChanged += Upkeep;
            if (a.GuideLabel != null) a.GuideLabel.ItemRectChanged += Upkeep;
            if (a.CopyLabel != null) a.CopyLabel.ItemRectChanged += Upkeep;
        }
        Vector2 size = a.Guide.Size;

        a.Holder.CustomMinimumSize = size;
        a.Copy.Size = size;
        if (a.GuideIcon != null && a.CopyIcon != null && GodotObject.IsInstanceValid(a.GuideIcon) && a.GuideIcon.Size.X > 1)
            a.CopyIcon.CustomMinimumSize = a.GuideIcon.Size;

        float dy = 0;
        if (a.GuideLabel != null && a.CopyLabel != null && GodotObject.IsInstanceValid(a.GuideLabel))
        {
            dy = a.GuideLabel.GlobalPosition.Y - a.CopyLabel.GlobalPosition.Y;
            if (Math.Abs(dy) > 0.5f) a.Copy.Position += new Vector2(0, dy);
        }
    }

    // A clear button over the whole entry, so a copy that is not itself a button can be clicked.
    Button AddOverlay(Control over)
    {
        var btn = new Button { Name = "MeowcoreClick", Flat = true, TooltipText = "Meow Core", FocusMode = Control.FocusModeEnum.None };
        btn.AddThemeStyleboxOverride("normal", new StyleBoxEmpty());
        btn.AddThemeStyleboxOverride("hover", new StyleBoxEmpty());
        btn.AddThemeStyleboxOverride("pressed", new StyleBoxEmpty());
        btn.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
        btn.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        btn.Pressed += ToggleMenu;
        // a hover tint like the game's own entries, on the copied tile
        btn.MouseEntered += () => over.Modulate = new Color(1.15f, 1.15f, 1.15f);
        btn.MouseExited += () => over.Modulate = Colors.White;
        over.AddChild(btn);
        return btn;
    }

    static System.Collections.Generic.IEnumerable<Node> AllNodes(Node root)
    {
        foreach (Node c in root.GetChildren())
        {
            yield return c;
            foreach (Node d in AllNodes(c)) yield return d;
        }
    }

    // Fallback when the Guide entry can't be copied: a built entry styled after it.
    void PlaceNextTo(Node entry, Node row)
    {
        Label? guideLabel = FindText(entry, "Guide") as Label ?? FindFirst<Label>(entry);
        TextureRect? guideIcon = FindFirst<TextureRect>(entry);
        Control? entryCtl = entry as Control;

        _button = MakeEntry(entryCtl, guideLabel, guideIcon, CatIcon());
        row.AddChild(_button);
        if (row is Container) row.MoveChild(_button, entry.GetIndex() + 1);          // right after Guide
        else if (entryCtl != null) _button.Position = entryCtl.Position + new Vector2(entryCtl.Size.X + 6, 0);

        if (!_placedLogged)
        {
            _placedLogged = true;
            Log($"MeowCore placed after '{entry.Name}' in {row.GetPath()}");
        }
    }

    // A top-bar entry: icon over a label, with the Guide label's font, size and colour.
    Button MakeEntry(Control? guideEntry, Label? guideLabel, TextureRect? guideIcon, Texture2D? icon)
    {
        var btn = new Button
        {
            Name = "MeowcoreEntry", Flat = true, TooltipText = "Meow Core",
            CustomMinimumSize = new Vector2(guideEntry != null ? 64 : 100, guideEntry?.Size.Y ?? 44),
        };
        if (guideEntry != null) { btn.SizeFlagsVertical = guideEntry.SizeFlagsVertical; btn.SizeFlagsHorizontal = guideEntry.SizeFlagsHorizontal; }

        var box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Alignment = BoxContainer.AlignmentMode.Center };
        box.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        box.AddThemeConstantOverride("separation", 0);
        btn.AddChild(box);

        Vector2 iconSize = guideIcon != null && guideIcon.Size.X > 4 ? guideIcon.Size : new Vector2(26, 26);
        var tex = Ui.Icon(icon, 26);
        tex.CustomMinimumSize = iconSize;
        tex.SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter;
        box.AddChild(tex);

        var label = new Label { Text = "Meow Core", HorizontalAlignment = HorizontalAlignment.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
        if (guideLabel != null) CopyLabelStyle(guideLabel, label);
        box.AddChild(label);

        btn.Pressed += ToggleMenu;
        return btn;
    }

    static void CopyLabelStyle(Label from, Label to)
    {
        to.LabelSettings = from.LabelSettings;
        to.ThemeTypeVariation = from.ThemeTypeVariation;
        to.AddThemeFontOverride("font", from.GetThemeFont("font"));
        to.AddThemeFontSizeOverride("font_size", from.GetThemeFontSize("font_size"));
        to.AddThemeColorOverride("font_color", from.GetThemeColor("font_color"));
    }

    // Walks up from the Guide label to the top-level entry: the node whose parent also holds Mastery/Statistics/Unlocks.
    static Node? ClimbToEntry(Node guide)
    {
        string[] neighbours = { "Mastery", "Statistics", "Unlocks" };
        Node entry = guide;
        while (true)
        {
            Node? parent = entry.GetParent();
            if (parent == null) return null;
            if (FindText(parent, neighbours) != null) return entry;
            entry = parent;
        }
    }

    static string? TextOf(Node n) => n switch
    {
        Label l => l.Text,
        Button b => b.Text,
        RichTextLabel r => r.Text,
        _ => null,
    };

    /// <summary>Depth-first search for a visible Label/Button/RichTextLabel whose text is one of <paramref name="texts"/>.</summary>
    public static Node? FindText(Node root, params string[] texts)
    {
        foreach (Node c in root.GetChildren())
        {
            if (c is Control ctl && !ctl.IsVisibleInTree()) continue;
            string? t = TextOf(c)?.Trim();
            if (t != null && texts.Any(x => string.Equals(t, x, StringComparison.OrdinalIgnoreCase))) return c;
            Node? deeper = FindText(c, texts);
            if (deeper != null) return deeper;
        }
        return null;
    }

    static Node? FindByName(Node root, params string[] parts)
    {
        foreach (Node c in root.GetChildren())
        {
            if (c is Control ctl && !ctl.IsVisibleInTree()) continue;
            string name = c.Name.ToString();
            if (c is Control && parts.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase))) return c;
            Node? deeper = FindByName(c, parts);
            if (deeper != null) return deeper;
        }
        return null;
    }

    static T? FindFirst<T>(Node root) where T : Node
    {
        foreach (Node c in root.GetChildren())
        {
            if (c is T t) return t;
            T? deeper = FindFirst<T>(c);
            if (deeper != null) return deeper;
        }
        return null;
    }
}
