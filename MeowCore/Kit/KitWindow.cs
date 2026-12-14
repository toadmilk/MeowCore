using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Godot;

namespace Astrolabe.UI;

/// <summary>
/// A game-styled window: crafting-panel frame, teal title ribbon, drag by the title bar, close button.
/// Put your controls in <see cref="Body"/>; buttons for the title bar go in <see cref="HeaderExtras"/>.
/// The window fits its content but never the screen's edges (the body scrolls instead), can be resized from the
/// corner grip (remembered per window), and follows the mod window size set in the Mods menu.
/// </summary>
sealed partial class KitWindow
{
    readonly CanvasLayer _layer;
    readonly Label _title;
    readonly Label _sub;
    readonly Button _close;
    readonly ScrollContainer _scroll;
    readonly Vector2 _baseMin;
    readonly string _key;
    bool _dragging, _resizing;
    bool _placed;
    int _change;          // counts content changes, so only the last one in a burst refits
    int _settle;          // the same for page switches and Refit
    bool _resizeMoved;    // the corner was dragged, not only clicked
    // Where the window belongs (centred, or where it was dragged). Keeping it on screen moves it only for as long as
    // it doesn't fit there, so a window that is briefly tall while it settles doesn't stay pushed up.
    Vector2 _home;
    Vector2 _resizeFrom, _sizeFrom;

    // Windows stack in the order they were last opened or clicked (canvas layers 64 and up; Godot caps them at 128).
    // Every mod's windows, bottom to top, so clicking one brings it above the others whichever mod made them.
    static List<CanvasLayer> Stack => Shared.Get("stack", () => new List<CanvasLayer>());
    static readonly System.Collections.Generic.List<KitWindow> s_all = new();
    static bool s_guard;

    /// <summary>A click anywhere that is not the focused text or number box takes the focus off it (cards and labels
    /// swallow clicks, so the window frame alone can't see them). Runs on the game window's own input event, which
    /// sees every click before the controls do; nothing runs between clicks.</summary>
    static void FocusGuard(InputEvent e)
    {
        if (e is not InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left or MouseButton.Right }) return;
        Viewport? vp = ((SceneTree)Engine.GetMainLoop()).Root;
        Control? f = vp?.GuiGetFocusOwner();
        if (f == null || f is not (LineEdit or TextEdit)) return;
        KitWindow? w = s_all.Find(x => x._layer.Visible && x.Root.IsAncestorOf(f));
        if (w == null) return;
        Control? hovered = vp!.GuiGetHoveredControl();
        // Still on the box (or its SpinBox around it): keep the focus.
        if (hovered != null && (hovered == f || f.IsAncestorOf(hovered) || (hovered is SpinBox && hovered.IsAncestorOf(f)))) return;
        f.ReleaseFocus();
    }

    /// <summary>The window frame. Size it with CustomMinimumSize.</summary>
    public PanelContainer Root { get; }

    /// <summary>Where the window's content goes.</summary>
    public VBoxContainer Body { get; }

    /// <summary>Extra buttons shown in the title bar, left of Close.</summary>
    public HBoxContainer HeaderExtras { get; }

    public event Action? Opened;
    public event Action? Closed;

    public bool Visible => _layer.Visible;

    public KitWindow(string title, string subtitle = "", Vector2? size = null, int layer = 64)
    {
        _layer = new CanvasLayer { Layer = layer, Visible = false, Name = "KitWindow_" + title.Replace(' ', '_') };

        _key = title;
        _baseMin = size ?? new Vector2(760, 520);
        Root = new PanelContainer { Theme = Kit.Theme, CustomMinimumSize = _baseMin, MouseFilter = Control.MouseFilterEnum.Stop };
        _layer.AddChild(Root);

        var column = new VBoxContainer();
        column.AddThemeConstantOverride("separation", 10);
        Root.AddChild(column);

        // Title bar: ribbon with the title, then extras and Close. Dragging it moves the window.
        var bar = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Stop, MouseDefaultCursorShape = Control.CursorShape.Move };
        column.AddChild(bar);

        var ribbon = new PanelContainer { ThemeTypeVariation = "Ribbon", MouseFilter = Control.MouseFilterEnum.Pass };
        var ribbonRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _title = Kit.Label(title, Colors.White, 20, "Heading");
        _title.MouseFilter = Control.MouseFilterEnum.Ignore;
        ribbonRow.AddChild(_title);
        ribbon.AddChild(ribbonRow);
        bar.AddChild(ribbon);

        _sub = Kit.Label(subtitle, null, 13, "Dim");
        _sub.MouseFilter = Control.MouseFilterEnum.Ignore;
        _sub.Visible = subtitle.Length > 0;
        bar.AddChild(_sub);

        Control spacer = Kit.Spacer();
        spacer.MouseFilter = Control.MouseFilterEnum.Pass;
        bar.AddChild(spacer);

        HeaderExtras = new HBoxContainer();
        bar.AddChild(HeaderExtras);

        _tourBtn = Kit.Btn("Tour", OnTourButton);
        _tourBtn.Visible = false;
        _tourBtn.TooltipText = "A short walk through this window, pointing at each part";
        bar.AddChild(_tourBtn);

        _help = Kit.Btn("Help", ToggleHelp);
        _help.Visible = false;
        _help.TooltipText = "How this works";
        bar.AddChild(_help);

        _close = Kit.Btn("Close", Close);
        bar.AddChild(_close);

        Root.GuiInput += e =>
        {
            if (e is not InputEventMouseButton { Pressed: true }) return;
            BringToFront();
            // A click on empty space takes the focus off a text or number box, as it does in the game's own panels.
            DropFocus();
        };
        bar.GuiInput += OnBarInput;
        ribbon.GuiInput += OnBarInput;
        spacer.GuiInput += OnBarInput;

        // Help: a scrolling panel above the body, shown by the Help button once SetHelp has been called.
        _helpCard = new PanelContainer { ThemeTypeVariation = "Card", Visible = false };
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(0, 260), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _helpText = new RichTextLabel { BbcodeEnabled = true, FitContent = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ScrollActive = false };
        _helpText.AddThemeFontSizeOverride("normal_font_size", 14);
        _helpText.AddThemeFontSizeOverride("bold_font_size", 15);
        _helpText.MetaClicked += meta => OS.ShellOpen(meta.AsString());
        scroll.AddChild(_helpText);
        _helpCard.AddChild(scroll);
        column.AddChild(_helpCard);

        // The body scrolls when the window is smaller than its content (small screens, or resized by hand).
        _scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        Body = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _scroll.AddChild(Body);
        column.AddChild(_scroll);
        // Content that grows (a longer list, a new row) grows the window; it only shrinks back when reopened or on
        // another page. Measured once the change has settled: while a list is rebuilt the old rows are still there for
        // a frame (QueueFree) and wrapped text is briefly tall, which would grow the window for nothing.
        Body.MinimumSizeChanged += () =>
        {
            if (!_layer.Visible) return;
            int change = ++_change;
            ((SceneTree)Engine.GetMainLoop()).CreateTimer(0.05).Timeout += () =>
            {
                if (change != _change || !_layer.Visible) return;
                if (Sized) SqueezeTables(_scroll.Size.Y); else Fit(shrink: false);
            };
        };

        // Corner grip: drag to resize, double-click to go back to fitting the content.
        var grip = new Control
        {
            CustomMinimumSize = new Vector2(18, 18),
            MouseDefaultCursorShape = Control.CursorShape.Fdiagsize,
            MouseFilter = Control.MouseFilterEnum.Stop,
            TooltipText = "Drag to resize (each tab keeps its own size). Double-click to fit the content again.",
            SizeFlagsVertical = Control.SizeFlags.ShrinkEnd,
        };
        grip.Draw += () =>
        {
            for (int i = 0; i < 3; i++)
            {
                float o = 5 + i * 5;
                grip.DrawLine(new Vector2(18, o), new Vector2(o, 18), Kit.Dim, 2);
            }
        };
        grip.GuiInput += OnGripInput;
        var gripRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        Control gs = Kit.Spacer();
        gs.MouseFilter = Control.MouseFilterEnum.Ignore;
        gripRow.AddChild(gs);
        gripRow.AddChild(grip);
        gripRow.AddThemeConstantOverride("separation", 0);
        column.AddChild(gripRow);

        _layer.Scale = Vector2.One * WindowPrefs.Scale;
        WindowPrefs.ScaleChanged += OnScale;
        WindowPrefs.WasReset += OnReset;
        s_all.Add(this);
        if (!s_guard)
        {
            s_guard = true;
            ((SceneTree)Engine.GetMainLoop()).Root.WindowInput += FocusGuard;
        }
        ((SceneTree)Engine.GetMainLoop()).Root.AddChild(_layer);
    }

    /// <summary>True once the page showing has been resized by hand: it keeps that size instead of fitting its content.</summary>
    bool Sized => WindowPrefs.SizeOf(SizeKey) != null;

    // Each page (a tab, a section) has its own size: its content's, or the size you dragged it to.
    string _page = "";
    string SizeKey => _page.Length == 0 ? _key : _key + "#" + _page;

    /// <summary>
    /// The window now shows another page (a tab or a section). It takes that page's own size: fitted to what's on it
    /// (growing or shrinking), or the size you dragged that page to. Double-clicking the corner resets only that page.
    /// </summary>
    public void SetPage(string page)
    {
        if (page == _page) return;
        _page = page;
        // Once the switch has laid out (a frame or two), so the new page's size is known.
        Settle();
    }

    /// <summary>Fits the window to what it shows now, shrinking too (after showing or hiding a part of it).</summary>
    public void Refit() => Settle();

    void Settle()
    {
        _change++;   // a pending grow from before the switch no longer applies
        int settle = ++_settle;
        Callable.From(() => { if (_layer.Visible && settle == _settle) { Layout(); KeepOnScreen(); } }).CallDeferred();
        ((SceneTree)Engine.GetMainLoop()).CreateTimer(0.05).Timeout += () =>
        {
            if (!_layer.Visible || settle != _settle) return;
            Layout();
            KeepOnScreen();
        };
    }

    /// <summary>The screen in this window's units (the Mods menu scale applied).</summary>
    Vector2 Screen => Root.GetViewportRect().Size / WindowPrefs.Scale;

    void DropFocus()
    {
        Control? f = Root.GetViewport()?.GuiGetFocusOwner();
        if (f != null && Root.IsAncestorOf(f)) f.ReleaseFocus();
    }

    void OnScale()
    {
        _layer.Scale = Vector2.One * WindowPrefs.Scale;
        if (_layer.Visible) { Layout(); Callable.From(KeepOnScreen).CallDeferred(); }
    }

    /// <summary>
    /// "Fit all windows again": every page's size and the window's place were forgotten. An open window refits the page
    /// it shows and moves to the middle of the screen, as when first opened; a closed one does that the next time it opens.
    /// </summary>
    void OnReset()
    {
        _placed = false;
        _resizing = _dragging = false;
        if (!_layer.Visible) return;
        Root.Size = Vector2.Zero;
        Layout();
        // Wrapped text and tables settle over a frame or two at the new width; fit again once they have, then centre.
        ((SceneTree)Engine.GetMainLoop()).CreateTimer(0.05).Timeout += () =>
        {
            if (!_layer.Visible) return;
            Layout();
            Center();
        };
    }

    /// <summary>Sizes the window: the saved size, or the content's size; either way no bigger than the screen.</summary>
    void Layout()
    {
        Vector2 screen = Screen;
        Vector2 room = new(Mathf.Max(320, screen.X - 24), Mathf.Max(240, screen.Y - 24));
        if (WindowPrefs.SizeOf(SizeKey) is Vector2 saved)
        {
            Root.CustomMinimumSize = Vector2.Zero;
            _scroll.CustomMinimumSize = Vector2.Zero;
            Root.Size = new Vector2(Mathf.Min(saved.X, room.X), Mathf.Min(saved.Y, room.Y));
            SqueezeTables(Root.Size.Y - Root.GetCombinedMinimumSize().Y - 8);
            return;
        }
        Fit();
    }

    void Fit() => Fit(shrink: true);

    void Fit(bool shrink)
    {
        if (Sized) return;
        Vector2 screen = Screen;
        Vector2 want = Body.GetCombinedMinimumSize();
        if (!shrink) want = new Vector2(Mathf.Max(want.X, _scroll.Size.X), Mathf.Max(want.Y, _scroll.Size.Y));
        // Room for the body: the screen less the frame, title bar, help and grip around it.
        float chromeY = Root.GetCombinedMinimumSize().Y - _scroll.CustomMinimumSize.Y + 8;
        float chromeX = 48;
        // Tables give up height first, so the window only scrolls when even short tables don't fit.
        SqueezeTables(screen.Y - 24 - chromeY);
        want = Body.GetCombinedMinimumSize();
        if (!shrink) want = new Vector2(Mathf.Max(want.X, _scroll.Size.X), Mathf.Max(want.Y, _scroll.Size.Y));
        _scroll.CustomMinimumSize = new Vector2(
            Mathf.Min(want.X, Mathf.Max(200, screen.X - 24 - chromeX)),
            Mathf.Min(want.Y, Mathf.Max(160, screen.Y - 24 - chromeY)));
        Root.CustomMinimumSize = new Vector2(Mathf.Min(_baseMin.X, screen.X - 24), Mathf.Min(_baseMin.Y, screen.Y - 24));
        Root.ResetSize();
        if (_placed) Callable.From(KeepOnScreen).CallDeferred();
    }

    // Tables (Tree controls set to fill the height) at their own minimum height, before squeezing.
    readonly Dictionary<Tree, float> _tableMin = new();
    const float TableFloor = 150;

    /// <summary>
    /// Shortens the visible tables so the body fits <paramref name="room"/>, none below <see cref="TableFloor"/>, instead
    /// of the whole window scrolling around a table that scrolls too. Each table's own minimum comes back when there is room.
    /// </summary>
    void SqueezeTables(float room)
    {
        foreach (var (t, h) in _tableMin)
            if (GodotObject.IsInstanceValid(t)) t.CustomMinimumSize = new Vector2(t.CustomMinimumSize.X, h);
        _tableMin.Clear();
        float over = Body.GetCombinedMinimumSize().Y - room;
        if (over <= 0) return;
        foreach (Tree t in Tables(Body))
        {
            float h = t.CustomMinimumSize.Y, cut = Mathf.Min(over, h - TableFloor);
            if (cut <= 0) continue;
            _tableMin[t] = h;
            t.CustomMinimumSize = new Vector2(t.CustomMinimumSize.X, h - cut);
            over -= cut;
            if (over <= 0) break;
        }
    }

    static IEnumerable<Tree> Tables(Node n)
    {
        foreach (Node c in n.GetChildren())
        {
            if (c is CanvasItem { Visible: false }) continue;
            if (c is Tree t) { if ((t.SizeFlagsVertical & Control.SizeFlags.Expand) != 0) yield return t; }
            else foreach (Tree x in Tables(c)) yield return x;
        }
    }

    void OnGripInput(InputEvent e)
    {
        if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left } mb)
        {
            if (mb.DoubleClick)
            {
                _resizing = false;
                WindowPrefs.SetSize(SizeKey, null);
                Layout();
                Callable.From(KeepOnScreen).CallDeferred();
                return;
            }
            if (mb.Pressed)
            {
                _resizing = true;
                _resizeMoved = false;
                BringToFront();
                _resizeFrom = Root.GetGlobalMousePosition();
                _sizeFrom = Root.Size;
                Root.CustomMinimumSize = Vector2.Zero;
                _scroll.CustomMinimumSize = Vector2.Zero;
            }
            else if (_resizing)
            {
                _resizing = false;
                // Only a drag keeps a size; a click (or the release after a double-click) leaves it fitting its content.
                if (_resizeMoved) WindowPrefs.SetSize(SizeKey, Root.Size);
                else Layout();
            }
        }
        else if (e is InputEventMouseMotion && _resizing)
        {
            Vector2 screen = Screen;
            Vector2 s = _sizeFrom + Root.GetGlobalMousePosition() - _resizeFrom;
            if ((s - _sizeFrom).LengthSquared() >= 4) _resizeMoved = true;
            Root.Size = new Vector2(
                Mathf.Clamp(s.X, 360, Mathf.Max(360, screen.X - Root.Position.X)),
                Mathf.Clamp(s.Y, 240, Mathf.Max(240, screen.Y - Root.Position.Y))).Round();
        }
    }

    readonly Button _help;
    readonly PanelContainer _helpCard;
    readonly RichTextLabel _helpText;

    /// <summary>Adds a Help button to the title bar that shows this text (BBCode: [b], [i], [url=...]) above the window's body.</summary>
    public void SetHelp(string bbcode)
    {
        _helpText.Text = bbcode;
        _help.Visible = bbcode.Length > 0;
    }

    void ToggleHelp()
    {
        _helpCard.Visible = !_helpCard.Visible;
        _help.Text = _helpCard.Visible ? "Hide help" : "Help";
        Settle();
    }

    /// <summary>Text on the Close button, e.g. "Close (F6)".</summary>
    public string CloseText { get => _close.Text; set => _close.Text = value; }

    public string Title { get => _title.Text; set => _title.Text = value; }

    public string Subtitle
    {
        get => _sub.Text;
        set { _sub.Text = value; _sub.Visible = value.Length > 0; }
    }

    public void Open()
    {
        if (_layer.Visible) return;
        _layer.Visible = true;
        BringToFront();
        Layout();   // the saved size, or shrink back to the content's size
        // Containers settle over a frame or two. While they do, wrapped text is briefly tall (narrow before the width
        // settles) and only grows the window, so fit again once settled, then place it and keep it on screen.
        // Unseen until then, so it doesn't flicker from where the tall frame put it.
        Root.Modulate = new Color(1, 1, 1, 0);
        ((SceneTree)Engine.GetMainLoop()).CreateTimer(0.05).Timeout += () =>
        {
            Root.Modulate = Colors.White;
            if (!_layer.Visible) return;
            Layout();
            if (!_placed) Center(); else KeepOnScreen();
        };
        Opened?.Invoke();
        OfferTour();
    }

    public void Close()
    {
        if (!_layer.Visible) return;
        DropFocus();
        _layer.Visible = false;
        _dragging = _resizing = false;
        EndTour();
        Toured();
        Closed?.Invoke();
    }

    public void Toggle()
    {
        if (_layer.Visible) Close(); else Open();
    }

    /// <summary>Removes the window for good.</summary>
    public void Free()
    {
        EndTour();
        Stack.Remove(_layer);
        s_all.Remove(this);
        WindowPrefs.ScaleChanged -= OnScale;
        WindowPrefs.WasReset -= OnReset;
        _layer.QueueFree();
    }

    void Center()
    {
        Vector2 screen = Screen;
        // Where it was last dragged to, else the middle of the screen.
        _home = WindowPrefs.PositionOf(_key) ?? ((screen - Root.Size) / 2).Floor();
        _placed = true;
        KeepOnScreen();
    }

    void KeepOnScreen()
    {
        Vector2 screen = Screen;
        Vector2 max = new(Mathf.Max(0, screen.X - Root.Size.X), Mathf.Max(0, screen.Y - Root.Size.Y));
        Vector2 at = _placed ? _home : Root.Position;
        Root.Position = new Vector2(Mathf.Clamp(at.X, 0, max.X), Mathf.Clamp(at.Y, 0, max.Y));
    }

    /// <summary>Puts this window above every other kit window.</summary>
    public void BringToFront()
    {
        List<CanvasLayer> stack = Stack;
        stack.RemoveAll(l => !GodotObject.IsInstanceValid(l));
        if (stack.Count > 0 && stack[^1] == _layer) return;
        stack.Remove(_layer);
        stack.Add(_layer);
        for (int i = 0; i < stack.Count; i++) stack[i].Layer = Mathf.Min(64 + i, 127);
    }

    Vector2 _grab;   // where in the window the mouse grabbed it

    void OnBarInput(InputEvent e)
    {
        if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left } mb)
        {
            if (_dragging && !mb.Pressed) WindowPrefs.SetPosition(_key, Root.Position);   // opens here next time
            _dragging = mb.Pressed;
            if (mb.Pressed)
            {
                BringToFront();
                _grab = Root.GetGlobalMousePosition() - Root.Position;
            }
        }
        else if (e is InputEventMouseMotion && _dragging)
        {
            // Follow the mouse from the grab point (not by adding deltas, which drift once the window hits an edge).
            Vector2 screen = Screen;
            Vector2 p = Root.GetGlobalMousePosition() - _grab;
            Root.Position = new Vector2(Mathf.Clamp(p.X, -Root.Size.X + 80, screen.X - 80), Mathf.Clamp(p.Y, 0, screen.Y - 40)).Round();
            _home = Root.Position;
        }
    }
}

/// <summary>
/// Mod window settings shared by every mod: the size scale (Mods menu), each window's hand-set size and place, and
/// which windows' tours were offered. Saved in mods\windows.json. Every copy of the kit uses the same document.
/// </summary>
static class WindowPrefs
{
    static string FilePath => Path.Combine(KitPaths.Mods, "windows.json");
    static JsonObject D => Shared.Get("prefs", Load);
    static List<Action> ScaleHandlers => Shared.Get("scaleChanged", () => new List<Action>());

    /// <summary>The scale changed (refit each open window).</summary>
    public static event Action? ScaleChanged
    {
        add { if (value != null) ScaleHandlers.Add(value); }
        remove { if (value != null) ScaleHandlers.Remove(value); }
    }

    static void RaiseScale()
    {
        foreach (Action a in ScaleHandlers.ToArray())
            try { a(); } catch (Exception e) { KitLog.Write("Kit: window refit failed: " + e.Message); }
    }

    /// <summary>Mod windows' size on top of the game's own UI scale: 0.7 to 1.5.</summary>
    public static float Scale => Math.Clamp((float)Num(D["Scale"], 1), 0.7f, 1.5f);

    public static void SetScale(float scale)
    {
        D["Scale"] = (double)Math.Clamp(scale, 0.7f, 1.5f);   // doubles: what JSON numbers read back as
        Save();
        RaiseScale();
    }

    public static Vector2? SizeOf(string window) => Pair("Sizes", window);
    public static void SetSize(string window, Vector2? size) => SetPair("Sizes", window, size);
    public static Vector2? PositionOf(string window) => Pair("Positions", window);
    public static void SetPosition(string window, Vector2 at) => SetPair("Positions", window, at);

    static List<Action> ResetHandlers => Shared.Get("sizesReset", () => new List<Action>());

    /// <summary>Every window's sizes and place were forgotten (see <see cref="ResetSizes"/>).</summary>
    public static event Action? WasReset
    {
        add { if (value != null) ResetHandlers.Add(value); }
        remove { if (value != null) ResetHandlers.Remove(value); }
    }

    /// <summary>Every window, and every tab in it, back to fitting its content, centred on screen.</summary>
    public static void ResetSizes()
    {
        D["Sizes"] = new JsonObject();
        D["Positions"] = new JsonObject();
        Save();
        foreach (Action a in ResetHandlers.ToArray())
            try { a(); } catch (Exception e) { KitLog.Write("Kit: window reset failed: " + e.Message); }
    }

    /// <summary>True once the window's tour was offered (taken, or the window closed).</summary>
    public static bool Toured(string window) => List("Toured").Any(n => n?.GetValue<string>() == window);

    public static void MarkToured(string window)
    {
        if (Toured(window)) return;
        List("Toured").Add(window);
        Save();
    }

    static double Num(JsonNode? n, double fallback)
    {
        try { return n?.GetValue<double>() ?? fallback; } catch { return fallback; }
    }

    static JsonObject Obj(string name)
    {
        if (D[name] is JsonObject o) return o;
        var made = new JsonObject();
        D[name] = made;
        return made;
    }

    static JsonArray List(string name)
    {
        if (D[name] is JsonArray a) return a;
        var made = new JsonArray();
        D[name] = made;
        return made;
    }

    static Vector2? Pair(string group, string window) =>
        Obj(group)[window] is JsonArray a && a.Count == 2 ? new Vector2((float)Num(a[0], 0), (float)Num(a[1], 0)) : null;

    static void SetPair(string group, string window, Vector2? v)
    {
        if (v is Vector2 p) Obj(group)[window] = new JsonArray((double)p.X, (double)p.Y);
        else Obj(group).Remove(window);
        Save();
    }

    static JsonObject Load()
    {
        JsonObject d;
        try { d = File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject ?? new() : new(); }
        catch { d = new(); }
        // Tours offered before the kit kept track here were noted in loader-state.json (Astrolabe Loader 0.3).
        if (d["Toured"] == null)
            try
            {
                string old = Path.Combine(KitPaths.Mods, "loader-state.json");
                if (File.Exists(old) && JsonNode.Parse(File.ReadAllText(old))?["Toured"] is JsonArray t)
                    d["Toured"] = JsonNode.Parse(t.ToJsonString());
            }
            catch { }
        return d;
    }

    static void Save()
    {
        try { File.WriteAllText(FilePath, D.ToJsonString()); }
        catch (Exception e) { KitLog.Write("Kit: could not save windows.json: " + e.Message); }
    }
}
