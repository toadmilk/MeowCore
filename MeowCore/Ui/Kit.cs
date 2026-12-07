using System;
using System.Reflection;
using Godot;

namespace Meowcore;

/// <summary>
/// The Astrolabe loader's UI kit: game-styled windows, the game's own button and panel textures and fonts.
/// Its types are internal to MelvorModLoader.dll, so they are reached by reflection; every signature here was
/// read from the installed loader (Astrolabe 0.5.8). Without the kit (another loader, or a later version that
/// changed it) every member returns null and <see cref="Ui"/> falls back to a plain look.
/// </summary>
public static class AKit
{
    const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    static readonly Type? s_kit = Type.GetType("Astrolabe.UI.Kit, MelvorModLoader");

    /// <summary>Astrolabe.UI.KitWindow.</summary>
    public static readonly Type? WindowType = Type.GetType("Astrolabe.UI.KitWindow, MelvorModLoader");

    /// <summary>Astrolabe.UI.WindowPrefs (saved window sizes and places).</summary>
    public static readonly Type? PrefsType = Type.GetType("Astrolabe.UI.WindowPrefs, MelvorModLoader");

    public static bool Available => s_kit != null && WindowType != null;

    static object? Call(string name, params object?[] args)
    {
        try { return s_kit?.GetMethod(name, S)?.Invoke(null, args); }
        catch { return null; }
    }

    static string Str(string field, string fallback)
    {
        try { return s_kit?.GetField(field, S)?.GetValue(null) as string ?? fallback; }
        catch { return fallback; }
    }

    // ---- texture paths, as the kit names them ----
    public static string ButtonTex => Str("Button", "res://Assets/UI/Textures/Buttons/TEX_Button_Normal.png");
    public static string ButtonHoverTex => Str("ButtonHover", "res://Assets/UI/Textures/Buttons/TEX_Button_Hover.png");
    public static string ButtonPressedTex => Str("ButtonPressed", "res://Assets/UI/Textures/Buttons/TEX_Button_Pressed.png");
    public static string ActionButtonTex => Str("ActionButton", "res://Assets/UI/Textures/Buttons/TEX_ActionButton_Normal.png");
    public static string PanelTex => Str("Panel", "res://Assets/UI/Textures/TEX_Crafting_14.png");
    public static string RibbonTex => Str("Ribbon", "res://Assets/UI/Textures/TEX_FrameHeader_1.png");
    public static string TooltipTex => Str("Tooltip", "res://Assets/UI/Textures/Tooltips/TEX_Tooltip_Dark_Large.png");

    /// <summary>Kit.Theme: type variations "Heading", "Dim", "ActionButton", "Tab", "Card", "Ribbon".</summary>
    public static Theme? Theme
    {
        get { try { return s_kit?.GetProperty("Theme", S)?.GetValue(null) as Theme; } catch { return null; } }
    }

    /// <summary>Kit.Box(string texture, int padX, int padY, Color? flat = null): a 9-sliced box from a game texture.</summary>
    public static StyleBox? Box(string tex, int padX, int padY) => Call("Box", tex, padX, padY, null) as StyleBox;

    /// <summary>Kit.Tex(string path): a texture from the game's pack, or null.</summary>
    public static Texture2D? Tex(string path) => Call("Tex", path) as Texture2D;

    /// <summary>Kit.Heading(string text).</summary>
    public static Label? Heading(string text) => Call("Heading", text) as Label;

    /// <summary>Kit.Hint(string text, int width = 560): a dim wrapping line of detail.</summary>
    public static Label? Hint(string text, int width) => Call("Hint", text, width) as Label;

    /// <summary>Kit.Btn(string text, Action onPress, bool action = false).</summary>
    public static Button? Btn(string text, Action onPress, bool action) => Call("Btn", text, onPress, action) as Button;

    /// <summary>Kit.Check(string text, bool on = false, Action&lt;bool&gt; changed = null, string tip = "").</summary>
    public static CheckBox? Check(string text, bool on, Action<bool> changed, string tip = "") => Call("Check", text, on, changed, tip) as CheckBox;

    /// <summary>Kit.Icon(Texture2D source, int size = 20): a shrunk copy of a game icon, cached.</summary>
    public static Texture2D? Icon(Texture2D source, int size) => Call("Icon", source, size) as Texture2D;

    /// <summary>Kit.Rarity(double? chance): the game's colour for a drop by its chance per roll, or null.</summary>
    public static Color? Rarity(double? chance) => Call("Rarity", chance) as Color?;
}
