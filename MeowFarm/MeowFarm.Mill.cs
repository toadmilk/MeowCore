using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2.Core;                              // ValueChangedEventArgs
using GamesByMalcs.Melvor2.Data.Items;         // Item
using GamesByMalcs.Melvor2.Entities.Farming;   // FarmingGrainMillComponent, ActiveGrainMillRecipe, GrainMillView
using Godot;
using MelvorModLoader;
using Meowcore;

namespace MeowFarm;

/// <summary>
/// Meow Farm's grain mill automation, with its settings in a panel on the mill page itself (in the empty space to
/// the right of "The Mill").
/// Everything goes through the calls the mill page's own buttons make (GrainMillView and GrainMillInventoryItem):
///   Deposit                 FarmingGrainMillComponent.DepositItemToGrainMill (moves crops from the bank into the
///                           mill's stored goods; the game caps it at what you have and the space left)
///   Toggle Grain Mill       FarmingGrainMillComponent.ToggleGrainMillTimer (the game only starts it when the
///                           product can be made)
///   Collect                 FarmingGrainMillComponent.CollectReadyItems
///   a product's button      FarmingGrainMillComponent.SelectRecipe (the game only changes it while stopped,
///                           so the mill is stopped and collected first, as the page asks you to)
/// The product is only switched when one is finished (the GrainMillProduced event) or the current one can't be
/// made, so no progress is thrown away.
/// </summary>
public partial class MeowFarm
{
    public sealed class MillSettings
    {
        public bool KeepFed { get; set; } = true;           // ...deposit crops into the mill's stored goods
        public int BankKeep { get; set; } = 0;              // ...leaving this many of each in the bank
        public List<string> FedOff { get; set; } = new() { "MelvorBase:Corn", "MelvorBase:Flax" };   // ...but not these crops (item ids; Corn and Flax are only for Fine Grain)
        public bool Enabled { get; set; } = false;          // auto mill: keep it running, plus the options below
        public bool WorkOffline { get; set; } = true;       // also during the game's offline catch-up
        public bool Switch { get; set; } = true;            // switch product by priority
        public string Priority { get; set; } = PriorityLowest;
        public List<string> Order { get; set; } = new();    // mill recipe ids, first = most wanted
        public List<string> Disabled { get; set; } = new(); // products never switched to
        public int Defaults { get; set; } = 0;              // which default orders have been applied
    }

    const int MillPanelWidth = 360;

    volatile bool _millProduced;          // set by the game's GrainMillProduced event (maybe off the main thread)
    volatile bool _millHarvested;         // a Mill Farm crop was just harvested (the game's RecipeHarvested event)
    volatile bool _millCheck;             // the mill started or stopped, its product changed, or a setting changed
    EventHandler<ValueChangedEventArgs<bool>>? _millActiveHandler;
    EventHandler<ValueChangedEventArgs<ActiveGrainMillRecipe>>? _millRecipeHandler;
    EventHandler? _millProducedHandler;
    EventHandler<FarmingRecipeHarvestedEventArgs>? _millHarvestHandler;
    FarmingGrainMillComponent? _mill;
    GrainMillView? _millView;
    PanelContainer? _millPanel;
    bool _millShown, _millLogged;
    bool _millWarned;   // "Grain mill stopped" was sent; again only after it has run since
    PageFinder<GrainMillView>? _millFinder;   // the mill page, when it is opened
    Follow? _millFollow;                      // keeps the panel next to the mill page

    void MillOpened()
    {
        _mill = _farming?.GrainMill;
        if (_mill == null) return;
        _millProducedHandler = (_, _) => _millProduced = true;
        _mill.GrainMillProduced += _millProducedHandler;
        _millActiveHandler = (_, _) => _millCheck = true;        // stopped (ran out of something) or started
        _millRecipeHandler = (_, _) => _millCheck = true;        // product picked by hand
        _mill.IsActiveChanged += _millActiveHandler;
        _mill.SelectedRecipeChanged += _millRecipeHandler;
        _millCheck = true;                                       // whatever is already due
        // Treat loading as a harvest: top the stored goods up once from what is in the bank (during the offline
        // catch-up when Work while offline is on, otherwise once it ends).
        _millHarvested = true;
        _millFinder ??= new PageFinder<GrainMillView>(MillAttach);
        _millFollow ??= new Follow(MillPlace);
        _millFinder.Search();   // the mill page may already be there
        _millHarvestHandler = (_, e) =>
        {
            // only crops the mill stores (the Mill Farm's: Wheat, Sugarcane, Corn, Flax)
            if (e?.Recipe?.Product?.Item is { } crop && _mill?.Data?.StorageItems.Contains(crop) == true) _millHarvested = true;
        };
        if (_farming?.Passive is { } farm) farm.RecipeHarvested += _millHarvestHandler;
        MillOrder();
    }

    void MillClosed()
    {
        if (_mill != null && _millProducedHandler != null) _mill.GrainMillProduced -= _millProducedHandler;
        if (_mill != null && _millActiveHandler != null) _mill.IsActiveChanged -= _millActiveHandler;
        if (_mill != null && _millRecipeHandler != null) _mill.SelectedRecipeChanged -= _millRecipeHandler;
        _millActiveHandler = null;
        _millRecipeHandler = null;
        if (_farming?.Passive is { } farm && _millHarvestHandler != null) farm.RecipeHarvested -= _millHarvestHandler;
        _millProducedHandler = null;
        _millHarvestHandler = null;
        _mill = null;
        if (_millPanel != null && GodotObject.IsInstanceValid(_millPanel)) _millPanel.QueueFree();
        _millPanel = null;
        _millView = null;
        _millShown = false;
        _millWarned = false;
        _millFollow?.Clear();
    }

    // The automation runs only when the game says something
    // happened (a product finished, a Mill Farm harvest, the mill started or stopped, its product changed) or a
    // setting changed: nothing is polled.
    void MillFrame()
    {
        if (!GameAccess.IsComputingOffline) MillRun();   // flags kept for after offline progress
    }

    // During the game's offline catch-up (the mill's Work while offline on): the same, on the game's thread.
    void MillOfflineTick()
    {
        if (_settings.Mill.WorkOffline) MillRun();
    }

    void MillRun()
    {
        bool produced = _millProduced, harvested = _millHarvested;
        if (!produced && !harvested && !_millCheck) return;
        if (_mill is not { } mill) return;
        _millProduced = false;
        _millHarvested = false;
        _millCheck = false;
        try { MillAutomate(mill, produced, harvested); }
        catch (Exception ex)
        {
            if (!_millLogged) { _millLogged = true; _ctx.Log($"Grain mill automation failed: {ex.Message}"); }
        }
    }

    void MillAutomate(FarmingGrainMillComponent mill, bool produced, bool harvested)
    {
        MillSettings s = _settings.Mill;
        if (!s.Enabled) return;

        // Deposit: right after a Mill Farm harvest, top the stored goods up from the bank, leaving the amount you keep
        if (s.KeepFed && harvested)
            foreach (Item item in mill.Data?.StorageItems ?? (IReadOnlyList<Item>)Array.Empty<Item>())
            {
                if (s.FedOff.Contains(item.Id)) continue;   // not selected
                int qty = Math.Min(GameBank.Quantity(item) - s.BankKeep, mill.GrainMillInventory.GetMaxStackQuantityAvailable(item));
                if (qty > 0) mill.DepositItemToGrainMill(item, qty);
            }

        // Switch product: when one is finished, or the current one can't be made any more
        if (s.Switch)
        {
            ActiveGrainMillRecipe? current = mill.SelectedRecipe;
            bool stuck = current == null || !mill.CanCreateRecipe(current);
            if (stuck || produced)
            {
                ActiveGrainMillRecipe? best = BestMillRecipe(mill);
                if (best != null && !ReferenceEquals(best, current))
                {
                    if (mill.IsActive) mill.ToggleGrainMillTimer(false);   // Toggle Grain Mill (stop)
                    mill.CollectReadyItems();                              // Collect
                    mill.SelectRecipe(best);                               // the product's button
                    mill.ToggleGrainMillTimer(true);                       // Toggle Grain Mill (start)
                }
            }
        }

        // Toggle Grain Mill: start it again when it has stopped and the product can be made
        if (!mill.IsActive && mill.SelectedRecipe is { } selected && mill.CanCreateRecipe(selected))
            mill.ToggleGrainMillTimer(true);

        // still stopped: nothing it may make can be made with what's stored
        if (mill.IsActive) _millWarned = false;
        else if (!_millWarned && _game != null)
        {
            _millWarned = true;
            if (_settings.ShowNotifications) RecentEvents.Notice(_game, Title, "Grain mill stopped: nothing to make.", _icon, _ctx.Log);
        }
    }

    // The mill's products in the order they should be tried: your order, or fewest of the product in the bank.
    // Products you turned off or haven't unlocked yet are left out.
    List<ActiveGrainMillRecipe> OrderedMillRecipes(FarmingGrainMillComponent mill)
    {
        MillSettings s = _settings.Mill;
        var disabled = new HashSet<string>(s.Disabled);
        var byId = mill.ActiveRecipes.Values.ToDictionary(r => r.Recipe.Id);
        var list = s.Order.Where(id => !disabled.Contains(id) && byId.ContainsKey(id)).Select(id => byId[id])
            .Where(MillUnlocked).ToList();
        if (s.Priority == PriorityLowest)
            list = list.OrderBy(r => r.Recipe.Product?.Item is { } item ? GameBank.Quantity(item) : int.MaxValue).ToList();
        return list;
    }

    // The product to make: the first one on the list the mill can make right now. With "Fewest in bank", of the
    // products that make the same thing (Basic Grain and Quality Grain both make Grain), the one that makes the most
    // of it per run that the stored goods can pay for. With "Custom order", your order is kept as it is.
    ActiveGrainMillRecipe? BestMillRecipe(FarmingGrainMillComponent mill)
    {
        List<ActiveGrainMillRecipe> ordered = OrderedMillRecipes(mill).Where(mill.CanCreateRecipe).ToList();
        if (ordered.Count == 0) return null;
        if (_settings.Mill.Priority != PriorityLowest) return ordered[0];   // custom order: exactly your order
        Item? makes = MillProduct(ordered[0]);
        if (makes == null) return ordered[0];
        return ordered.Where(r => ReferenceEquals(MillProduct(r), makes))
            .OrderByDescending(MillYield).First();
    }

    static Item? MillProduct(ActiveGrainMillRecipe r) => r.Recipe.Product?.Item;

    // How much one run makes, with your bonuses (the mill page's "x50").
    static double MillYield(ActiveGrainMillRecipe r)
    {
        try { return r.Stats.Product.Value.Quantity; }
        catch { return r.Recipe.Product?.Quantity ?? 0; }
    }

    static bool MillUnlocked(ActiveGrainMillRecipe r) =>
        r.Recipe.Requirements?.AreMet != false && r.Recipe.DisplayRequirements?.AreMet != false;

    // The settings' product list, with any product it doesn't list yet added at the end (in the game's order).
    void MillOrder()
    {
        if (_mill == null) return;
        MillSettings s = _settings.Mill;
        var all = _mill.ActiveRecipes.Values.Select(r => r.Recipe.Id).ToList();
        s.Order.RemoveAll(id => !all.Contains(id));
        foreach (string id in all) if (!s.Order.Contains(id)) s.Order.Add(id);
        if (s.Defaults < 2)
        {
            // the game's list turned upside down: the last (best) product first
            s.Order = Enumerable.Reverse(all).ToList();
            s.Defaults = 2;
        }
    }

    // ================= the panel on the mill page =================
    // A top-level child of the game's GrainMillView: shown and hidden with the mill page, outside its layout
    // (nothing is added to the game's containers), and kept just to the right of it.
    // The mill page was built (NodeAdded, or the search when a character opens): put the panel on it.
    void MillAttach(GrainMillView view)
    {
        if (_mill == null) return;
        if (ReferenceEquals(view, _millView) && _millPanel != null && GodotObject.IsInstanceValid(_millPanel)) return;
        _millView = view;
        if (_millPanel != null && GodotObject.IsInstanceValid(_millPanel)) _millPanel.QueueFree();
        _millPanel = new PanelContainer { TopLevel = true, Name = "MeowMillPanel", ThemeTypeVariation = "Card" };
        Ui.UseKitTheme(_millPanel);
        _millView.AddChild(_millPanel);
        _millShown = false;
        _millFollow!.Clear();
        _millFollow.Watch(_millView);   // moved, resized, shown or hidden
        _millPanel.MinimumSizeChanged += _millFollow.Queue;   // its own content grew or shrank
    }

    // After the mill page moved, changed size, or was shown or hidden: the panel goes right of it.
    void MillPlace()
    {
        if (_mill == null || _millPanel == null || !GodotObject.IsInstanceValid(_millPanel)
            || _millView == null || !GodotObject.IsInstanceValid(_millView) || !_millView.IsInsideTree()) return;
        try
        {
            bool show = _millView.IsVisibleInTree();
            if (_millPanel.Visible != show) _millPanel.Visible = show;
            if (!show) { _millShown = false; return; }
            if (!_millShown) { _millShown = true; BuildMillPanel(); }   // fresh numbers each time the page opens

            Rect2 r = _millView.GetGlobalRect();
            float width = Ui.Tree.Root.GetVisibleRect().Size.X;
            Vector2 min = _millPanel.GetCombinedMinimumSize();
            var size = new Vector2(MillPanelWidth, Math.Max(min.Y, r.Size.Y));
            if (_millPanel.Size != size) _millPanel.Size = size;
            _millPanel.GlobalPosition = new Vector2(Math.Min(r.End.X + 16, width - MillPanelWidth - 8), r.Position.Y);
        }
        catch (Exception ex)
        {
            if (!_millLogged) { _millLogged = true; _ctx.Log($"Grain mill panel failed: {ex.Message}"); }
        }
    }

    void BuildMillPanel()
    {
        if (_millPanel == null || _mill == null) return;
        foreach (Node child in _millPanel.GetChildren()) { _millPanel.RemoveChild(child); child.QueueFree(); }
        MillOrder();
        MillSettings s = _settings.Mill;

        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 8);
        _millPanel.AddChild(Ui.Indent(box, 10, 8, 10, 10));

        var title = new HBoxContainer();
        title.AddThemeConstantOverride("separation", Ui.IconGap);
        // the Flour product's picture (the same one as its icon below)
        Texture2D? flour = _mill.ActiveRecipes.Values.FirstOrDefault(r => Ids.Local(r.Recipe.Id) == "Flour")?.Recipe.Icon;
        title.AddChild(Ui.Icon(flour ?? _mill.ActiveRecipes.Values.FirstOrDefault()?.Recipe.Icon ?? _icon, 24));
        title.AddChild(new Label { Text = "Meow Mill", VerticalAlignment = VerticalAlignment.Center });
        title.AddChild(Ui.Spacer());
        var options = new VBoxContainer();   // dimmed while auto mill is off
        options.AddThemeConstantOverride("separation", 8);
        void Dim() => options.Modulate = new Color(1, 1, 1, s.Enabled ? 1f : 0.6f);
        BaseButton auto = Ui.Check("Auto mill", s.Enabled, v => { s.Enabled = v; SaveSettings(); Dim(); });
        auto.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        auto.TooltipText = "Keeps the mill running: starts it again (Toggle Grain Mill) whenever it has stopped and the "
            + "product can be made, and does the ticked options below. Turn it off to stop the mill by hand.";
        title.AddChild(auto);
        box.AddChild(title);
        box.AddChild(options);
        Dim();
        box = options;
        BaseButton offline = Ui.Check("Work while offline", s.WorkOffline, v => { s.WorkOffline = v; SaveSettings(); });
        offline.TooltipText = "Keeps working while the game catches up on time you were away. Off: waits until it's done.";
        box.AddChild(offline);

        // Deposit
        BaseButton fed = Ui.Check("Keep stored goods topped up", s.KeepFed, v => { s.KeepFed = v; SaveSettings(); });
        fed.TooltipText = "Each time a Mill Farm crop is harvested, moves crops from your bank into the mill's stored goods "
            + "(what the Deposit buttons do), as far as there is room.";
        box.AddChild(fed);
        // which crops: green ones are topped up (a newly selected one right away)
        var crops = (_mill.Data?.StorageItems ?? (IReadOnlyList<Item>)Array.Empty<Item>()).ToList();
        var cropById = crops.ToDictionary(i => i.Id);
        box.AddChild(Ui.Indent(new PriorityIcons(crops.Select(i => i.Id).ToList(), s.FedOff, id =>
            cropById.TryGetValue(id, out Item? item) ? new PriorityIcons.Entry(id, item.Icon, ItemText.Tooltip(item)) : null,
            () => { SaveSettings(); _millHarvested = true; }, 6, 44, reorder: false).Root, 28));
        var keepRow = new HBoxContainer();
        keepRow.AddThemeConstantOverride("separation", Ui.IconGap);
        keepRow.AddChild(new Label { Text = "leave in the bank:", VerticalAlignment = VerticalAlignment.Center });
        SpinBox keep = Ui.Number(0, 1_000_000_000, s.BankKeep);
        keep.CustomMinimumSize = new Vector2(110, 0);
        keep.TooltipText = "This many of each crop always stay in your bank.";
        keep.ValueChanged += v => { s.BankKeep = Math.Max(0, (int)v); SaveSettings(); };
        keepRow.AddChild(keep);
        box.AddChild(Ui.Indent(keepRow, 28));

        // Switch product
        var switchRow = new HBoxContainer();
        switchRow.AddThemeConstantOverride("separation", 8);
        BaseButton sw = Ui.Check("Switch product", s.Switch, v => { s.Switch = v; SaveSettings(); });
        sw.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        sw.TooltipText = "Picks the product by your priority. It only switches when a product is finished or the current "
            + "one can't be made, so no progress is lost.";
        switchRow.AddChild(sw);
        switchRow.AddChild(Ui.Spacer());
        var priority = new OptionButton { TooltipText = "Custom order: the first product the mill can make.\nFewest in bank: the product you have the least of." };
        priority.AddItem("Custom order");
        priority.AddItem("Fewest in bank");
        priority.Selected = s.Priority == PriorityLowest ? 1 : 0;
        priority.ItemSelected += i => { s.Priority = i == 1 ? PriorityLowest : PriorityCustom; SaveSettings(); };
        switchRow.AddChild(priority);
        box.AddChild(switchRow);

        var byId = _mill.ActiveRecipes.Values.ToDictionary(r => r.Recipe.Id);
        box.AddChild(new PriorityIcons(s.Order, s.Disabled, id =>
            byId.TryGetValue(id, out ActiveGrainMillRecipe? r)
                ? new PriorityIcons.Entry(id, r.Recipe.Icon, MillTooltip(r), Dim: !MillUnlocked(r))
                : null, SaveSettings, 6, 44).Root);

        Label how = Ui.Dim(PriorityIcons.HowTo + " "
            + "With Fewest in bank, when Grain is picked, the Grain recipe that gives the most Grain is used.");
        how.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        how.CustomMinimumSize = new Vector2(MillPanelWidth - 30, 0);
        box.AddChild(how);
    }

    string MillTooltip(ActiveGrainMillRecipe r)
    {
        string text = r.Recipe.DisplayName.Text;
        if (r.Recipe.Product?.Item is { } product) text += $"\n{GameBank.Quantity(product):N0} in bank";
        if (!MillUnlocked(r)) text += "\nNot unlocked yet";
        else if (_mill != null && !_mill.CanCreateRecipe(r)) text += "\nNot enough in the stored goods right now";
        return text;
    }
}
