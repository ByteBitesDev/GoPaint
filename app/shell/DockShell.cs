using System.Collections.Generic;
using System.Linq;
using Godot;
using Gopaint.App.Canvas;
using Gopaint.App.Layers;
using Gopaint.App.Timeline;
using Gopaint.App.Tools;

namespace Gopaint.App.Shell;

/// <summary>
/// The window layout: menu bar and tool bar on top; the canvas surrounded by three dock <b>areas</b> (left, right,
/// bottom) behind draggable splitters; the status line at the bottom. Each area is split in two <b>sections</b>
/// (top / bottom for the side areas, left / right for the bottom area), and each section is a
/// <see cref="TabContainer"/>. All sections share one tab rearrange group, so a panel's tab can be dragged into any
/// section. Sections — and areas — with no visible panel are hidden, except while a tab is being dragged, when every
/// section shows a "drop here" tab to land on. The layout (sections, tab order, selected and hidden panels, splitter
/// offsets) is saved in <see cref="AppSettings.Layout"/> whenever it changes.
/// <para>
/// Panels are moved by reparenting, so they subscribe to app events once in <c>_Ready</c> and unsubscribe on
/// predelete — never in <c>_EnterTree</c>/<c>_ExitTree</c>, which run on every move.
/// </para>
/// </summary>
public partial class DockShell : VBoxContainer
{
    public const string Left = "left", Right = "right", Bottom = "bottom";
    private const int RearrangeGroup = 1;
    private const string PlaceholderName = "Drop here";

    /// <summary>Name of section 0 (top / left) or 1 (bottom / right) of an area, as saved in settings.</summary>
    public static string Section(string area, int index) => $"{area}.{index}";

    /// <summary>Every section a panel can be docked in, with a menu label.</summary>
    public static readonly (string Section, string Label)[] DockTargets =
    {
        (Section(Left, 0), "Left, top"), (Section(Left, 1), "Left, bottom"),
        (Section(Right, 0), "Right, top"), (Section(Right, 1), "Right, bottom"),
        (Section(Bottom, 0), "Bottom, left"), (Section(Bottom, 1), "Bottom, right"),
    };

    /// <summary>Every dockable panel: id (saved in settings), tab title, default section.</summary>
    public static readonly (string Id, string Title, string Section)[] PanelDefs =
    {
        ("colour", "Colour", Section(Right, 0)),
        ("layers", "Layers", Section(Right, 1)),
        ("timeline", "Timeline", Section(Bottom, 0)),
    };

    private AppState _app = null!;
    private readonly Dictionary<string, TabContainer> _areas = new(); // keyed by section name
    private readonly Dictionary<string, SplitContainer> _areaSplits = new(); // keyed by area name
    private readonly Dictionary<string, Control> _panels = new();
    private readonly HashSet<string> _hidden = new();
    private HSplitContainer _outer = null!, _inner = null!;
    private VSplitContainer _center = null!;
    private bool _tabDragging, _saveQueued, _applying;

    public CanvasView Canvas { get; private set; } = null!;
    public MainMenu Menu { get; private set; } = null!;
    public Label Status { get; private set; } = null!;
    public IReadOnlyDictionary<string, Control> Panels => _panels;

    public override void _Ready()
    {
        _app = AppState.Instance;
        AddThemeConstantOverride("separation", 0);

        Menu = new MainMenu(this);
        AddChild(Menu);
        AddChild(new ToolBar { Name = "ToolBar" });

        _outer = new HSplitContainer { Name = "Outer", SizeFlagsVertical = SizeFlags.ExpandFill };
        AddChild(_outer);
        _outer.AddChild(MakeArea(Left, new Vector2(230, 0)));
        _inner = new HSplitContainer { Name = "Inner", SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _outer.AddChild(_inner);
        _center = new VSplitContainer { Name = "Center", SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _inner.AddChild(_center);
        Canvas = new CanvasView { Name = "CanvasView", SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill };
        _center.AddChild(Canvas);
        _center.AddChild(MakeArea(Bottom, new Vector2(0, 170)));
        _inner.AddChild(MakeArea(Right, new Vector2(290, 0)));
        foreach (var split in new SplitContainer[] { _outer, _inner, _center }.Concat(_areaSplits.Values)) split.Dragged += _ => QueueSave();

        Status = new Label { ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        AddChild(Status);

        _panels["colour"] = new ColorPanel { Name = "Colour" };
        _panels["layers"] = new LayersPanel { Name = "Layers" };
        _panels["timeline"] = new TimelinePanel { Name = "Timeline" };

        ApplyLayout(_app.Settings.Layout ?? DefaultLayout());
    }

    /// <summary>An area: a split (vertical for the side areas, horizontal for the bottom) holding its two sections.</summary>
    private SplitContainer MakeArea(string name, Vector2 minSize)
    {
        SplitContainer split = name == Bottom ? new HSplitContainer() : new VSplitContainer();
        split.Name = name;
        split.CustomMinimumSize = minSize;
        split.AddChild(MakeSection(Section(name, 0)));
        split.AddChild(MakeSection(Section(name, 1)));
        _areaSplits[name] = split;
        return split;
    }

    private TabContainer MakeSection(string name)
    {
        var area = new TabContainer
        {
            Name = name, DragToRearrangeEnabled = true, TabsRearrangeGroup = RearrangeGroup,
            UseHiddenTabsForMinSize = false, TabFocusMode = FocusModeEnum.None,
            SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill, // halves by default
        };
        var placeholder = new Label
        {
            Name = PlaceholderName, Text = "Drop a panel tab here", HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Modulate = new Color(1, 1, 1, 0.6f),
        };
        area.AddChild(placeholder);
        area.ChildEnteredTree += _ => QueueAreaUpdate();
        area.ChildExitingTree += _ => QueueAreaUpdate();
        area.TabChanged += _ => QueueSave();
        _areas[name] = area;
        return area;
    }

    // ---------------------------------------------------------------- panels: show, hide, move

    public static string TitleOf(string id) => PanelDefs.First(p => p.Id == id).Title;

    public bool IsPanelVisible(string id) => !_hidden.Contains(id);

    /// <summary>The section a panel is docked in (e.g. "right.0").</summary>
    public string AreaOf(string id) =>
        _areas.FirstOrDefault(kv => kv.Value == _panels[id].GetParent()).Key ?? Section(Right, 0); // node names can't hold '.'


    public void SetPanelVisible(string id, bool visible)
    {
        if (visible) _hidden.Remove(id);
        else _hidden.Add(id);
        if (visible && _panels[id].GetParent() is TabContainer area) area.CurrentTab = area.GetTabIdxFromControl(_panels[id]);
        UpdateAreas();
        QueueSave();
    }

    /// <summary>Docks a panel at the end of a section's tabs (see <see cref="DockTargets"/>), shows it and selects it.</summary>
    public void MovePanel(string id, string areaName)
    {
        var panel = _panels[id];
        var area = _areas[areaName];
        if (panel.GetParent() != area)
        {
            panel.GetParent()?.RemoveChild(panel);
            area.AddChild(panel);
        }
        _hidden.Remove(id);
        UpdateAreas();
        area.CurrentTab = area.GetTabIdxFromControl(panel);
        QueueSave();
    }

    public void ResetLayout()
    {
        ApplyLayout(DefaultLayout());
        QueueSave();
    }

    // ---------------------------------------------------------------- layout

    public static LayoutData DefaultLayout()
    {
        var data = new LayoutData();
        foreach (var (id, _, area) in PanelDefs)
        {
            if (!data.Areas.TryGetValue(area, out var list)) data.Areas[area] = list = new List<string>();
            list.Add(id);
        }
        return data;
    }

    private void ApplyLayout(LayoutData data)
    {
        _applying = true;
        try
        {
            var placed = new HashSet<string>();
            foreach (var (savedName, ids) in data.Areas)
            {
                if (!_areas.TryGetValue(SectionName(savedName), out var area)) continue;
                foreach (var id in ids)
                    if (_panels.TryGetValue(id, out var panel) && placed.Add(id)) Reparent(panel, area);
            }
            foreach (var (id, _, area) in PanelDefs) // panels the saved layout doesn't know (added in a newer version)
                if (placed.Add(id)) Reparent(_panels[id], _areas[area]);

            _hidden.Clear();
            foreach (var id in data.Hidden) if (_panels.ContainsKey(id)) _hidden.Add(id);
            UpdateAreas();
            foreach (var (savedName, id) in data.Current)
                if (_areas.TryGetValue(SectionName(savedName), out var area) && _panels.TryGetValue(id, out var panel) && panel.GetParent() == area && !_hidden.Contains(id))
                    area.CurrentTab = area.GetTabIdxFromControl(panel);

            SetSplit(_outer, data.Splits.GetValueOrDefault("outer", 0));
            SetSplit(_inner, data.Splits.GetValueOrDefault("inner", 0));
            SetSplit(_center, data.Splits.GetValueOrDefault("center", 0));
            foreach (var (name, split) in _areaSplits) SetSplit(split, data.Splits.GetValueOrDefault(name, 0));
        }
        finally { _applying = false; }
    }

    /// <summary>Layouts saved before areas had sections name the area alone ("right"): that is its first section.</summary>
    private static string SectionName(string saved) => saved.Contains('.') ? saved : Section(saved, 0);

    private static void Reparent(Control panel, TabContainer area)
    {
        if (panel.GetParent() == area)
        {
            area.MoveChild(panel, -1); // keep the saved order
            return;
        }
        panel.GetParent()?.RemoveChild(panel);
        area.AddChild(panel);
    }

    private LayoutData CaptureLayout()
    {
        var data = new LayoutData();
        foreach (var (name, area) in _areas)
        {
            var ids = area.GetChildren().OfType<Control>().Select(IdOf).OfType<string>().ToList();
            if (ids.Count > 0) data.Areas[name] = ids;
            if (area.GetCurrentTabControl() is { } current && IdOf(current) is { } cid) data.Current[name] = cid;
        }
        data.Hidden = _hidden.ToList();
        data.Splits["outer"] = GetSplit(_outer);
        data.Splits["inner"] = GetSplit(_inner);
        data.Splits["center"] = GetSplit(_center);
        foreach (var (name, split) in _areaSplits) data.Splits[name] = GetSplit(split);
        return data;
    }

    // Godot 4.7 splits hold one offset per gap; ours have two children, so one gap.
    private static int GetSplit(SplitContainer s) => s.SplitOffsets is { Length: > 0 } o ? o[0] : 0;
    private static void SetSplit(SplitContainer s, int offset) => s.SplitOffsets = new[] { offset };

    private string? IdOf(Control c) => _panels.FirstOrDefault(kv => kv.Value == c).Key;

    private void QueueAreaUpdate()
    {
        if (_applying) return;
        Callable.From(() => { UpdateAreas(); QueueSave(); }).CallDeferred();
    }

    /// <summary>
    /// Applies hidden tabs and hides sections without a visible panel (all of them show while a tab is dragged), then
    /// areas whose sections are both hidden.
    /// </summary>
    private void UpdateAreas()
    {
        foreach (var area in _areas.Values)
        {
            int visiblePanels = 0;
            for (int i = 0; i < area.GetTabCount(); i++)
            {
                var c = area.GetTabControl(i);
                if (c.Name == PlaceholderName) continue;
                bool hidden = IdOf(c) is { } id && _hidden.Contains(id);
                area.SetTabHidden(i, hidden);
                if (!hidden) visiblePanels++;
            }
            var placeholder = area.GetNodeOrNull<Control>(PlaceholderName);
            if (placeholder is not null) area.SetTabHidden(area.GetTabIdxFromControl(placeholder), visiblePanels > 0 || !_tabDragging);
            area.Visible = visiblePanels > 0 || _tabDragging;
        }
        foreach (var split in _areaSplits.Values)
            split.Visible = split.GetChildren().OfType<Control>().Any(c => c.Visible);
    }

    private void QueueSave()
    {
        if (_applying || _saveQueued || !IsInsideTree()) return;
        _saveQueued = true;
        GetTree().CreateTimer(0.5).Timeout += () =>
        {
            if (_saveQueued) SaveLayoutNow();
        };
    }

    /// <summary>Writes the layout immediately (window closing, or a pending debounced save must not be lost).</summary>
    public void SaveLayoutNow()
    {
        _saveQueued = false;
        _app.Settings.Layout = CaptureLayout();
        _app.SaveSettings();
    }

    public override void _Notification(int what)
    {
        if (what == NotificationWMCloseRequest && _saveQueued) SaveLayoutNow();
        if (what == NotificationDragBegin)
        {
            if (IsTabDrag(GetViewport().GuiGetDragData()))
            {
                _tabDragging = true;
                UpdateAreas();
            }
        }
        else if (what == NotificationDragEnd && _tabDragging)
        {
            _tabDragging = false;
            QueueAreaUpdate();
        }
    }

    /// <summary>
    /// A TabContainer tab being dragged. Godot 4.7 sends <c>{type: "tab", tab_type: "tab_container_tab"}</c>; older
    /// versions sent <c>type: "tab_container_tab"</c>.
    /// </summary>
    private static bool IsTabDrag(Variant data)
    {
        if (data.VariantType != Variant.Type.Dictionary) return false;
        var d = data.AsGodotDictionary();
        return (d.TryGetValue("tab_type", out var tabType) && tabType.AsString() == "tab_container_tab")
            || (d.TryGetValue("type", out var type) && type.AsString() == "tab_container_tab");
    }

    /// <summary>The tab-bar rectangle of a panel's tab, in global coordinates (dev automation).</summary>
    internal Rect2 TabGlobalRect(string id)
    {
        var area = (TabContainer)_panels[id].GetParent();
        var bar = area.GetTabBar();
        var r = bar.GetTabRect(area.GetTabIdxFromControl(_panels[id]));
        return new Rect2(bar.GetGlobalTransform() * r.Position, r.Size);
    }

    /// <summary>Global rectangle of a section's tab bar (dev automation).</summary>
    internal Rect2 AreaTabBarGlobalRect(string section) => _areas[section].GetTabBar().GetGlobalRect();
}
