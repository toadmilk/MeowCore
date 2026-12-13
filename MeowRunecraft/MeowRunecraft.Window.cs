using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2.Components.ArtisanAction;   // ActiveArtisanRecipe
using GamesByMalcs.Melvor2.Components.CraftingAction;   // CraftingRecipeSelect
using GamesByMalcs.Melvor2.Data.Items;   // Item
using Godot;
using Meowcore;

namespace MeowRunecraft;

/// <summary>The Meow Runecraft window: the switches, the loadout to sync from, and a tile per standard rune with its
/// ratio, laid out like the runecrafting page's Standard Runes.</summary>
public partial class MeowRunecraft
{
    const int Columns = 4;

    IWin? _win;
    PageButton<CraftingRecipeSelect>? _page;   // the button on the runecrafting page
    readonly CheckBoxes _checks = new();
    OptionButton? _loadout;
    Button? _reset;
    HBoxContainer? _warning;   // "Can't craft yet:" and each rune's icon and name
    HBoxContainer? _chosen;   // the runes with a ratio, beside Sync runes: icon 7x, icon 3x
    GridContainer? _tiles;
    VBoxContainer? _toolbeltBox;   // the toolbelt panel, drawn again on open and after a Reset
    List<(string id, string name)> _loadoutList = new();

    void ShowWindow()
    {
        if (_game == null) return;
        if (_win is not { Valid: true }) BuildWindow();
        Sync();   // fresh costs from the synced loadout
        RefreshWindow();
        MeowcoreApi.CloseMenu();
        _win!.Open();
        _page?.Refresh();   // the page button turns green
    }

    void BuildWindow()
    {
        IWin win = Ui.MakeWindow(Title, 0, () => { SaveSettings(); _page?.Refresh(); });
        win.SetIcon(_icon);
        _win = win;
        VBoxContainer body = win.Body;
        body.AddThemeConstantOverride("separation", 10);
        _checks.Clear();

        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 16);
        body.AddChild(Ui.Indent(top, 8));
        top.AddChild(_checks.Add("Auto runecraft", () => _settings.Enabled, v =>
        {
            _settings.Enabled = v;
            if (v) Resume(); else End();
            SaveSettings();
        }));
        top.AddChild(_checks.Add("Mine Essence", () => _settings.MineEssence, v => { _settings.MineEssence = v; SaveSettings(); }));
        top.AddChild(_checks.Add("Craft rune packs", () => _settings.UsePacks, v => { _settings.UsePacks = v; SaveSettings(); }));
        top.AddChild(_checks.Add("Use auroras", () => _settings.UseAuroras, v => { _settings.UseAuroras = v; _checkAurora = true; SaveSettings(); }));
        top.AddChild(_checks.Add("Show notifications", () => _settings.ShowNotifications, v => { _settings.ShowNotifications = v; SaveSettings(); }));

        var syncRow = new HBoxContainer();
        syncRow.AddThemeConstantOverride("separation", 16);
        body.AddChild(Ui.Indent(syncRow, 8));
        syncRow.AddChild(_checks.Add("Sync runes", () => _settings.Sync, v =>
        {
            _settings.Sync = v;
            if (v && _settings.SyncLoadout.Length == 0 && _loadoutList.Count > 0) _settings.SyncLoadout = _loadoutList[0].id;
            SaveSettings();
            Sync();
            RefreshWindow();
        }));
        _loadout = new OptionButton { CustomMinimumSize = new Vector2(200, 0) };
        _loadout.ItemSelected += i =>
        {
            if (i < 0 || i >= _loadoutList.Count) return;
            _settings.SyncLoadout = _loadoutList[(int)i].id;
            SaveSettings();
            Sync();
            RefreshWindow();
        };
        syncRow.AddChild(_loadout);
        _chosen = new HBoxContainer();
        _chosen.AddThemeConstantOverride("separation", 12);
        syncRow.AddChild(_chosen);

        var startRow = new HBoxContainer();   // the hint, and Reset (clears the ratios) above the tiles
        Control start = Ui.Hint("Craft any rune to start.", 640);
        start.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        startRow.AddChild(start);
        _reset = Ui.ResetBtn(() =>
        {
            _settings.Ratios.Clear();
            SaveSettings();
            RefreshWindow();
        });
        _reset.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        startRow.AddChild(_reset);
        body.AddChild(startRow);

        _warning = new HBoxContainer { Visible = false };
        _warning.AddThemeConstantOverride("separation", 12);
        body.AddChild(Ui.Indent(_warning, 8));

        _tiles = new GridContainer { Columns = Columns };
        _tiles.AddThemeConstantOverride("h_separation", 8);
        _tiles.AddThemeConstantOverride("v_separation", 8);
        body.AddChild(_tiles);

        body.AddChild(Ui.Hint($"Mine Essence: when the next rune is out of essence, mines {MineUntil:N0}, with the first Pickaxe you have.", 640));

        _toolbeltBox = new VBoxContainer();
        _toolbeltBox.AddThemeConstantOverride("separation", 8);
        body.AddChild(_toolbeltBox);
    }

    // The toolbelt panel, with the Runegrafter under the potions.
    void RefreshToolbelt()
    {
        if (_toolbeltBox == null || !GodotObject.IsInstanceValid(_toolbeltBox)) return;
        foreach (Node child in _toolbeltBox.GetChildren()) { _toolbeltBox.RemoveChild(child); child.QueueFree(); }
        if (Toolbelt.Items.Any()) _toolbeltBox.AddChild(Toolbelt.Panel(SaveSettings, RefreshToolbelt, 6, 38, boxed: false, sideBySide: true,
            underPotions: RunegrafterRows, underUtility: PickaxeRows));
    }

    // Like a toolbelt list: [icon] [x] Pickaxe (the Mining Tool slot, while mining essence), then the pickaxes in your
    // order (drag to reorder, click one to turn it off).
    void PickaxeRows(VBoxContainer column)
    {
        if (_pickaxes.Count == 0) return;
        Item first = _pickaxes.FirstOrDefault(p => p.Id == _settings.PickaxeOrder.FirstOrDefault()) ?? _pickaxes[0];
        var head = new HBoxContainer();
        head.AddThemeConstantOverride("separation", Ui.IconGap);
        head.AddChild(Ui.Icon(first.Icon, 32));
        BaseButton check = Ui.Check("Pickaxe", _settings.SwapPickaxe, v => { _settings.SwapPickaxe = v; SaveSettings(); });
        check.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        head.AddChild(check);
        head.AddChild(Ui.ResetBtn(() =>
        {
            _settings.SwapPickaxe = true;
            _settings.PickaxeOrder.Clear();
            _settings.PickaxeDisabled.Clear();
            LoadPickaxes();   // best first again
            SaveSettings();
            RefreshToolbelt();
        }));
        column.AddChild(head);

        column.AddChild(new PriorityIcons(_settings.PickaxeOrder, _settings.PickaxeDisabled, id =>
            _pickaxes.FirstOrDefault(p => p.Id == id) is { } item
                ? new PriorityIcons.Entry(id, item.Icon, ItemText.Tooltip(item), Dim: GameBank.Quantity(item) == 0) : null,
            () => { SaveSettings(); RefreshToolbelt(); }, 6, 38).Root);
    }

    // Like a toolbelt list: [icon] [x] Tool (the toolbelt's Tool slot), then its tile (greyed with none in the bank). The tile and the box
    // both switch it.
    void RunegrafterRows(VBoxContainer column)
    {
        if (_runegrafter is not { } item) return;
        var head = new HBoxContainer();
        head.AddThemeConstantOverride("separation", Ui.IconGap);
        head.AddChild(Ui.Icon(item.Icon, 32));
        BaseButton check = Ui.Check("Tool", _settings.Runegrafter, v => { _settings.Runegrafter = v; SaveSettings(); RefreshToolbelt(); });
        check.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        head.AddChild(check);
        column.AddChild(head);

        var off = _settings.Runegrafter ? new List<string>() : new List<string> { item.Id };
        column.AddChild(new PriorityIcons(new List<string> { item.Id }, off,
            id => new PriorityIcons.Entry(id, item.Icon, ItemText.Tooltip(item), Dim: GameBank.Quantity(item) == 0),
            () => { _settings.Runegrafter = off.Count == 0; SaveSettings(); RefreshToolbelt(); }, 6, 38, reorder: false).Root);
    }

    // Everything in the window from the settings and the bank again (after opening, a sync, a loadout change).
    void RefreshWindow()
    {
        if (_win is not { Valid: true } || _tiles == null || !GodotObject.IsInstanceValid(_tiles)) return;
        _checks.Refresh();

        _loadoutList = Loadouts();
        if (_loadout != null && GodotObject.IsInstanceValid(_loadout))
        {
            _loadout.Clear();
            foreach (var (_, name) in _loadoutList) _loadout.AddItem(name);
            int at = _loadoutList.FindIndex(l => l.id == _settings.SyncLoadout);
            if (at >= 0) _loadout.Select(at);
            _loadout.Disabled = !_settings.Sync;
        }
        if (_reset != null && GodotObject.IsInstanceValid(_reset)) _reset.Disabled = _settings.Sync;   // synced: the loadout sets them

        RefreshWarning();
        foreach (Node old in _tiles.GetChildren()) { _tiles.RemoveChild(old); old.QueueFree(); }
        foreach (ActiveArtisanRecipe rune in _runes) _tiles.AddChild(Tile(rune));
        RefreshToolbelt();
    }

    // One rune: its icon, name and bank count, and its ratio. Greyed while you can't craft it.
    Control Tile(ActiveArtisanRecipe rune)
    {
        PanelContainer panel = Ui.CardPanel();
        panel.CustomMinimumSize = new Vector2(190, 0);
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        panel.AddChild(Ui.Indent(box, 8, 6, 8, 8));

        var head = new HBoxContainer();
        head.AddThemeConstantOverride("separation", Ui.IconGap);
        head.AddChild(Ui.Icon(rune.Icon, 36));
        var names = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        names.AddThemeConstantOverride("separation", 0);
        names.AddChild(new Label { Text = rune.Recipe.DisplayName.Text });
        Label have = Ui.Dim($"{GameBank.Quantity(Product(rune)):N0} in bank");
        have.AddThemeFontSizeOverride("font_size", 12);
        names.AddChild(have);
        head.AddChild(names);
        box.AddChild(head);

        string id = Ids.Local(rune.Recipe.Id);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", Ui.IconGap);
        row.AddChild(new Label { Text = "Ratio", VerticalAlignment = VerticalAlignment.Center });
        SpinBox ratio = Ui.Number(0, 100_000, _settings.Ratios.GetValueOrDefault(id));
        ratio.CustomMinimumSize = new Vector2(100, 0);
        if (_settings.Sync)   // synced: the loadout sets it. Read-only without SpinBox.Editable, which drops the arrows and shrinks the box
        {
            ratio.GetLineEdit().Editable = false;
            ratio.MouseFilter = Control.MouseFilterEnum.Ignore;
            ratio.Modulate = new Color(1, 1, 1, 0.6f);
        }
        ratio.ValueChanged += v =>
        {
            _settings.Ratios[id] = Math.Max(0, (int)v);
            SaveSettings();
            RefreshWarning();
        };
        row.AddChild(ratio);
        box.AddChild(row);

        if (rune.Requirements?.AreMet == false) panel.Modulate = new Color(1, 1, 1, 0.45f);
        return panel;
    }

    // The runes with a ratio (beside Sync runes), and those you can't craft yet (level too low) above the tiles.
    void RefreshWarning()
    {
        if (_chosen != null && GodotObject.IsInstanceValid(_chosen))
        {
            foreach (Node old in _chosen.GetChildren()) { _chosen.RemoveChild(old); old.QueueFree(); }
            foreach (ActiveArtisanRecipe rune in _runes)
            {
                if (Ratio(rune) <= 0) continue;
                _chosen.AddChild(Chip(rune, new Label { Text = $"{Ratio(rune)}x", VerticalAlignment = VerticalAlignment.Center }));
            }
        }
        if (_warning == null || !GodotObject.IsInstanceValid(_warning)) return;
        foreach (Node old in _warning.GetChildren()) { _warning.RemoveChild(old); old.QueueFree(); }
        List<ActiveArtisanRecipe> cant = Uncraftable();
        _warning.Visible = cant.Count > 0;
        if (cant.Count == 0) return;
        _warning.AddChild(Orange("Can't craft yet:"));
        foreach (ActiveArtisanRecipe rune in cant) _warning.AddChild(Chip(rune, Orange(Name(rune))));
    }

    // A rune's icon with a label after it.
    static HBoxContainer Chip(ActiveArtisanRecipe rune, Label label)
    {
        var chip = new HBoxContainer();
        chip.AddThemeConstantOverride("separation", 4);
        chip.AddChild(Ui.Icon(rune.Icon, 24));
        chip.AddChild(label);
        return chip;
    }

    static Label Orange(string text)
    {
        var label = new Label { Text = text, VerticalAlignment = VerticalAlignment.Center };
        label.AddThemeColorOverride("font_color", new Color(1f, 0.65f, 0.25f));
        return label;
    }
}
