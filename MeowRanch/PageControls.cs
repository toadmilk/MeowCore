using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GamesByMalcs.Melvor2.Entities.Ranching;   // RanchingActionView
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowRanch;

/// <summary>
/// Meow Ranch's switches on the ranching page itself, each on the row it belongs to:
/// an Auto pet toggle just left of the game's "Pet All" button, and an Auto repair toggle with its "N%"
/// box in the Maintenance header, just left of the "next maintenance in" timer.
///
/// How (game 0.11.8): the page is RanchingActionView; its PetAllButton and NextMaintenanceInLabel properties are
/// read (only read) to know where those rows are. The switches are top-level children of those two controls:
/// shown and hidden with them, but outside the game's layout, and moved next to them every frame. Nothing is added
/// to the game's containers and none of its controls change.
/// </summary>
sealed class PageControls
{
    const int Toggle = 30;
    const int Gap = 8;
    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    readonly Func<MeowRanch.Settings> _settings;
    readonly Action _saved;
    readonly Func<Texture2D?> _petIcon, _repairIcon;
    readonly Action<string> _log;

    RanchingActionView? _view;
    Control? _petButton, _timer;
    Button? _pet;
    HBoxContainer? _repairRow;
    Button? _repair;
    LineEdit? _below;
    Label? _hint;
    bool _searched;   // the one scene search per character (after that, NodeAdded tells us)
    RanchingActionView? _added;   // a ranching page the game just added (the page was opened)
    bool _logged;

    public PageControls(Func<MeowRanch.Settings> settings, Action saved, Func<Texture2D?> petIcon, Func<Texture2D?> repairIcon, Action<string> log)
    {
        _settings = settings;
        _saved = saved;
        _petIcon = petIcon;
        _repairIcon = repairIcon;
        _log = log;
        // the game builds the ranching page when it is opened: pick it up the moment it is added, instead of
        // waiting for the next search
        Ui.Tree.NodeAdded += n => { if (n is RanchingActionView view) _added = view; };
    }

    /// <summary>Every frame while a character is open.</summary>
    public void Tick()
    {
        try
        {
            if (!Find()) return;
            Place();
        }
        catch (Exception ex)
        {
            if (!_logged) { _logged = true; _log($"Ranching page switches failed: {ex.Message}"); }
        }
    }

    /// <summary>Take the switches away (the character closed).</summary>
    public void Remove()
    {
        if (_pet != null && GodotObject.IsInstanceValid(_pet)) _pet.QueueFree();
        if (_repairRow != null && GodotObject.IsInstanceValid(_repairRow)) _repairRow.QueueFree();
        _pet = null; _repairRow = null; _repair = null; _below = null; _hint = null;
        _view = null; _petButton = null; _timer = null; _titleLabel = null;
        _widths.Clear();
        _searched = false;
    }

    bool Valid(Node? n) => n != null && GodotObject.IsInstanceValid(n) && n.IsInsideTree();

    // Find the ranching page (handed over by NodeAdded, or one search per character) and add the switches.
    bool Find()
    {
        if (Valid(_view) && Valid(_pet) && Valid(_repairRow)) return true;

        if (_added != null && GodotObject.IsInstanceValid(_added) && _added.IsInsideTree() && _added.IsNodeReady())
        {
            _view = _added;
            _added = null;
        }
        else
        {
            // once per character, in case the page was already there; after that NodeAdded catches every new one
            if (_searched) return false;
            _searched = true;
            _view = GameAccess.FindNode<RanchingActionView>(Ui.Tree.Root);
        }
        if (_view == null) return false;
        _petButton = typeof(RanchingActionView).GetProperty("PetAllButton", Hidden)?.GetValue(_view) as Control;
        _timer = typeof(RanchingActionView).GetProperty("NextMaintenanceInLabel", Hidden)?.GetValue(_view) as Control;
        if (_petButton == null || _timer == null)
        {
            if (!_logged) { _logged = true; _log("Ranching page switches: Pet All button or maintenance timer not found (game updated?)."); }
            _view = null;
            return false;
        }

        Remove(keepView: true);
        // the game's own pictures for these rows, where it has them
        Texture2D? petIcon = (typeof(RanchingActionView).GetProperty("PetRequiresAttentionIcon", Hidden)?.GetValue(_view) as TextureRect)?.Texture ?? _petIcon();
        Texture2D? repairIcon = (typeof(RanchingActionView).GetProperty("RepairAllButton", Hidden)?.GetValue(_view) as Button)?.Icon ?? _repairIcon();
        _pet = MakeToggle(petIcon, on =>
        {
            _settings().AutoPet = on;
            _saved();
        });
        _petButton.AddChild(_pet);

        _repairRow = new HBoxContainer { TopLevel = true, Name = "MeowRanchRepair" };
        _repairRow.AddThemeConstantOverride("separation", Ui.IconGap);
        _repair = MakeToggle(repairIcon, on =>
        {
            _settings().AutoRepair = on;
            _saved();
        }, topLevel: false);
        _repairRow.AddChild(_repair);
        // a plain text box (no up/down arrows, so it fits): type the % and press Enter or click away
        LineEdit below = new()
        {
            Text = $"{_settings().RepairBelow}%",
            CustomMinimumSize = new Vector2(48, 0),
            Alignment = HorizontalAlignment.Center,
            MaxLength = 4,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        void Commit()
        {
            string digits = new string(below.Text.Where(char.IsDigit).ToArray());
            if (int.TryParse(digits, out int v))
            {
                _settings().RepairBelow = Math.Clamp(v, 1, 100);
                _saved();
            }
            below.Text = $"{_settings().RepairBelow}%";
        }
        below.TextSubmitted += _ => { Commit(); below.ReleaseFocus(); };
        below.FocusExited += Commit;
        _below = below;
        _repairRow.AddChild(below);
        // the recommended level, dim and small; hidden when it would run into the timer's text
        _hint = new Label { Text = "75% recommended", VerticalAlignment = VerticalAlignment.Center, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        _hint.AddThemeFontSizeOverride("font_size", 12);
        _hint.Modulate = new Color(1, 1, 1, 0.6f);
        _repairRow.AddChild(_hint);
        _timer.AddChild(_repairRow);
        return true;
    }

    void Remove(bool keepView)
    {
        RanchingActionView? view = _view;
        Control? pet = _petButton, timer = _timer;
        bool searched = _searched;
        Remove();
        if (keepView) { _view = view; _petButton = pet; _timer = timer; _searched = searched; }
    }

    // A small green-when-on toggle with a picture (or a letter if the game's picture is missing).
    static Button MakeToggle(Texture2D? icon, Action<bool> changed, bool topLevel = true)
    {
        var b = new Button
        {
            ToggleMode = true,
            TopLevel = topLevel,
            CustomMinimumSize = new Vector2(Toggle, Toggle),
            Size = new Vector2(Toggle, Toggle),
            FocusMode = Control.FocusModeEnum.None,
            Text = icon == null ? "A" : "",
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        Ui.StyleToggle(b);
        if (icon != null)
        {
            var pic = new TextureRect
            {
                Texture = icon,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            pic.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            pic.OffsetLeft = pic.OffsetTop = 4;
            pic.OffsetRight = pic.OffsetBottom = -4;
            b.AddChild(pic);
        }
        b.Toggled += on => changed(on);
        return b;
    }

    // The "Maintenance" title: the first label before the timer in the same row (found once, then kept).
    Label? _titleLabel;
    Label? TitleLabel()
    {
        if (_titleLabel != null && GodotObject.IsInstanceValid(_titleLabel) && _titleLabel.Visible && _titleLabel.GetParent() == _timer?.GetParent())
            return _titleLabel;
        _titleLabel = null;
        if (_timer?.GetParent() is not Node rowNode) return null;
        foreach (Node n in rowNode.GetChildren())
        {
            if (n == _timer) break;
            if (n is Label l && l.Visible) return _titleLabel = l;
        }
        return null;
    }

    // How wide a label's text is drawn (its minimum size can be 0 when the label clips its text).
    // Measured again only when the label or its text changes (the timer's text changes once a second).
    readonly Dictionary<Label, (string text, float width)> _widths = new();
    float TextWidth(Label l)
    {
        string text = l.Text;
        if (_widths.TryGetValue(l, out var known) && known.text == text) return known.width;
        Font? font = l.LabelSettings?.Font ?? l.GetThemeFont("font");
        int fontSize = l.LabelSettings?.FontSize ?? l.GetThemeFontSize("font_size");
        float width = font?.GetStringSize(text, HorizontalAlignment.Left, -1, fontSize).X ?? l.GetMinimumSize().X;
        if (_widths.Count > 8) _widths.Clear();   // labels from an old page
        _widths[l] = (text, width);
        return width;
    }

    void Place()
    {
        MeowRanch.Settings s = _settings();

        // Auto pet: left of Pet All, centred on it
        Button pet = _pet!;
        bool petShown = _petButton!.IsVisibleInTree();
        if (pet.Visible != petShown) pet.Visible = petShown;
        if (petShown)
        {
            Rect2 r = _petButton.GetGlobalRect();
            pet.GlobalPosition = new Vector2(r.Position.X - Gap - Toggle, r.Position.Y + (r.Size.Y - Toggle) / 2f);
            if (pet.ButtonPressed != s.AutoPet) pet.SetPressedNoSignal(s.AutoPet);
        }

        // Auto repair + "N%": right after the "Maintenance" title (so it doesn't move when the timer's text changes)
        HBoxContainer row = _repairRow!;
        bool repairShown = _timer!.IsVisibleInTree();
        if (row.Visible != repairShown) row.Visible = repairShown;
        if (repairShown)
        {
            Rect2 r = _timer.GetGlobalRect();
            float textLeft = r.Position.X;   // where the timer's text starts
            if (_timer is Label l)
            {
                float w = TextWidth(l);
                if (l.HorizontalAlignment == HorizontalAlignment.Right) textLeft = r.End.X - w;
                else if (l.HorizontalAlignment == HorizontalAlignment.Center) textLeft = r.Position.X + (r.Size.X - w) / 2f;
            }
            Label? title = TitleLabel();
            float titleEnd = title != null ? title.GlobalPosition.X + TextWidth(title) + Gap : 0;
            // the hint only where it fits between the title and the timer's text
            if (_hint != null)
            {
                float full = row.GetCombinedMinimumSize().X;   // the row's width with the hint shown
                if (!_hint.Visible) full += _hint.GetMinimumSize().X + Ui.IconGap;
                bool fits = title == null || titleEnd + full <= textLeft - Gap;
                if (_hint.Visible != fits) _hint.Visible = fits;
            }
            Vector2 size = row.GetCombinedMinimumSize();
            if (row.Size != size) row.Size = size;
            float x = title != null
                ? titleEnd                    // right after "Maintenance": stays put
                : textLeft - Gap - size.X;    // fallback: just left of the timer's text
            row.GlobalPosition = new Vector2(x, r.Position.Y + (r.Size.Y - size.Y) / 2f);
            if (_repair!.ButtonPressed != s.AutoRepair) _repair.SetPressedNoSignal(s.AutoRepair);
            if (_below != null && !_below.HasFocus() && _below.Text != $"{s.RepairBelow}%") _below.Text = $"{s.RepairBelow}%";
        }
    }
}
