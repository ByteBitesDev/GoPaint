using System;
using System.Collections.Generic;
using Godot;
using Gopaint.App.Tools;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.App.Canvas;

/// <summary>
/// Viewport onto the <see cref="AppState"/> document: pan / zoom / rotate via a view transform on one root
/// RenderingServer canvas item; tiles are drawn by <see cref="TileDisplay"/> beneath it. Left-drag paints with
/// the current tool; navigation uses held actions (Space = pan, R = rotate), middle-drag, wheel and gestures.
/// </summary>
public partial class CanvasView : Control
{
    [Signal] public delegate void ViewChangedEventHandler();
    [Signal] public delegate void CursorMovedEventHandler(Vector2 documentPosition);

    private const float MinZoom = 0.01f;
    private const float MaxZoom = 64f;
    private const float WheelZoomStep = 1.15f;
    /// <summary>At or above this zoom, pixels are shown crisp (nearest) instead of smoothed.</summary>
    private const float NearestFilterZoom = 2f;

    private static readonly Color BackgroundColor = new(0.17f, 0.17f, 0.19f);

    private AppState _app = null!;
    private BrushTool _brushTool = null!;

    private Rid _root;       // carries the view transform
    private Rid _checker;    // transparency checkerboard (draw index 0 under _root)
    private Rid _tilesRoot;  // parent of all tile items (draw index 1 under _root)
    private Rid _overlay;    // screen-space brush outline, above _root
    private ShaderMaterial? _checkerMaterial;
    private TileDisplay? _tiles;
    private Document? _document;

    private float _zoom = 1f;
    private float _rotation;
    private Vector2 _origin; // control-local position of document pixel (0,0)
    private bool _userMovedView;

    private enum Drag { None, Pan, Rotate, Paint }
    private Drag _drag;
    private Vector2 _lastMouse;
    private Vector2? _hoverLocal;
    private bool _lowProcessorBeforeStroke;

    public float Zoom => _zoom;
    public float RotationRadians => _rotation;

    /// <summary>Maps document pixels to control-local coordinates.</summary>
    public Transform2D ViewTransform => new(_rotation, new Vector2(_zoom, _zoom), 0f, _origin);

    public Vector2 DocumentPositionAt(Vector2 localPosition) => ViewTransform.AffineInverse() * localPosition;

    public override void _Ready()
    {
        _app = AppState.Instance;
        _brushTool = new BrushTool(_app);

        ClipContents = true;
        FocusMode = FocusModeEnum.All;
        MouseFilter = MouseFilterEnum.Stop;
        MouseDefaultCursorShape = CursorShape.Cross;

        // RenderingServer sorts siblings by draw index with an unstable sort, so raw RID children that
        // overlap must get explicit indices (nodes do this automatically).
        _root = RenderingServer.CanvasItemCreate();
        RenderingServer.CanvasItemSetParent(_root, GetCanvasItem());
        RenderingServer.CanvasItemSetDrawIndex(_root, 0);

        _checker = RenderingServer.CanvasItemCreate();
        RenderingServer.CanvasItemSetParent(_checker, _root);
        RenderingServer.CanvasItemSetDrawIndex(_checker, 0);
        _checkerMaterial = new ShaderMaterial { Shader = GD.Load<Shader>("res://app/canvas/checkerboard.gdshader") };
        RenderingServer.CanvasItemSetMaterial(_checker, _checkerMaterial.GetRid());

        _tilesRoot = RenderingServer.CanvasItemCreate();
        RenderingServer.CanvasItemSetParent(_tilesRoot, _root);
        RenderingServer.CanvasItemSetDrawIndex(_tilesRoot, 1);
        _tiles = new TileDisplay(_tilesRoot); // tiles never overlap each other, so their order is irrelevant

        _overlay = RenderingServer.CanvasItemCreate();
        RenderingServer.CanvasItemSetParent(_overlay, GetCanvasItem());
        RenderingServer.CanvasItemSetDrawIndex(_overlay, 1);

        Resized += OnResized;
        MouseExited += () => { _hoverLocal = null; UpdateOverlay(); };
        _app.DocumentChanged += OnDocumentChanged;
        _app.StateChanged += UpdateOverlay;
        if (_app.Document is not null) OnDocumentChanged();
        ApplyView();
    }

    public override void _ExitTree()
    {
        _app.DocumentChanged -= OnDocumentChanged;
        _app.StateChanged -= UpdateOverlay;
        if (_document is not null)
        {
            _document.TilesChanged -= OnTilesChanged;
            _document.LayersChanged -= OnLayersChanged;
        }
        _tiles?.Dispose();
        _tiles = null;
        foreach (var rid in new[] { _overlay, _tilesRoot, _checker, _root })
            if (rid.IsValid) RenderingServer.FreeRid(rid);
        _overlay = _tilesRoot = _checker = _root = default;
    }

    private void OnDocumentChanged()
    {
        if (_document is not null)
        {
            _document.TilesChanged -= OnTilesChanged;
            _document.LayersChanged -= OnLayersChanged;
        }
        _document = _app.Document;
        if (_document is null) return;
        _document.TilesChanged += OnTilesChanged;
        _document.LayersChanged += OnLayersChanged;

        RenderingServer.CanvasItemClear(_checker);
        RenderingServer.CanvasItemAddRect(_checker, new Rect2(0, 0, _document.Width, _document.Height), Colors.White);
        _tiles!.Rebuild(_document, _app.CurrentFrame);
        _userMovedView = false;
        FitToView();
    }

    /// <summary>Set while committing a stroke whose result is already on screen.</summary>
    private bool _skipTilesChanged;

    private void OnTilesChanged(TilesChangedEventArgs e)
    {
        if (_skipTilesChanged || _document is null || e.Layer is not RasterLayer layer) return;
        if (!ReferenceEquals(layer.Track.CelAt(_app.CurrentFrame), e.Cel)) return; // not on screen
        _tiles!.RefreshMany(_document, _app.CurrentFrame, e.Tiles);
    }

    /// <summary>
    /// Layer edits: appearance changes (visibility, opacity, blend mode) can only alter pixels under the layer's
    /// own tiles — layers clipped to it are confined to those tiles too — while structural changes
    /// (add / remove / move / clip) can alter anything, so every canvas tile is re-composited.
    /// </summary>
    private void OnLayersChanged(LayersChangedEventArgs e)
    {
        if (_document is null || e.Kind == LayerChangeKind.Metadata) return;
        long t = Dev.DevStats.Start();
        if (e.Kind == LayerChangeKind.Appearance)
        {
            if (e.Layer is RasterLayer raster && raster.Track.CelAt(_app.CurrentFrame) is { } cel)
                _tiles!.RefreshMany(_document, _app.CurrentFrame, cel.Grid.Coords);
        }
        else
        {
            _tiles!.RefreshMany(_document, _app.CurrentFrame, _document.CanvasTiles);
        }
        Dev.DevStats.Stop($"layers.refresh{e.Kind}", t);
    }

    public override void _Process(double delta) => RefreshStrokePreview();

    /// <summary>Live stroke: re-composite only the rectangles the stroke touched since the last frame.</summary>
    private void RefreshStrokePreview()
    {
        if (_document is null || _brushTool.Preview is not { } preview) return;
        if (!ReferenceEquals(_previewCompositor?.Preview, preview))
            _previewCompositor = new PreviewCompositor(_document, _app.CurrentFrame, preview);
        long t = Dev.DevStats.Start();
        foreach (var (coord, rect) in preview.Buffer.TakeDirtyTiles())
            _tiles!.RefreshRegion(_document, coord, rect, _previewCompositor);
        Dev.DevStats.Stop("frame.previewRefresh", t);
    }

    private PreviewCompositor? _previewCompositor;

    // ---------------------------------------------------------------- view transform

    public void FitToView()
    {
        if (_document is null || Size.X <= 0 || Size.Y <= 0) return;
        var docSize = new Vector2(_document.Width, _document.Height);
        _rotation = 0f;
        _zoom = Mathf.Clamp(Mathf.Min(Size.X / docSize.X, Size.Y / docSize.Y) * 0.9f, MinZoom, MaxZoom);
        _origin = (Size - docSize * _zoom) / 2f;
        ApplyView();
    }

    /// <summary>Sets zoom while keeping the document point under <paramref name="pivot"/> fixed.</summary>
    public void ZoomAt(Vector2 pivot, float newZoom)
    {
        var docPoint = DocumentPositionAt(pivot);
        _zoom = Mathf.Clamp(newZoom, MinZoom, MaxZoom);
        KeepDocPointAt(docPoint, pivot);
    }

    /// <summary>Rotates by <paramref name="deltaRadians"/> around the control-local <paramref name="pivot"/>.</summary>
    public void RotateAround(Vector2 pivot, float deltaRadians)
    {
        var docPoint = DocumentPositionAt(pivot);
        _rotation = Mathf.Wrap(_rotation + deltaRadians, -Mathf.Pi, Mathf.Pi);
        KeepDocPointAt(docPoint, pivot);
    }

    public void PanBy(Vector2 delta)
    {
        _origin += delta;
        _userMovedView = true;
        ApplyView();
    }

    private void KeepDocPointAt(Vector2 docPoint, Vector2 localPoint)
    {
        // Solve origin so that ViewTransform * docPoint == localPoint with the new zoom/rotation.
        var linear = new Transform2D(_rotation, new Vector2(_zoom, _zoom), 0f, Vector2.Zero);
        _origin = localPoint - linear * docPoint;
        _userMovedView = true;
        ApplyView();
    }

    private void ApplyView()
    {
        if (!_root.IsValid) return;
        RenderingServer.CanvasItemSetTransform(_root, ViewTransform);
        if (_tiles is not null)
            _tiles.Filter = _zoom >= NearestFilterZoom
                ? RenderingServer.CanvasItemTextureFilter.Nearest
                : RenderingServer.CanvasItemTextureFilter.Linear;
        UpdateOverlay();
        EmitSignal(SignalName.ViewChanged);
    }

    private void OnResized()
    {
        if (!_userMovedView) FitToView();
    }

    public override void _Draw() => DrawRect(new Rect2(Vector2.Zero, Size), BackgroundColor);

    // ---------------------------------------------------------------- brush outline overlay

    private void UpdateOverlay()
    {
        if (!_overlay.IsValid) return;
        RenderingServer.CanvasItemClear(_overlay);
        if (_hoverLocal is not { } p || _drag is Drag.Pan or Drag.Rotate) return;
        float radius = _app.CurrentBrush.Diameter * 0.5f * _zoom;
        if (radius < 2f) return; // the cross cursor is enough
        var points = new List<Vector2>(65);
        for (int i = 0; i <= 64; i++)
        {
            float a = Mathf.Tau * i / 64;
            points.Add(p + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * radius);
        }
        var pts = points.ToArray();
        RenderingServer.CanvasItemAddPolyline(_overlay, pts, new[] { new Color(0, 0, 0, 0.6f) }, 3f, true);
        RenderingServer.CanvasItemAddPolyline(_overlay, pts, new[] { new Color(1, 1, 1, 0.9f) }, 1f, true);
    }

    // ---------------------------------------------------------------- input

    public override void _GuiInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventMouseButton mb:
                HandleMouseButton(mb);
                break;
            case InputEventMouseMotion mm:
                HandleMouseMotion(mm);
                break;
            case InputEventMagnifyGesture mg:
                ZoomAt(mg.Position, _zoom * mg.Factor);
                AcceptEvent();
                break;
            case InputEventPanGesture pg:
                PanBy(-pg.Delta * 20f);
                AcceptEvent();
                break;
        }
    }

    private void HandleMouseButton(InputEventMouseButton mb)
    {
        switch (mb.ButtonIndex)
        {
            case MouseButton.WheelUp when mb.Pressed:
                ZoomAt(mb.Position, _zoom * Mathf.Pow(WheelZoomStep, Math.Max(mb.Factor, 1f)));
                AcceptEvent();
                return;
            case MouseButton.WheelDown when mb.Pressed:
                ZoomAt(mb.Position, _zoom / Mathf.Pow(WheelZoomStep, Math.Max(mb.Factor, 1f)));
                AcceptEvent();
                return;
        }

        if (mb.Pressed && _drag == Drag.None)
        {
            GrabFocus();
            Drag mode = mb.ButtonIndex switch
            {
                MouseButton.Middle => Drag.Pan,
                MouseButton.Left when Input.IsActionPressed(Shortcuts.HoldRotate) => Drag.Rotate,
                MouseButton.Left when Input.IsActionPressed(Shortcuts.HoldPan) => Drag.Pan,
                MouseButton.Left => Drag.Paint,
                _ => Drag.None,
            };
            if (mode == Drag.Paint)
            {
                if (!_brushTool.Begin(DocumentPositionAt(mb.Position), _lastPenInverted)) mode = Drag.None;
                else
                {
                    _app.IsStroking = true;
                    _lowProcessorBeforeStroke = OS.LowProcessorUsageMode;
                    OS.LowProcessorUsageMode = false; // draw every frame while stroking
                }
            }
            if (mode != Drag.None)
            {
                _drag = mode;
                _lastMouse = mb.Position;
                UpdateOverlay();
                AcceptEvent();
            }
        }
        else if (!mb.Pressed && _drag != Drag.None && IsDragButton(mb.ButtonIndex))
        {
            EndDrag();
            AcceptEvent();
        }
    }

    private bool IsDragButton(MouseButton button) =>
        _drag == Drag.Pan ? button is MouseButton.Middle or MouseButton.Left : button == MouseButton.Left;

    private void EndDrag()
    {
        if (_drag == Drag.Paint)
        {
            long t = Dev.DevStats.Start();
            var command = _brushTool.End();
            // The preview is bit-identical to the committed result (see FastPathEquivalenceTests), so flush the
            // last dirty regions through it and skip re-compositing every touched tile on commit.
            RefreshStrokePreview();
            _brushTool.Reset();
            _app.IsStroking = false;
            _previewCompositor = null; // release the stroke's below-cache
            if (command is not null)
            {
                _skipTilesChanged = true;
                try { _app.Execute(command); }
                finally { _skipTilesChanged = false; }
            }
            Dev.DevStats.Stop("penUp.commit", t);
            OS.LowProcessorUsageMode = _lowProcessorBeforeStroke;
        }
        _drag = Drag.None;
        UpdateOverlay();
    }

    private bool _lastPenInverted;

    private void HandleMouseMotion(InputEventMouseMotion mm)
    {
        _lastPenInverted = mm.PenInverted;
        _hoverLocal = mm.Position;
        var docPos = DocumentPositionAt(mm.Position);
        if (_document is not null) EmitSignal(SignalName.CursorMoved, docPos);

        switch (_drag)
        {
            case Drag.Paint:
                // Mice report 0 pressure on some drivers; a held button with no pressure means "full".
                float pressure = mm.Pressure > 0f ? mm.Pressure : 1f;
                long t = Dev.DevStats.Start();
                _brushTool.Move(docPos, pressure, mm.Tilt);
                Dev.DevStats.Stop("input.rasterize", t);
                break;
            case Drag.Pan:
                PanBy(mm.Position - _lastMouse);
                break;
            case Drag.Rotate:
                var center = Size / 2f;
                float delta = (mm.Position - center).Angle() - (_lastMouse - center).Angle();
                RotateAround(center, delta);
                break;
        }
        _lastMouse = mm.Position;
        UpdateOverlay();
        AcceptEvent();
    }

    public override void _Notification(int what)
    {
        // Losing focus mid-stroke (alt-tab, dialog) must still commit the stroke.
        if (what == NotificationFocusExit && _drag != Drag.None) EndDrag();
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (@event.IsActionPressed(Shortcuts.ViewFit, exactMatch: true))
        {
            _userMovedView = false;
            FitToView();
        }
        else if (@event.IsActionPressed(Shortcuts.View100, exactMatch: true)) ZoomAt(Size / 2f, 1f);
        else if (@event.IsActionPressed(Shortcuts.ViewResetRotation, exactMatch: true)) RotateAround(Size / 2f, -_rotation);
        else return;
        GetViewport().SetInputAsHandled();
    }
}
