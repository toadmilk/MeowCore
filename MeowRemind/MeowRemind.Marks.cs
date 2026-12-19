using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2.Components.CombatFood;          // CombatFoodView, FoodComponent
using GamesByMalcs.Melvor2.Components.Equipment;           // AmmoType, EquipmentType, EquipmentComponent, IActiveEquipmentSlot
using GamesByMalcs.Melvor2.Components.ItemEquipping;       // EquipmentSlotView
using GamesByMalcs.Melvor2.Components.MagicSpells;         // TotalRuneCostsContainer
using GamesByMalcs.Melvor2.Components.Toolbelt;            // IActiveToolbeltSlot, ToolbeltComponent
using GamesByMalcs.Melvor2.Components.ToolbeltEquipping;   // ToolbeltSlotView, ToolbeltEquippingComponent
using GamesByMalcs.Melvor2.Entities;                       // GameEntity
using GamesByMalcs.Melvor2.Data.Items;                     // Item
using GamesByMalcs.Melvor2.GameMenus.Widgets;              // WidgetsView
using GamesByMalcs.Melvor2.InfoIcons;                      // ItemInfoIcon
using GamesByMalcs.Melvor2.Stats.Nodes;                    // ValueStatNode
using Godot;
using Meowcore;

namespace MeowRemind;

// The red marks, for the same things the notices are about:
//  - the Meow Core button in the top bar, while something you're doing could be using more
//  - on the open page (also before you start): the toolbelt button at the right edge, the empty toolbelt slots, and,
//    where food is eaten (Combat, Agility, Thieving), the food and a red Eat button
//  - on the Combat page: the ammo slot while your weapon has none of its ammo, and runes you have too few of for your
//    spell and imbuement (no ticks for these: you can't fight like that)
public partial class MeowRemind
{
    const string RedButton = "res://Assets/UI/StyleBoxes/btn_textured_cancel_normal_8x.tres";   // the game's red button
    static readonly string[] ButtonStates = { "normal", "hover", "pressed", "hover_pressed", "disabled" };

    PageFinder<WidgetsView>? _widgetFinder;     // the buttons at the right edge (one for all skills)
    PageFinder<ToolbeltSlotView>? _slotFinder;  // toolbelt slots (new ones each time a page opens)
    PageFinder<CombatFoodView>? _foodFinder;    // the food and Eat button (likewise)
    readonly List<WidgetsView> _widgets = new();
    readonly List<ToolbeltSlotView> _slots = new();
    readonly List<CombatFoodView> _foods = new();
    StyleBox? _red;
    readonly HashSet<ulong> _reddened = new();   // Eat buttons that are red now
    readonly Dictionary<Group, bool> _missing = new(ReferenceEqualityComparer.Instance);   // this look's answers

    PageFinder<EquipmentSlotView>? _gearFinder;        // combat's equipment slots
    PageFinder<TotalRuneCostsContainer>? _runeFinder;  // the runes your spell and imbuement use, on the Combat page
    readonly List<EquipmentSlotView> _gear = new();
    readonly List<TotalRuneCostsContainer> _runeRows = new();
    readonly Dictionary<AmmoType, EquipmentType> _ammoSlots = new(ReferenceEqualityComparer.Instance);   // where each type of ammo goes
    volatile Dictionary<Item, int> _runes = new();     // the runes shown and how many they need (replaced, never changed)

    void FindPages() => Try("find the pages to mark", () =>
    {
        // "_ => true": every one, not just the first
        _widgetFinder ??= new PageFinder<WidgetsView>(v => Found(_widgets, v), _ => true);
        _slotFinder ??= new PageFinder<ToolbeltSlotView>(v => Found(_slots, v), _ => true);
        _foodFinder ??= new PageFinder<CombatFoodView>(v => Found(_foods, v), _ => true);
        _gearFinder ??= new PageFinder<EquipmentSlotView>(v => Found(_gear, v), _ => true);
        _runeFinder ??= new PageFinder<TotalRuneCostsContainer>(v =>
        {
            if (!_runeRows.Contains(v)) v.ChildEnteredTree += _ => _check = true;   // another spell, or other costs: new icons
            Found(_runeRows, v);
        }, _ => true);
        PageFinders.Search(_widgetFinder, _slotFinder, _foodFinder, _gearFinder, _runeFinder);
    });

    void Found<T>(List<T> views, T view) where T : Node
    {
        views.RemoveAll(v => !GodotObject.IsInstanceValid(v));
        if (!views.Contains(view)) views.Add(view);
        QueueMarks();    // marked at the end of this frame, once the game has filled it in (as Meow Farm and Ranch place theirs)
        _check = true;   // and looked at again with the rest
    }

    bool _marksQueued;

    // Something you can see changed (an item taken off, a loadout swapped, ...): the marks follow at the end of this
    // frame, the notices after the usual wait. On the game's offline thread only the flag is set.
    void Changed()
    {
        _check = true;
        if (MainThread.IsCurrent) QueueMarks();
    }

    // Several pages found in one frame: marked once, at its end.
    void QueueMarks()
    {
        if (_marksQueued) return;
        _marksQueued = true;
        Callable.From(() =>
        {
            _marksQueued = false;
            if (_broken) return;
            try { UpdateMarks(); }
            catch (System.Exception ex) { Failed("mark the page", ex); }
        }).CallDeferred();
    }

    void ForgetPages()
    {
        _widgets.Clear();
        _slots.Clear();
        _foods.Clear();
        _gear.Clear();
        _ammoSlots.Clear();
        _runes = new();
    }

    void UpdateMarks()
    {
        if (_game == null) return;
        _missing.Clear();
        Try("mark the Meow Core button", () =>
            MeowcoreApi.SetAlert(Id, _settings.ShowMarks && _skills.Any(s => Running(s) && s.Groups.Any(g => IsMissing(s, g)))));
        Try("mark the skill icons", () =>
        {
            foreach (var (page, tile) in _pageTiles)
                if (GodotObject.IsInstanceValid(tile)) Ui.Mark(tile, PageMissing(page));
        });
        Try("mark the toolbelt button", () =>
        {
            foreach (WidgetsView view in _widgets.Where(GodotObject.IsInstanceValid))
            {
                Skill? skill = SkillOf((Hidden.Get(view.ToolbeltWidget, "ToolbeltEquipping") as ToolbeltEquippingComponent)?.Entity);
                Ui.Mark(Hidden.Get(view.ToolbeltWidgetContainer, "Header") as Control,
                    skill != null && skill.Groups.Any(g => g.Kind != Food && IsMissing(skill, g)));
            }
        });
        Try("mark the toolbelt slots", () =>
        {
            foreach (ToolbeltSlotView view in _slots.Where(GodotObject.IsInstanceValid))
            {
                var slot = Hidden.Get(view, "Slot") as IActiveToolbeltSlot;
                Skill? skill = SkillOf((Hidden.Get(view, "Toolbelt") as ToolbeltComponent)?.Entity);
                Ui.Mark(view, skill != null && slot != null && slot.Equipped is null && slot.Slot.UnlockRequirements?.AreMet != false
                    && skill.Groups.Any(g => ReferenceEquals(g.Slot, slot.Slot.FitsType) && IsMissing(skill, g)));
            }
        });
        Try("mark the ammo slot", () =>
        {
            foreach (EquipmentSlotView view in _gear.Where(GodotObject.IsInstanceValid))
                Ui.Mark(view, _settings.ShowMarks && CombatOn && Hidden.Get(view, "Slot") is IActiveEquipmentSlot slot
                    && Hidden.Get(view, "Equipment") is EquipmentComponent worn && NeedsAmmo(worn, slot));
        });
        Try("mark the runes", () =>
        {
            var runes = new Dictionary<Item, int>(ReferenceEqualityComparer.Instance);
            foreach (TotalRuneCostsContainer row in _runeRows.Where(GodotObject.IsInstanceValid))
                foreach (ItemInfoIcon icon in row.GetChildren().OfType<ItemInfoIcon>())
                {
                    if (icon.Item is not { } rune) continue;
                    int needed = System.Math.Max(1, (Hidden.Get(icon, "Quantity") as ValueStatNode<int>)?.Value ?? 1);
                    runes[rune] = needed;
                    Ui.Mark(icon, _settings.ShowMarks && CombatOn && GameBank.Quantity(rune) < needed, reused: true);
                }
            _runes = runes;
        });
        Try("mark the food", () =>
        {
            foreach (CombatFoodView view in _foods.Where(GodotObject.IsInstanceValid))
            {
                Skill? skill = SkillOf((Hidden.Get(view, "Component") as FoodComponent)?.Entity);
                bool on = skill != null && skill.Groups.Any(g => g.Kind == Food && IsMissing(skill, g));
                Ui.Mark(Hidden.Get(view, "SelectFoodButton") as Control, on);
                Redden(Hidden.Get(view, "ManualEatButton") as Button, on);
            }
        });
    }

    bool CombatOn => _skills.Any(s => s.Loadouts != null && IsOn(s));   // only combat has loadouts

    // The slot your weapon's ammo goes in, while none of that ammo is equipped.
    bool NeedsAmmo(EquipmentComponent worn, IActiveEquipmentSlot slot) =>
        worn.CurrentWeapon?.Weapon?.RequiredAmmoType is { } ammo && !worn.IsAmmoEquipped(ammo)
        && _ammoSlots.TryGetValue(ammo, out EquipmentType? type) && worn.GetSlotsForType(type).Any(s => ReferenceEquals(s, slot));

    Skill? SkillOf(GameEntity? entity) => entity == null ? null : _skills.FirstOrDefault(s => ReferenceEquals(s.Entity, entity));

    // Whether you have a ticked item of the group you could be using (on the loadout you're on, for combat).
    // Worked out once per look, however many slots ask.
    bool IsMissing(Skill skill, Group group)
    {
        if (!_settings.ShowMarks || !IsOn(skill)) return false;
        if (_missing.TryGetValue(group, out bool known)) return known;
        return _missing[group] = Missing(skill, skill.Id, group).Count > 0;
    }

    // The Eat button in the game's red, also while it is disabled (no food selected); off: its own look again.
    void Redden(Button? button, bool on)
    {
        if (button == null || !GodotObject.IsInstanceValid(button)) return;
        if (!(on ? _reddened.Add(button.GetInstanceId()) : _reddened.Remove(button.GetInstanceId()))) return;   // as it should be
        if (on && _red == null && ResourceLoader.Exists(RedButton)) _red = ResourceLoader.Load<StyleBox>(RedButton);
        foreach (string state in ButtonStates)
        {
            if (on && _red != null) button.AddThemeStyleboxOverride(state, _red);
            else if (!on) button.RemoveThemeStyleboxOverride(state);
        }
    }
}
