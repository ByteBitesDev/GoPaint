using System;
using Godot;
using Gopaint.Core.Painting;

namespace Gopaint.App.Tools;

/// <summary>
/// Top tool bar (docked by M6): tool buttons, foreground / background colour swatches with swap, and the current
/// tool's options — size / opacity / stabilizer for brush and eraser, source / tolerance / expand / close gaps for
/// fill. Built from containers in code; option widgets are created once and shown per tool. Buttons and sliders
/// don't take keyboard focus so the canvas keeps its shortcuts; spin boxes give it back after Enter.
/// </summary>
public partial class ToolBar : PanelContainer
{
    private AppState _app = null!;
    private readonly ButtonGroup _toolGroup = new();
    private Button _brush = null!, _eraser = null!, _fill = null!, _picker = null!;
    private ColorRect _foreground = null!, _background = null!;
    private HBoxContainer _brushOptions = null!, _fillOptions = null!;
    private Label _pickerHint = null!;
    private SpinBox _size = null!, _expand = null!, _gaps = null!;
    private HSlider _opacity = null!, _tolerance = null!;
    private Label _opacityValue = null!, _toleranceValue = null!;
    private OptionButton _stabilizer = null!, _source = null!;
    private bool _syncing;

    public override void _Ready()
    {
        _app = AppState.Instance;
        var margin = new MarginContainer();
        foreach (var side in new[] { "left", "right" }) margin.AddThemeConstantOverride("margin_" + side, 6);
        foreach (var side in new[] { "top", "bottom" }) margin.AddThemeConstantOverride("margin_" + side, 3);
        AddChild(margin);
        var bar = new HFlowContainer(); // wraps on narrow windows instead of pushing the docks off-screen
        bar.AddThemeConstantOverride("h_separation", 6);
        margin.AddChild(bar);

        _brush = ToolButton("Brush", "Brush  (B)", ToolKind.Brush);
        _eraser = ToolButton("Eraser", "Eraser  (E) — or flip the pen", ToolKind.Eraser);
        _fill = ToolButton("Fill", "Fill bucket  (G)", ToolKind.Fill);
        _picker = ToolButton("Pick", "Eyedropper  (I) — or hold Alt with any tool", ToolKind.Eyedropper);
        foreach (var b in new[] { _brush, _eraser, _fill, _picker }) bar.AddChild(b);

        bar.AddChild(new VSeparator());
        var swatches = new Control { CustomMinimumSize = new Vector2(34, 28), TooltipText = "Foreground / background colour" };
        _background = new ColorRect { Position = new Vector2(12, 10), Size = new Vector2(20, 18), MouseFilter = MouseFilterEnum.Ignore };
        _foreground = new ColorRect { Position = new Vector2(2, 2), Size = new Vector2(20, 18), MouseFilter = MouseFilterEnum.Ignore };
        swatches.AddChild(_background);
        swatches.AddChild(_foreground);
        bar.AddChild(swatches);
        bar.AddChild(Button("Swap", "Swap foreground and background  (X)", _app.SwapColors));
        bar.AddChild(new VSeparator());

        // Brush / eraser options.
        _brushOptions = new HBoxContainer();
        _brushOptions.AddThemeConstantOverride("separation", 6);
        _brushOptions.AddChild(new Label { Text = "Size" });
        _size = Spin(1, 1000, "Diameter in pixels  ( [ / ] )", v => _app.UpdateCurrentBrush(b => b with { Diameter = (float)v }));
        _brushOptions.AddChild(_size);
        _brushOptions.AddChild(new Label { Text = "Opacity" });
        (_opacity, _opacityValue) = Slider(_brushOptions, "Stroke opacity", v => _app.UpdateCurrentBrush(b => b with { Opacity = (float)v / 100f }));
        _brushOptions.AddChild(new Label { Text = "Stabilizer" });
        _stabilizer = new OptionButton { FocusMode = FocusModeEnum.None, TooltipText = "Smooths the line  (S cycles)" };
        foreach (var kind in Enum.GetValues<StabilizerKind>()) _stabilizer.AddItem(kind == StabilizerKind.PulledString ? "Pulled string" : kind.ToString(), (int)kind);
        _stabilizer.ItemSelected += i => { if (!_syncing) SetStabilizer((StabilizerKind)_stabilizer.GetItemId((int)i)); };
        _brushOptions.AddChild(_stabilizer);
        bar.AddChild(_brushOptions);

        // Fill options.
        _fillOptions = new HBoxContainer();
        _fillOptions.AddThemeConstantOverride("separation", 6);
        _fillOptions.AddChild(new Label { Text = "Borders from" });
        _source = new OptionButton { FocusMode = FocusModeEnum.None, TooltipText = "Which pixels stop the fill" };
        _source.AddItem("Visible picture", (int)FillSource.Picture);
        _source.AddItem("Active layer", (int)FillSource.ActiveLayer);
        _source.ItemSelected += i => { if (!_syncing) _app.UpdateFill(f => f with { Source = (FillSource)_source.GetItemId((int)i) }); };
        _fillOptions.AddChild(_source);
        _fillOptions.AddChild(new Label { Text = "Tolerance" });
        (_tolerance, _toleranceValue) = Slider(_fillOptions, "How different a colour may be and still fill",
            v => _app.UpdateFill(f => f with { Tolerance = (float)v / 100f }));
        _fillOptions.AddChild(new Label { Text = "Expand" });
        _expand = Spin(0, FillSettings.MaxExpand, "Grow the fill this many pixels under the lines (hides light halos)",
            v => _app.UpdateFill(f => f with { Expand = (int)v }));
        _fillOptions.AddChild(_expand);
        _fillOptions.AddChild(new Label { Text = "Close gaps" });
        _gaps = Spin(0, FillSettings.MaxCloseGaps, "Treat gaps in the lines up to about this many pixels as closed (0 = off)",
            v => _app.UpdateFill(f => f with { CloseGaps = (int)v }));
        _fillOptions.AddChild(_gaps);
        bar.AddChild(_fillOptions);

        _pickerHint = new Label { Text = "Click or drag to pick the visible colour · hold Alt to pick with any tool", Modulate = new Color(1, 1, 1, 0.7f) };
        bar.AddChild(_pickerHint);

        _app.StateChanged += Refresh;
        Refresh();
    }

    public override void _Notification(int what)
    {
        if (what == NotificationPredelete && _app is not null) _app.StateChanged -= Refresh;
    }

    private Button ToolButton(string text, string tooltip, ToolKind tool)
    {
        var b = new Button { Text = text, TooltipText = tooltip, ToggleMode = true, ButtonGroup = _toolGroup, FocusMode = FocusModeEnum.None };
        b.Pressed += () => _app.SetTool(tool);
        return b;
    }

    private static Button Button(string text, string tooltip, Action action)
    {
        var b = new Button { Text = text, TooltipText = tooltip, FocusMode = FocusModeEnum.None };
        b.Pressed += action;
        return b;
    }

    private SpinBox Spin(double min, double max, string tooltip, Action<double> changed)
    {
        var spin = new SpinBox { MinValue = min, MaxValue = max, Step = 1, Rounded = true, TooltipText = tooltip, SelectAllOnFocus = true };
        spin.ValueChanged += v => { if (!_syncing) changed(v); };
        spin.GetLineEdit().TextSubmitted += _ => spin.GetLineEdit().ReleaseFocus();
        return spin;
    }

    private (HSlider, Label) Slider(HBoxContainer parent, string tooltip, Action<double> changed)
    {
        var slider = new HSlider
        {
            MinValue = 0, MaxValue = 100, Step = 1, FocusMode = FocusModeEnum.None, TooltipText = tooltip,
            CustomMinimumSize = new Vector2(90, 0), SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        var label = new Label { CustomMinimumSize = new Vector2(38, 0) };
        slider.ValueChanged += v => { label.Text = $"{v:0}%"; if (!_syncing) changed(v); };
        parent.AddChild(slider);
        parent.AddChild(label);
        return (slider, label);
    }

    private void SetStabilizer(StabilizerKind kind)
    {
        // Brush and eraser share the stabilizer; cycle until it matches (keeps AppState's per-kind strengths).
        for (int i = 0; i < Enum.GetValues<StabilizerKind>().Length && _app.Brush.Stabilizer != kind; i++) _app.CycleStabilizer();
    }

    private void Refresh()
    {
        _syncing = true;
        try
        {
            var tool = _app.Tool;
            var current = tool switch { ToolKind.Eraser => _eraser, ToolKind.Fill => _fill, ToolKind.Eyedropper => _picker, _ => _brush };
            current.SetPressedNoSignal(true);

            _foreground.Color = ToColor(_app.Foreground);
            _background.Color = ToColor(_app.Background);

            _brushOptions.Visible = tool is ToolKind.Brush or ToolKind.Eraser;
            _fillOptions.Visible = tool == ToolKind.Fill;
            _pickerHint.Visible = tool == ToolKind.Eyedropper;

            var brush = _app.CurrentBrush;
            if (!_size.GetLineEdit().HasFocus()) _size.Value = Math.Round(brush.Diameter);
            _opacity.Value = Math.Round(brush.Opacity * 100f);
            _opacityValue.Text = $"{_opacity.Value:0}%";
            _stabilizer.Select(_stabilizer.GetItemIndex((int)brush.Stabilizer));

            var fill = _app.Fill;
            _source.Select(_source.GetItemIndex((int)fill.Source));
            _tolerance.Value = Math.Round(fill.Tolerance * 100f);
            _toleranceValue.Text = $"{_tolerance.Value:0}%";
            if (!_expand.GetLineEdit().HasFocus()) _expand.Value = fill.Expand;
            if (!_gaps.GetLineEdit().HasFocus()) _gaps.Value = fill.CloseGaps;
        }
        finally { _syncing = false; }
    }

    private static Color ToColor(uint straight) =>
        Color.Color8(Gopaint.Core.Imaging.Rgba.R(straight), Gopaint.Core.Imaging.Rgba.G(straight), Gopaint.Core.Imaging.Rgba.B(straight));
}
