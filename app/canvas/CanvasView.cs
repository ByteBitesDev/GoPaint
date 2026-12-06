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
/// the current tool (brush / eraser stroke, fill click, eyedropper drag; holding Alt picks with any tool);
/// navigation uses held actions (Space = pan, R = rotate), middle-drag, wheel and gestures.
/// </summary>
public partial class CanvasView : Control, IPreviewHost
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
    private MoveTool _moveTool = null!;
    private TransformTool _transformTool = null!;
    private CropTool _cropTool = null!;

    private Rid _root;       // carries the view transform
    private Rid _checker;    // transparency checkerboard (draw index 0 under _root)
    private Rid _tilesRoot;  // parent of all tile items (draw index 1 under _root)
    private Rid _overlay;    // screen-space brush outline, above _root
    private ShaderMaterial? _checkerMaterial;
    private Rid _onionRoot;  // onion-skin drawings (draw index 2 under _root: above the composite)
    private TileDisplay? _tiles;
    private OnionDisplay? _onion;
    private ExposureSnapshot? _shown; // what each layer shows on screen now, to refresh only what a frame change alters
    private Document? _document;

    private float _zoom = 1f;
    private float _rotation;
    private Vector2 _origin; // control-local position of document pixel (0,0)
    private bool _userMovedView;

    private enum Drag { None, Pan, Rotate, Paint, Fill, Pick, Move, Transform, Crop }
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
        _moveTool = new MoveTool(_app, this);
        _transformTool = new TransformTool(_app, this);
        _cropTool = new CropTool(_app);
        _transformTool.Changed += OnToolSessionChanged;
        _cropTool.Changed += OnToolSessionChanged;
        _app.TransformSession = _transformTool;
        _app.CropSession = _cropTool;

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

        _onionRoot = RenderingServer.CanvasItemCreate();
        RenderingServer.CanvasItemSetParent(_onionRoot, _root);
        RenderingServer.CanvasItemSetDrawIndex(_onionRoot, 2);
        _onion = new OnionDisplay(_onionRoot);

        _overlay = RenderingServer.CanvasItemCreate();
        RenderingServer.CanvasItemSetParent(_overlay, GetCanvasItem());
        RenderingServer.CanvasItemSetDrawIndex(_overlay, 1);

        Resized += OnResized;
        MouseExited += () => { _hoverLocal = null; UpdateOverlay(); };
        _app.DocumentChanged += OnDocumentChanged;
        _app.StateChanged += OnStateChanged;
        _app.FrameChanged += OnFrameChanged;
        if (_app.Document is not null) OnDocumentChanged();
        ApplyView();
    }

    public override void _ExitTree()
    {
        _app.DocumentChanged -= OnDocumentChanged;
        _app.StateChanged -= OnStateChanged;
        _app.FrameChanged -= OnFrameChanged;
        if (_document is not null)
        {
            _document.TilesChanged -= OnTilesChanged;
            _document.LayersChanged -= OnLayersChanged;
            _document.TimelineChanged -= OnTimelineChanged;
            _document.CanvasResized -= OnCanvasResized;
        }
        _tiles?.Dispose();
        _tiles = null;
        _onion?.Dispose();
        _onion = null;
        foreach (var rid in new[] { _overlay, _onionRoot, _tilesRoot, _checker, _root })
            if (rid.IsValid) RenderingServer.FreeRid(rid);
        _overlay = _onionRoot = _tilesRoot = _checker = _root = default;
    }

    private void OnDocumentChanged()
    {
        if (_document is not null)
        {
            _document.TilesChanged -= OnTilesChanged;
            _document.LayersChanged -= OnLayersChanged;
            _document.TimelineChanged -= OnTimelineChanged;
            _document.CanvasResized -= OnCanvasResized;
        }
        _document = _app.Document;
        if (_document is null) return;
        _document.TilesChanged += OnTilesChanged;
        _document.LayersChanged += OnLayersChanged;
        _document.TimelineChanged += OnTimelineChanged;
        _document.CanvasResized += OnCanvasResized;

        _tiles!.Overrides = null;
        ShowWholeCanvas();
        _userMovedView = false;
        FitToView();
    }

    /// <summary>Checkerboard sized to the canvas, every tile re-composited, exposures and onion re-captured.</summary>
    private void ShowWholeCanvas()
    {
        if (_document is null) return;
        RenderingServer.CanvasItemClear(_checker);
        RenderingServer.CanvasItemAddRect(_checker, new Rect2(0, 0, _document.Width, _document.Height), Colors.White);
        _tiles!.Rebuild(_document, _app.CurrentFrame);
        _shown = ExposureSnapshot.Capture(_document, _app.CurrentFrame);
        RefreshOnion();
    }

    /// <summary>
    /// Crop / canvas size / undo of either: the tiles' canvas clipping changed, so rebuild them all, and shift the view
    /// so the picture stays where it was on screen.
    /// </summary>
    private void OnCanvasResized(CanvasResizedEventArgs e)
    {
        var linear = new Transform2D(_rotation, new Vector2(_zoom, _zoom), 0f, Vector2.Zero);
        _origin -= linear * new Vector2(e.OffsetX, e.OffsetY);
        ShowWholeCanvas();
        ApplyView();
    }

    /// <summary><see cref="IPreviewHost"/>: shows a transform preview (or the real cels again).</summary>
    public void ShowOverrides(CelOverrides? overrides, IEnumerable<TileCoord> dirty)
    {
        if (_tiles is null || _document is null) return;
        _tiles.Overrides = overrides;
        _tiles.RefreshMany(_document, _app.CurrentFrame, dirty);
    }

    private void OnToolSessionChanged()
    {
        UpdateOverlay();
        _app.NotifyToolSession();
    }

    private bool _syncQueued;

    /// <summary>
    /// With the Transform tool, keep a box up around the selection: after applying, undoing, or switching frame or
    /// layer, a new session starts (deferred, so it sees the state after whatever triggered it).
    /// </summary>
    private void QueueToolSync()
    {
        if (_syncQueued) return;
        _syncQueued = true;
        Callable.From(() =>
        {
            _syncQueued = false;
            if (_document is null || _drag != Drag.None) return;
            if (_app.Tool == ToolKind.Transform)
            {
                if (_app.PendingEdit is null) _transformTool.TryStart();
                else if (_transformTool.IsActive) _transformTool.Retarget();
            }
            UpdateOverlay();
        }).CallDeferred();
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
    /// own tiles (a group's: its members') — layers clipped to it are confined to those tiles too — while structural changes
    /// (add / remove / move / clip) can alter anything, so every canvas tile is re-composited.
    /// </summary>
    private void OnLayersChanged(LayersChangedEventArgs e)
    {
        if (_document is null || e.Kind == LayerChangeKind.Metadata) return;
        long t = Dev.DevStats.Start();
        if (e.Kind == LayerChangeKind.Appearance)
        {
            _tiles!.RefreshMany(_document, _app.CurrentFrame, FrameCompositor.TilesOf(e.Layer, _app.CurrentFrame));
        }
        else
        {
            _tiles!.RefreshMany(_document, _app.CurrentFrame, _document.CanvasTiles);
        }
        _shown = ExposureSnapshot.Capture(_document, _app.CurrentFrame);
        Dev.DevStats.Stop($"layers.refresh{e.Kind}", t);
    }

    // ---------------------------------------------------------------- frames & onion skin

    private void OnFrameChanged()
    {
        QueueToolSync();
        ShowCurrentExposures();
        RefreshOnion();
        PrefetchVideo();
    }

    /// <summary>Decodes the next few footage frames of visible video layers on the thread pool, so playback doesn't wait on JPEG decoding.</summary>
    private void PrefetchVideo()
    {
        if (_document is null) return;
        foreach (var layer in _document.AllLayers)
        {
            if (layer is not VideoLayer { IsVisibleInTree: true } video) continue;
            var ahead = new List<int>();
            for (int f = 1; f <= 6; f++)
                if (video.ClipFrameAt((_app.CurrentFrame + f) % _document.FrameCount) is { } i && !ahead.Contains(i)) ahead.Add(i);
            video.Clip.Prefetch(ahead);
        }
    }

    private void OnTimelineChanged(TimelineChangedEventArgs e) => ShowCurrentExposures();

    /// <summary>
    /// Re-composites only the tiles whose exposed drawings differ from what is on screen: nothing across a hold,
    /// the old and new drawings' tiles where a layer's key changes.
    /// </summary>
    private void ShowCurrentExposures()
    {
        if (_document is null) return;
        long t = Dev.DevStats.Start();
        var now = ExposureSnapshot.Capture(_document, _app.CurrentFrame);
        if (_shown?.ChangedTiles(now) is { } changed)
        {
            if (changed.Count > 0) _tiles!.RefreshMany(_document, _app.CurrentFrame, changed);
        }
        else
        {
            _tiles!.RefreshMany(_document, _app.CurrentFrame, _document.CanvasTiles);
        }
        _shown = now;
        Dev.DevStats.Stop("frame.show", t);
    }

    private void OnStateChanged()
    {
        QueueToolSync();
        UpdateOverlay();
        RefreshOnion(); // active layer, onion settings, playback, and every history step (keys, strokes, undo)
    }

    /// <summary>Onion skin of the active layer around the current frame; hidden while playing or when off.</summary>
    private void RefreshOnion()
    {
        if (_onion is null || _document is null) return;
        bool show = _app.OnionEnabled && !_app.IsPlaying && _app.ActiveRaster is { IsVisibleInTree: true };
        var cels = show
            ? OnionSkin.Neighbours(_app.ActiveRaster!.Track, _app.CurrentFrame, _app.OnionBack, _app.OnionForward, _document.FrameCount)
            : new List<OnionCel>();
        // The onion sits under the active drawing: where it has pixels (e.g. lines a duplicate shares with the
        // drawing it came from) they keep their own colour instead of being tinted.
        _onion.Show(_document, cels, show ? _app.ActiveRaster!.Track.CelAt(_app.CurrentFrame) : null);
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
        var filter = _zoom >= NearestFilterZoom
            ? RenderingServer.CanvasItemTextureFilter.Nearest
            : RenderingServer.CanvasItemTextureFilter.Linear;
        if (_tiles is not null) _tiles.Filter = filter;
        if (_onion is not null) _onion.Filter = filter;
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
        switch (_app.Tool)
        {
            case ToolKind.Transform: _transformTool.DrawOverlay(_overlay, ViewTransform); return;
            case ToolKind.Crop: _cropTool.DrawOverlay(_overlay, ViewTransform); return;
            case ToolKind.Move: _moveTool.DrawOverlay(_overlay, ViewTransform); return;
        }
        if (_hoverLocal is not { } p || _drag is Drag.Pan or Drag.Rotate or Drag.Pick) return;
        if (_app.Tool is not (ToolKind.Brush or ToolKind.Eraser) || Input.IsActionPressed(Shortcuts.HoldPick)) return;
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
            case InputEventKey key when HandleToolKey(key):
                AcceptEvent();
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

        if (mb.Pressed && mb.DoubleClick && mb.ButtonIndex == MouseButton.Left && _drag == Drag.None
            && _app.Tool is ToolKind.Transform or ToolKind.Crop && _app.PendingEdit is not null)
        {
            _app.FinishPending(apply: true); // double-click applies, as in Krita
            AcceptEvent();
            return;
        }

        if (mb.Pressed && _drag == Drag.None)
        {
            GrabFocus();
            // Other buttons (middle, pen barrel = right, back/forward) do whatever they are bound to: a hold action
            // drags with that button; any other action just runs.
            Drag held = Drag.None;
            if (mb.ButtonIndex != MouseButton.Left)
            {
                var hold = ActionRegistry.HoldFor(mb);
                held = hold?.Id == Shortcuts.HoldPan ? Drag.Pan
                    : hold?.Id == Shortcuts.HoldRotate ? Drag.Rotate
                    : hold?.Id == Shortcuts.HoldPick ? Drag.Pick
                    : Drag.None;
                if (held == Drag.None)
                {
                    if (ActionRegistry.Dispatch(mb)) AcceptEvent();
                    return;
                }
            }
            Drag mode = mb.ButtonIndex switch
            {
                not MouseButton.Left => held,
                MouseButton.Left when Input.IsActionPressed(Shortcuts.HoldRotate) => Drag.Rotate,
                MouseButton.Left when Input.IsActionPressed(Shortcuts.HoldPan) => Drag.Pan,
                // Alt belongs to the transform tools (scale from the centre) rather than the eyedropper.
                MouseButton.Left when _app.Tool == ToolKind.Move => Drag.Move,
                MouseButton.Left when _app.Tool == ToolKind.Transform => Drag.Transform,
                MouseButton.Left when _app.Tool == ToolKind.Crop => Drag.Crop,
                MouseButton.Left when Input.IsActionPressed(Shortcuts.HoldPick) || _app.Tool == ToolKind.Eyedropper => Drag.Pick,
                MouseButton.Left when _app.Tool == ToolKind.Fill => Drag.Fill,
                _ => Drag.Paint,
            };
            var docPos = DocumentPositionAt(mb.Position);
            if (mode == Drag.Pick) _app.PickColor(Mathf.FloorToInt(docPos.X), Mathf.FloorToInt(docPos.Y));
            if (mode == Drag.Fill) _app.FillAt(Mathf.FloorToInt(docPos.X), Mathf.FloorToInt(docPos.Y)); // the button is held until release
            if (mode == Drag.Move && !_moveTool.Begin(docPos)) mode = Drag.None;
            if (mode == Drag.Transform && !_transformTool.BeginDrag(mb.Position, ViewTransform, docPos)) mode = Drag.None;
            if (mode == Drag.Crop) _cropTool.BeginDrag(mb.Position, ViewTransform, docPos);
            if (mode is Drag.Move or Drag.Transform or Drag.Crop)
            {
                _lowProcessorBeforeStroke = OS.LowProcessorUsageMode;
                OS.LowProcessorUsageMode = false; // previews arrive from a worker: keep frames coming
            }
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
                _dragButton = mb.ButtonIndex;
                _lastMouse = mb.Position;
                UpdateOverlay();
                AcceptEvent();
            }
        }
        else if (!mb.Pressed && _drag != Drag.None && mb.ButtonIndex == _dragButton)
        {
            EndDrag();
            AcceptEvent();
        }
    }

    private MouseButton _dragButton;

    private void EndDrag()
    {
        if (_drag == Drag.Paint)
        {
            long t = Dev.DevStats.Start();
            var command = _brushTool.End();
            bool createdDrawing = _brushTool.CreatedDrawing;
            // The preview is bit-identical to the committed result (see FastPathEquivalenceTests), so flush the
            // last dirty regions through it and skip re-compositing every touched tile on commit.
            RefreshStrokePreview();
            _brushTool.Reset();
            _app.IsStroking = false;
            _previewCompositor = null; // release the stroke's below-cache
            if (command is not null)
            {
                _skipTilesChanged = true;
                // A drawing made at pen-down for this stroke undoes together with it.
                try { _app.Execute(command, mergeWithPrevious: createdDrawing); }
                finally { _skipTilesChanged = false; }
            }
            else if (createdDrawing)
            {
                _app.History.Rollback(); // the stroke changed nothing: don't leave an empty drawing behind
            }
            Dev.DevStats.Stop("penUp.commit", t);
            OS.LowProcessorUsageMode = _lowProcessorBeforeStroke;
        }
        else if (_drag is Drag.Move or Drag.Transform or Drag.Crop)
        {
            if (_drag == Drag.Move) _moveTool.End();
            else if (_drag == Drag.Transform) _transformTool.EndDrag();
            else _cropTool.EndDrag();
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
            case Drag.Pick:
                _app.PickColor(Mathf.FloorToInt(docPos.X), Mathf.FloorToInt(docPos.Y));
                break;
            case Drag.Move:
                _moveTool.DragTo(docPos, Input.IsKeyPressed(Key.Shift));
                break;
            case Drag.Transform:
                _transformTool.DragTo(docPos, Input.IsKeyPressed(Key.Shift), Input.IsKeyPressed(Key.Ctrl), Input.IsKeyPressed(Key.Alt));
                break;
            case Drag.Crop:
                _cropTool.DragTo(docPos, Input.IsKeyPressed(Key.Shift));
                break;
            case Drag.None:
                UpdateToolCursor(mm.Position);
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

    /// <summary>Hover cursor for the transform tools: what dragging here would do.</summary>
    private void UpdateToolCursor(Vector2 local)
    {
        var shape = _app.Tool switch
        {
            ToolKind.Transform when _transformTool.IsActive => _transformTool.CursorFor(_transformTool.HitTest(local, ViewTransform), ViewTransform),
            ToolKind.Crop => _cropTool.CursorFor(_cropTool.HitTest(local, ViewTransform)),
            ToolKind.Move => CursorShape.Move,
            _ => CursorShape.Cross,
        };
        if (MouseDefaultCursorShape != shape) MouseDefaultCursorShape = shape;
    }

    /// <summary>
    /// Keys the canvas tools own: Enter applies and Esc cancels a pending transform / crop; arrows nudge with Move and
    /// Transform (Shift: 10 px). Called from <see cref="_GuiInput"/> and, when the canvas lacks focus, from Main
    /// before the action shortcuts. Returns whether the key was used.
    /// </summary>
    public bool HandleToolKey(InputEventKey key)
    {
        if (!key.Pressed || _drag != Drag.None) return false;
        var code = key.Keycode;
        if (_app.PendingEdit is not null && !key.CtrlPressed && !key.AltPressed)
        {
            if (code is Key.Enter or Key.KpEnter) { _app.FinishPending(apply: true); return true; }
            if (code == Key.Escape) { _app.FinishPending(apply: false); return true; }
        }
        if (_app.Tool is not (ToolKind.Move or ToolKind.Transform) || key.CtrlPressed || key.AltPressed) return false;
        int step = key.ShiftPressed ? 10 : 1;
        (int dx, int dy) = code switch
        {
            Key.Left => (-step, 0), Key.Right => (step, 0), Key.Up => (0, -step), Key.Down => (0, step), _ => (0, 0),
        };
        if (dx == 0 && dy == 0) return false;
        if (_app.Tool == ToolKind.Move) _moveTool.Nudge(dx, dy);
        else if (_transformTool.TryStart()) _transformTool.Nudge(dx, dy);
        return true;
    }

    // ---------------------------------------------------------------- view commands (bound in ActionRegistry)

    /// <summary>Fits the canvas in the view and keeps it fitted on resize until the user moves the view.</summary>
    public void ResetView()
    {
        _userMovedView = false;
        FitToView();
    }

    public void ZoomTo100() => ZoomAt(Size / 2f, 1f);

    public void ResetRotation() => RotateAround(Size / 2f, -_rotation);
}
