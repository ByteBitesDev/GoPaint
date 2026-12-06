using System;
using Godot;
using Gopaint.Core.Imaging;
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
    private Button _brush = null!, _eraser = null!, _fill = null!, _picker = null!, _move = null!, _transform = null!, _crop = null!;
    private HBoxContainer _moveOptions = null!, _transformOptions = null!, _cropOptions = null!;
    private OptionButton _moveScope = null!, _transformScope = null!, _transformMode = null!, _filter = null!, _ratio = null!;
    private SpinBox _tx = null!, _ty = null!, _tw = null!, _th = null!, _angle = null!;
    private SpinBox _cx = null!, _cy = null!, _cw = null!, _ch = null!;
    private Button _transformApply = null!, _transformCancel = null!, _cropApply = null!, _cropCancel = null!;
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
        _move = ToolButton("Move", "Move layer content  (T) — arrows nudge", ToolKind.Move);
        _transform = ToolButton("Transform", "Transform: move, scale, rotate, skew, perspective  (Ctrl+T)", ToolKind.Transform);
        _crop = ToolButton("Crop", "Crop the canvas  (C)", ToolKind.Crop);
        foreach (var b in new[] { _brush, _eraser, _fill, _picker, _move, _transform, _crop }) bar.AddChild(b);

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

        BuildTransformOptions(bar);

        _pickerHint = new Label { Text = "Click or drag to pick the visible colour · hold Alt to pick with any tool", Modulate = new Color(1, 1, 1, 0.7f) };
        bar.AddChild(_pickerHint);

        _app.StateChanged += Refresh;
        _app.ToolSessionChanged += Refresh;
        Refresh();
    }

    public override void _Notification(int what)
    {
        if (what == NotificationPredelete && _app is not null)
        {
            _app.StateChanged -= Refresh;
            _app.ToolSessionChanged -= Refresh;
        }
    }

    private OptionButton Scope()
    {
        var scope = new OptionButton { FocusMode = FocusModeEnum.None, TooltipText = "Which drawings of the selected layers change" };
        scope.AddItem("Current drawing", 0);
        scope.AddItem("All drawings", 1);
        scope.ItemSelected += i => { if (!_syncing) _app.SetTransformOptions(allDrawings: i == 1); };
        return scope;
    }

    private static HBoxContainer Row()
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        return row;
    }

    private SpinBox Field(string tooltip, double min, double max, double step, string suffix, Action<double> changed)
    {
        var spin = new SpinBox
        {
            MinValue = min, MaxValue = max, Step = step, TooltipText = tooltip, Suffix = suffix, SelectAllOnFocus = true,
            AllowGreater = true, AllowLesser = true, CustomMinimumSize = new Vector2(84, 0),
        };
        spin.ValueChanged += v => { if (!_syncing) changed(v); };
        spin.GetLineEdit().TextSubmitted += _ => spin.GetLineEdit().ReleaseFocus();
        return spin;
    }

    private void BuildTransformOptions(HFlowContainer bar)
    {
        // Move.
        _moveOptions = Row();
        _moveScope = Scope();
        _moveOptions.AddChild(_moveScope);
        _moveOptions.AddChild(new Label { Text = "Drag to move whole pixels · arrows nudge (Shift ×10)", Modulate = new Color(1, 1, 1, 0.7f) });
        bar.AddChild(_moveOptions);

        // Transform.
        _transformOptions = Row();
        _transformMode = new OptionButton { FocusMode = FocusModeEnum.None, TooltipText = "Free: scale, rotate, skew (Ctrl+edge) · Perspective: drag corners freely" };
        _transformMode.AddItem("Free", (int)TransformMode.Free);
        _transformMode.AddItem("Perspective", (int)TransformMode.Perspective);
        _transformMode.ItemSelected += i => { if (!_syncing && Session is { } t && (t.IsActive || t.TryStart())) t.SetMode((TransformMode)(int)i); };
        _transformOptions.AddChild(_transformMode);
        _transformScope = Scope();
        _transformOptions.AddChild(_transformScope);
        _tx = Field("Left of the box (px)", -100000, 100000, 1, "", _ => SetPosition());
        _ty = Field("Top of the box (px)", -100000, 100000, 1, "", _ => SetPosition());
        _tw = Field("Width (% of the content)", -10000, 10000, 0.1, "%", _ => SetScaleAngle());
        _th = Field("Height (% of the content)", -10000, 10000, 0.1, "%", _ => SetScaleAngle());
        _angle = Field("Rotation (degrees clockwise)", -360, 360, 0.1, "°", _ => SetScaleAngle());
        foreach (var (label, field) in new[] { ("X", _tx), ("Y", _ty), ("W", _tw), ("H", _th), ("∠", _angle) })
        {
            _transformOptions.AddChild(new Label { Text = label });
            _transformOptions.AddChild(field);
        }
        _transformOptions.AddChild(Button("⇆", "Mirror horizontally", () => WithSession(t => t.Mirror(horizontal: true))));
        _transformOptions.AddChild(Button("⇅", "Mirror vertically", () => WithSession(t => t.Mirror(horizontal: false))));
        _transformOptions.AddChild(Button("⟲", "Rotate 90° counter-clockwise", () => WithSession(t => t.Rotate90(clockwise: false))));
        _transformOptions.AddChild(Button("⟳", "Rotate 90° clockwise", () => WithSession(t => t.Rotate90(clockwise: true))));
        _filter = new OptionButton { FocusMode = FocusModeEnum.None, TooltipText = "Smooth resampling, or hard pixels for pixel art (whole-pixel moves, mirrors and quarter turns are always exact)" };
        _filter.AddItem("Smooth", (int)TransformFilter.Bilinear);
        _filter.AddItem("Pixels", (int)TransformFilter.Nearest);
        _filter.ItemSelected += i => { if (!_syncing) { _app.SetTransformOptions(filter: (TransformFilter)_filter.GetItemId((int)i)); Session?.Refilter(); } };
        _transformOptions.AddChild(_filter);
        _transformApply = Button("Apply", "Apply the transform  (Enter, or double-click)", () => _app.FinishPending(apply: true));
        _transformCancel = Button("Cancel", "Put it back  (Esc)", () => _app.FinishPending(apply: false));
        _transformOptions.AddChild(_transformApply);
        _transformOptions.AddChild(_transformCancel);
        bar.AddChild(_transformOptions);

        // Crop.
        _cropOptions = Row();
        _cx = Field("Left (px)", -100000, 100000, 1, "", _ => SetCrop());
        _cy = Field("Top (px)", -100000, 100000, 1, "", _ => SetCrop());
        _cw = Field("Width (px)", 1, Gopaint.Core.Model.ResizeCanvasCommand.MaxSide, 1, "", _ => SetCrop());
        _ch = Field("Height (px)", 1, Gopaint.Core.Model.ResizeCanvasCommand.MaxSide, 1, "", _ => SetCrop());
        foreach (var (label, field) in new[] { ("X", _cx), ("Y", _cy), ("W", _cw), ("H", _ch) })
        {
            _cropOptions.AddChild(new Label { Text = label });
            _cropOptions.AddChild(field);
        }
        _ratio = new OptionButton { FocusMode = FocusModeEnum.None, TooltipText = "Keep this shape (or hold Shift while dragging)" };
        foreach (var (name, _) in Ratios) _ratio.AddItem(name);
        _ratio.ItemSelected += i => { if (!_syncing) _app.CropSession?.SetRatio(RatioValue((int)i)); };
        _cropOptions.AddChild(_ratio);
        _cropApply = Button("Crop", "Crop to the rectangle  (Enter, or double-click)", () => _app.FinishPending(apply: true));
        _cropCancel = Button("Cancel", "Drop the rectangle  (Esc)", () => _app.FinishPending(apply: false));
        _cropOptions.AddChild(_cropApply);
        _cropOptions.AddChild(_cropCancel);
        _cropOptions.AddChild(new Label { Text = "Drag on the canvas · Shift keeps the shape", Modulate = new Color(1, 1, 1, 0.7f) });
        bar.AddChild(_cropOptions);
    }

    private static readonly (string Name, double Ratio)[] Ratios =
    {
        ("Free", 0), ("Canvas", -1), ("1:1", 1), ("4:3", 4.0 / 3), ("3:2", 1.5), ("16:9", 16.0 / 9), ("9:16", 9.0 / 16),
    };

    private double RatioValue(int index) =>
        Ratios[index].Ratio < 0 && _app.Document is { } doc ? (double)doc.Width / doc.Height : Math.Max(0, Ratios[index].Ratio);

    private TransformTool? Session => _app.TransformSession;

    private void WithSession(Action<TransformTool> action)
    {
        if (Session is { } t && (t.IsActive || t.TryStart())) action(t);
    }

    private void SetPosition() => WithSession(t => t.SetPosition(_tx.Value, _ty.Value));

    private void SetScaleAngle() => WithSession(t => t.SetScaleAngle(_tw.Value / 100, _th.Value / 100, _angle.Value));

    private void SetCrop() =>
        _app.CropSession?.Set(new Gopaint.Core.Imaging.PixelRect((int)_cx.Value, (int)_cy.Value, (int)_cw.Value, (int)_ch.Value));

    private static void Show(SpinBox spin, double value)
    {
        if (!spin.GetLineEdit().HasFocus()) spin.Value = value;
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
            var current = tool switch
            {
                ToolKind.Eraser => _eraser, ToolKind.Fill => _fill, ToolKind.Eyedropper => _picker,
                ToolKind.Move => _move, ToolKind.Transform => _transform, ToolKind.Crop => _crop, _ => _brush,
            };
            current.SetPressedNoSignal(true);

            _foreground.Color = ToColor(_app.Foreground);
            _background.Color = ToColor(_app.Background);

            _brushOptions.Visible = tool is ToolKind.Brush or ToolKind.Eraser;
            _fillOptions.Visible = tool == ToolKind.Fill;
            _pickerHint.Visible = tool == ToolKind.Eyedropper;
            _moveOptions.Visible = tool == ToolKind.Move;
            _transformOptions.Visible = tool == ToolKind.Transform;
            _cropOptions.Visible = tool == ToolKind.Crop;

            int scope = _app.TransformAllDrawings ? 1 : 0;
            _moveScope.Select(scope);
            _transformScope.Select(scope);
            _filter.Select(_filter.GetItemIndex((int)_app.TransformFilter));
            if (Session is { } t)
            {
                bool active = t.IsActive;
                _transformMode.Select((int)t.Mode);
                foreach (var f in new[] { _tx, _ty, _tw, _th, _angle }) f.Editable = active;
                if (active)
                {
                    Show(_tx, Math.Round(t.Position.X, 2));
                    Show(_ty, Math.Round(t.Position.Y, 2));
                    Show(_tw, Math.Round(t.ScaleX * 100, 1));
                    Show(_th, Math.Round(t.ScaleY * 100, 1));
                    Show(_angle, Math.Round(t.AngleDegrees, 1));
                }
                _transformApply.Disabled = _transformCancel.Disabled = !t.HasChanges;
            }
            if (_app.CropSession is { } c)
            {
                var r = c.Rect ?? _app.Document?.Bounds ?? default;
                Show(_cx, r.X);
                Show(_cy, r.Y);
                Show(_cw, Math.Max(1, r.Width));
                Show(_ch, Math.Max(1, r.Height));
                _cropApply.Disabled = !c.HasChanges;
                _cropCancel.Disabled = c.Rect is null;
            }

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
