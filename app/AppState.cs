using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.App;

/// <summary>Layer → Mirror / Rotate.</summary>
public enum LayerTransform { MirrorHorizontal, MirrorVertical, RotateClockwise, RotateCounterClockwise }

public enum ToolKind
{
    Brush,
    Eraser,
    Fill,
    Eyedropper,
    Move,
    Transform,
    Crop,
}

/// <summary>
/// Autoload holding session state: the open document, its history, active layer/frame, tool and brush.
/// Views read from here and listen to its C# events (Core types can't travel through Godot signals).
/// </summary>
public partial class AppState : Node
{
    public static AppState Instance { get; private set; } = null!;

    public Document? Document { get; private set; }
    public CommandHistory History { get; private set; } = new();
    /// <summary>The layer the panel's cursor is on; may be a group, which tools don't paint on.</summary>
    public Layer? ActiveLayer { get; private set; }
    /// <summary>The active layer when it is a raster layer — what brush, fill and timeline edits work on.</summary>
    public RasterLayer? ActiveRaster => ActiveLayer as RasterLayer;
    public int CurrentFrame { get; private set; }
    public ToolKind Tool { get; private set; } = ToolKind.Brush;
    public BrushSettings Brush { get; private set; } = new();
    public BrushSettings EraserBrush { get; private set; } = new() { Diameter = 40f, Hardness = 0.8f, PressureSize = true };
    public FillSettings Fill { get; private set; } = new();
    /// <summary>Foreground colour (straight RGBA, alpha 255) — what the brush and fill paint with. Stored in <see cref="Brush"/>.</summary>
    public uint Foreground => Brush.Color;
    /// <summary>Background colour; <see cref="SwapColors"/> exchanges it with the foreground.</summary>
    public uint Background { get; private set; } = Rgba.Pack(255, 255, 255, 255);

    /// <summary>Per-user settings (layout, shortcut overrides); see <see cref="SaveSettings"/>.</summary>
    public AppSettings Settings { get; private set; } = new();

    /// <summary>Records the current bindings into <see cref="Settings"/> and writes the file.</summary>
    public void SaveSettings()
    {
        Settings.CaptureBindings();
        Settings.Save();
    }

    /// <summary>Set by the canvas while a stroke is in progress; document edits wait until pen-up.</summary>
    public bool IsStroking { get; set; }

    // ---------------------------------------------------------------- pending edit (transform / crop)

    /// <summary>The canvas's Transform tool (set by the canvas; the tool bar shows and edits its box).</summary>
    public Tools.TransformTool? TransformSession { get; set; }
    /// <summary>The canvas's Crop tool (set by the canvas).</summary>
    public Tools.CropTool? CropSession { get; set; }

    /// <summary>The transform box or crop rectangle moved (raised often while dragging; the tool bar listens).</summary>
    public event Action? ToolSessionChanged;

    public void NotifyToolSession() => ToolSessionChanged?.Invoke();

    /// <summary>A transform or crop being adjusted on the canvas; see <see cref="Tools.IEditSession"/>.</summary>
    public Tools.IEditSession? PendingEdit { get; private set; }

    /// <summary>Makes <paramref name="session"/> the pending edit, applying any other one first.</summary>
    public void BeginEdit(Tools.IEditSession session)
    {
        if (ReferenceEquals(PendingEdit, session)) return;
        FinishPending(apply: true);
        PendingEdit = session;
        StateChanged?.Invoke();
    }

    /// <summary>Applies (or cancels) the pending edit, if any. Safe to call from anywhere, any number of times.</summary>
    public void FinishPending(bool apply = true)
    {
        if (PendingEdit is not { } session) return;
        PendingEdit = null; // first: applying executes a command, which would otherwise come back here
        if (apply) session.Apply();
        else session.Cancel();
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Whether the transform tools act on every drawing of the layers (true) or only the drawings shown at the
    /// current frame. Saved in the user's settings.
    /// </summary>
    public bool TransformAllDrawings { get; private set; }

    /// <summary>Smooth (bilinear) or hard-pixel resampling for Transform. Saved in the user's settings.</summary>
    public TransformFilter TransformFilter { get; private set; }

    public void SetTransformOptions(bool? allDrawings = null, TransformFilter? filter = null)
    {
        TransformAllDrawings = allDrawings ?? TransformAllDrawings;
        TransformFilter = filter ?? TransformFilter;
        Settings.TransformAllDrawings = TransformAllDrawings;
        Settings.TransformFilter = TransformFilter;
        Settings.Save();
        StateChanged?.Invoke();
    }

    /// <summary>What Move / Transform / Mirror act on: the selected layers' drawings (see <see cref="TransformCelsCommand.Targets"/>).</summary>
    public List<(RasterLayer Layer, RasterCel Cel)> TransformTargets() =>
        Document is { } doc ? TransformCelsCommand.Targets(doc, SelectedLayers, CurrentFrame, TransformAllDrawings) : new();

    /// <summary>Layer → Mirror / Rotate: one-shot lossless transforms of the selected layers, one undo step.</summary>
    public void TransformSelected(LayerTransform kind)
    {
        if (IsStroking || Document is not { } doc) return;
        FinishPending();
        StopPlayback();
        var targets = TransformTargets();
        var bounds = TransformCelsCommand.Bounds(targets);
        if (bounds.IsEmpty) return;
        // Mirrors flip about the canvas centre (as Krita does); quarter turns spin about the content's centre,
        // rounded to a pixel corner so they stay lossless.
        double cx = Math.Round(bounds.X + bounds.Width / 2.0), cy = Math.Round(bounds.Y + bounds.Height / 2.0);
        var (map, name) = kind switch
        {
            LayerTransform.MirrorHorizontal => (Projective.MirrorX(doc.Width / 2.0), "Mirror horizontally"),
            LayerTransform.MirrorVertical => (Projective.MirrorY(doc.Height / 2.0), "Mirror vertically"),
            LayerTransform.RotateClockwise => (Projective.Rotate(Math.PI / 2, cx, cy), "Rotate 90° clockwise"),
            _ => (Projective.Rotate(-Math.PI / 2, cx, cy), "Rotate 90° counter-clockwise"),
        };
        if (TransformCelsCommand.Create(doc, targets, map, TransformFilter, name) is { } command) Execute(command);
    }

    /// <summary>Crop / canvas size / trim: the canvas becomes <paramref name="rect"/> (current canvas pixels). False if refused.</summary>
    public bool ResizeCanvas(PixelRect rect, string name)
    {
        if (IsStroking || Document is not { } doc) return false;
        FinishPending();
        StopPlayback();
        ResizeCanvasCommand? command;
        try { command = ResizeCanvasCommand.Create(doc, rect, name); }
        catch (ArgumentException e)
        {
            GD.PushWarning(e.Message);
            return false;
        }
        if (command is not null) Execute(command);
        return true;
    }

    /// <summary>Image → Trim to content: crops to the bounds of every drawing (all layers, all frames).</summary>
    public bool TrimToContent()
    {
        if (Document is not { } doc) return false;
        FinishPending();
        var bounds = ResizeCanvasCommand.ContentBounds(doc);
        return !bounds.IsEmpty && ResizeCanvas(bounds, "Trim to content");
    }

    /// <summary>A different document was opened.</summary>
    public event Action? DocumentChanged;
    /// <summary>Tool, brush, active layer, onion skin, playback, or anything in the history changed.</summary>
    public event Action? StateChanged;
    /// <summary>The current frame changed (scrubbing, stepping, playback). Not folded into <see cref="StateChanged"/>
    /// so playback doesn't refresh every panel 24 times a second.</summary>
    public event Action? FrameChanged;

    public bool IsPlaying { get; private set; }
    public bool OnionEnabled { get; private set; } = true;
    public int OnionBack { get; private set; } = 2;
    public int OnionForward { get; private set; } = 2;

    public override void _EnterTree()
    {
        Instance = this;
        Shortcuts.Register();
        // Dev automation must neither depend on nor change the user's layout and bindings.
        // (--keep-settings opts a dev run back in, to test persistence.)
        var args = OS.GetCmdlineUserArgs();
        AppSettings.Ephemeral = System.Array.Exists(args, a => a.StartsWith("--screenshot=")) && System.Array.IndexOf(args, "--keep-settings") < 0;
        Settings = AppSettings.Load();
        Settings.ApplyBindings();
        AutoKey = Settings.AutoKey;
        TransformAllDrawings = Settings.TransformAllDrawings;
        TransformFilter = Settings.TransformFilter;
        // Deliver every tablet sample instead of one merged event per frame (blueprint: crisp strokes).
        Input.UseAccumulatedInput = false;
        // Video layers keep their frames as JPEG; Core decodes them through Godot's loader.
        Gopaint.Core.Media.VideoClip.Decoder = new Media.GodotImageDecoder();
        // JIT the paint pipeline off the main thread so the first real stroke doesn't hitch.
        System.Threading.Tasks.Task.Run(Gopaint.Core.Painting.Warmup.Run);
    }

    public void OpenDocument(Document document)
    {
        FinishPending(apply: false);
        if (Document is not null) Document.LayersChanged -= OnLayersChanged;
        Document = document;
        document.LayersChanged += OnLayersChanged;
        StopPlayback();
        History = new CommandHistory();
        History.Changed += OnHistoryChanged;
        CurrentFrame = 0;
        var all = document.AllLayers.ToList();
        ActiveLayer = all.LastOrDefault(l => l is RasterLayer) ?? all.LastOrDefault();
        _activeStackIndex = ActiveLayer is null ? -1 : document.StackIndexOf(ActiveLayer);
        _selection.Clear();
        if (ActiveLayer is not null) _selection.Add(ActiveLayer);
        DocumentChanged?.Invoke();
        StateChanged?.Invoke();
    }

    public void SetTool(ToolKind tool)
    {
        if (tool != Tool) FinishPending();
        Tool = tool;
        StateChanged?.Invoke();
    }

    // ---------------------------------------------------------------- colours, fill, eyedropper

    /// <summary>Sets the foreground colour; its alpha is forced to opaque (brush opacity is a brush setting).</summary>
    public void SetForeground(uint straight)
    {
        straight |= 0xFF000000u;
        if (straight == Brush.Color) return;
        Brush = Brush with { Color = straight };
        StateChanged?.Invoke();
    }

    public void SwapColors()
    {
        uint foreground = Brush.Color;
        Brush = Brush with { Color = Background };
        Background = foreground;
        StateChanged?.Invoke();
    }

    public void UpdateFill(Func<FillSettings, FillSettings> change)
    {
        Fill = change(Fill);
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Fills the region at a document pixel on the active layer's drawing at the current frame with the foreground
    /// colour. A frame where the layer shows nothing (or, with auto-key on, holds an earlier drawing) gets a new
    /// drawing first (one undo step with the fill).
    /// Returns false when nothing was filled.
    /// </summary>
    public bool FillAt(int x, int y)
    {
        if (IsStroking || Document is not { } doc || ActiveRaster is not { IsVisibleInTree: true } layer || !doc.Bounds.Contains(x, y))
            return false;
        StopPlayback();
        bool created = false;
        if (TrackEditCommand.DrawingForStroke(doc, layer, CurrentFrame, AutoKey) is { } newDrawing)
        {
            Execute(newDrawing);
            created = true;
        }
        long t = Dev.DevStats.Start();
        var fill = FloodFill.Create(doc, layer, CurrentFrame, x, y, Foreground, Fill);
        Dev.DevStats.Stop("fill.build", t);
        if (fill is null)
        {
            if (created) History.Rollback();
            return false;
        }
        Execute(fill, mergeWithPrevious: created);
        return true;
    }

    /// <summary>Eyedropper: the visible colour at a document pixel becomes the foreground. Transparent spots are ignored.</summary>
    public void PickColor(int x, int y)
    {
        if (Document is not { } doc) return;
        uint premul = FrameCompositor.SamplePixel(doc, CurrentFrame, x, y);
        if (Rgba.A(premul) == 0) return;
        SetForeground(Rgba.Unpremultiply(premul));
    }

    /// <summary>Settings for the current tool (brush and eraser keep separate sizes).</summary>
    public BrushSettings CurrentBrush => Tool == ToolKind.Eraser ? EraserBrush : Brush;

    public void UpdateCurrentBrush(Func<BrushSettings, BrushSettings> change)
    {
        if (Tool == ToolKind.Eraser) EraserBrush = change(EraserBrush);
        else Brush = change(Brush);
        StateChanged?.Invoke();
    }

    /// <summary>Stabilizer is shared by brush and eraser.</summary>
    public void CycleStabilizer()
    {
        var next = (StabilizerKind)(((int)Brush.Stabilizer + 1) % Enum.GetValues<StabilizerKind>().Length);
        float strength = next == StabilizerKind.PulledString ? 12f : 6f;
        Brush = Brush with { Stabilizer = next, StabilizerStrength = strength };
        EraserBrush = EraserBrush with { Stabilizer = next, StabilizerStrength = strength };
        StateChanged?.Invoke();
    }

    /// <summary>Runs <paramref name="command"/> through the history; a pending transform / crop is applied first.</summary>
    public void Execute(ICommand command, bool mergeWithPrevious = false)
    {
        FinishPending();
        History.Execute(command, mergeWithPrevious);
    }

    private void OnHistoryChanged()
    {
        // Undoing a length change (or shortening the animation) can leave the playhead past the end.
        if (Document is { } doc && CurrentFrame >= doc.FrameCount) SetCurrentFrame(doc.FrameCount - 1);
        StateChanged?.Invoke();
    }

    // ---------------------------------------------------------------- frames & playback

    /// <summary>Moves the playhead, clamped to the animation (0 … FrameCount-1). Ignored mid-stroke.</summary>
    public void SetCurrentFrame(int frame)
    {
        if (Document is not { } doc || IsStroking) return;
        frame = Math.Clamp(frame, 0, doc.FrameCount - 1);
        if (frame == CurrentFrame) return;
        FinishPending();
        CurrentFrame = frame;
        FrameChanged?.Invoke();
    }

    public void StepFrame(int delta)
    {
        StopPlayback();
        SetCurrentFrame(CurrentFrame + delta);
    }

    /// <summary>Jumps to the active layer's previous (-1) or next (+1) key.</summary>
    public void StepKey(int direction)
    {
        if (ActiveRaster is not { } layer) return;
        StopPlayback();
        var target = direction < 0 ? layer.Track.PreviousKeyFrame(CurrentFrame) : layer.Track.NextKeyFrame(CurrentFrame);
        if (target is { } f) SetCurrentFrame(f);
    }

    public void TogglePlayback()
    {
        if (IsPlaying) StopPlayback();
        else StartPlayback();
    }

    private double _playClock;
    private bool _lowProcessorBeforePlay;

    public void StartPlayback()
    {
        if (IsPlaying || IsStroking || Document is not { FrameCount: > 1 }) return;
        FinishPending();
        IsPlaying = true;
        _playClock = 0;
        _lowProcessorBeforePlay = OS.LowProcessorUsageMode;
        OS.LowProcessorUsageMode = false; // draw every frame
        SetProcess(true);
        StateChanged?.Invoke();
    }

    public void StopPlayback()
    {
        if (!IsPlaying) return;
        IsPlaying = false;
        SetProcess(false);
        OS.LowProcessorUsageMode = _lowProcessorBeforePlay;
        StateChanged?.Invoke();
    }

    public override void _Ready() => SetProcess(false); // only runs during playback

    public override void _Process(double delta)
    {
        if (!IsPlaying || Document is not { } doc) return;
        double frameTime = 1.0 / doc.Fps;
        _playClock += delta;
        if (_playClock > 0.25) _playClock = frameTime; // after a hitch, skip ahead one frame instead of racing
        int steps = (int)(_playClock / frameTime);
        if (steps == 0) return;
        _playClock -= steps * frameTime;
        SetCurrentFrame((CurrentFrame + steps) % doc.FrameCount);
    }

    /// <summary>
    /// What painting on a frame that holds an earlier drawing does: edit it (Off) or key a new empty drawing /
    /// a copy of it there first. App-wide and saved in the user's settings, not in the document.
    /// </summary>
    public AutoKeyMode AutoKey { get; private set; }

    public void SetAutoKey(AutoKeyMode mode)
    {
        if (mode == AutoKey) return;
        AutoKey = mode;
        Settings.AutoKey = mode;
        if (mode != AutoKeyMode.Off) Settings.AutoKeyOnMode = mode;
        Settings.Save();
        StateChanged?.Invoke();
    }

    /// <summary>Switches auto-key off, or back on in the mode it was last on in.</summary>
    public void ToggleAutoKey() =>
        SetAutoKey(AutoKey != AutoKeyMode.Off ? AutoKeyMode.Off :
            Settings.AutoKeyOnMode == AutoKeyMode.Off ? AutoKeyMode.Duplicate : Settings.AutoKeyOnMode);

    public void SetOnion(bool? enabled = null, int? back = null, int? forward = null)
    {
        OnionEnabled = enabled ?? OnionEnabled;
        OnionBack = Math.Clamp(back ?? OnionBack, 0, 10);
        OnionForward = Math.Clamp(forward ?? OnionForward, 0, 10);
        StateChanged?.Invoke();
    }

    // ---------------------------------------------------------------- timeline edits (active layer)

    /// <summary>
    /// New empty drawing (or a copy of the one shown) on the active layer; see <see cref="TrackEditCommand.NewDrawing"/>
    /// for where it lands. The playhead follows it.
    /// </summary>
    public void NewDrawing(bool duplicate) => EditTrack((doc, layer) => TrackEditCommand.NewDrawing(doc, layer, CurrentFrame, duplicate));
    public void RemoveKey() => EditTrack((doc, layer) => TrackEditCommand.RemoveKey(doc, layer, CurrentFrame));
    public void InsertFrame() => EditTrack((doc, layer) => TrackEditCommand.InsertFrame(doc, layer, CurrentFrame));
    public void DeleteFrame() => EditTrack((doc, layer) => TrackEditCommand.DeleteFrame(doc, layer, CurrentFrame));

    private void EditTrack(Func<Document, RasterLayer, TrackEditCommand?> build)
    {
        if (IsStroking || Document is not { } doc || ActiveRaster is not { } layer) return;
        StopPlayback();
        if (build(doc, layer) is not { } command) return;
        Execute(command);
        SetCurrentFrame(command.TargetFrame);
    }

    /// <summary>Frame rate and length. Pass <paramref name="mergeWithPrevious"/> for repeated spin-box steps.</summary>
    public void SetTiming(int fps, int frameCount, bool mergeWithPrevious = false)
    {
        if (IsStroking || Document is not { } doc) return;
        fps = Math.Clamp(fps, 1, 120);
        frameCount = Math.Max(1, frameCount);
        if (fps == doc.Fps && frameCount == doc.FrameCount) return;
        Execute(new SetTimingCommand(doc, fps, frameCount), mergeWithPrevious);
    }
    /// <summary>A pending transform / crop with changes is cancelled instead (that is the undo); without changes it just goes.</summary>
    public bool Undo() => !IsStroking && !CancelPendingForUndo() && History.Undo();
    public bool Redo() => !IsStroking && !CancelPendingForUndo() && History.Redo();

    private bool CancelPendingForUndo()
    {
        bool had = PendingEdit is { HasChanges: true };
        FinishPending(apply: false);
        return had;
    }

    // ---------------------------------------------------------------- layers

    private int _activeStackIndex = -1; // where the active layer was (Document.AllLayers), to pick a neighbour if it disappears

    private readonly List<Layer> _selection = new();

    /// <summary>
    /// Selected layers in stack order (bottom first, a group after its members); always contains
    /// <see cref="ActiveLayer"/>. May hold a group and layers inside it.
    /// </summary>
    public IReadOnlyList<Layer> SelectedLayers => _selection;

    /// <summary>Folded in the layer panel and timeline (view state: saved in the file, not undoable, not an edit).</summary>
    public bool IsCollapsed(GroupLayer group) => group.Collapsed;

    public void SetCollapsed(GroupLayer group, bool collapsed)
    {
        if (group.Collapsed == collapsed) return;
        group.Collapsed = collapsed;
        StateChanged?.Invoke();
    }

    /// <summary>Unfolds every group <paramref name="layer"/> is in, so its row shows.</summary>
    private void Reveal(Layer layer)
    {
        for (var p = layer.Parent; p is not null; p = p.Parent) p.Collapsed = false;
    }

    /// <summary>The rows the layer panel and timeline show, top first: members of folded groups left out.</summary>
    public List<Layer> LayerRows()
    {
        var rows = new List<Layer>();
        void Add(IReadOnlyList<Layer> list)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                rows.Add(list[i]);
                if (list[i] is GroupLayer g && !IsCollapsed(g)) Add(g.Children);
            }
        }
        if (Document is { } doc) Add(doc.Layers);
        return rows;
    }

    /// <summary>Makes <paramref name="layer"/> active and the only selected layer.</summary>
    public void SetActiveLayer(Layer layer)
    {
        if (IsStroking || Document is null || !Document.Contains(layer)) return;
        if (ReferenceEquals(layer, ActiveLayer) && _selection.Count == 1) return;
        SetSelection(new[] { layer }, layer);
    }

    /// <summary>Multi-selection from the layer panel; <paramref name="active"/> is always included.</summary>
    public void SetSelection(IEnumerable<Layer> layers, Layer active)
    {
        if (IsStroking || Document is not { } doc || !doc.Contains(active)) return;
        var list = InStackOrder(doc, layers.Where(doc.Contains).Append(active));
        if (ReferenceEquals(active, ActiveLayer) && list.SequenceEqual(_selection)) return;
        FinishPending();
        _selection.Clear();
        _selection.AddRange(list);
        ActiveLayer = active;
        _activeStackIndex = doc.StackIndexOf(active);
        Reveal(active);
        StateChanged?.Invoke();
    }

    private static List<Layer> InStackOrder(Document doc, IEnumerable<Layer> layers)
    {
        var set = layers.ToHashSet();
        return doc.AllLayers.Where(set.Contains).ToList();
    }

    /// <summary>Executes an already-applied multi-layer edit (see <see cref="MultiLayerEdits"/>), if any.</summary>
    private bool ExecuteMacro(Gopaint.Core.History.MacroCommand? macro)
    {
        if (macro is null) return false;
        Execute(macro);
        return true;
    }

    /// <summary>Selects the row <paramref name="delta"/> rows up (+) or down (-) in the layer panel.</summary>
    public void SelectLayerRelative(int delta)
    {
        if (Document is null || ActiveLayer is null) return;
        var rows = LayerRows();
        int i = rows.IndexOf(ActiveLayer) - delta; // rows are top first
        if (i >= 0 && i < rows.Count) SetActiveLayer(rows[i]);
    }

    /// <summary>
    /// Where a new layer goes: directly above the active layer in its group — or, when the active layer is a group,
    /// on top inside it (Photoshop).
    /// </summary>
    private (GroupLayer? Parent, int Index) InsertionPoint(Document doc) => ActiveLayer switch
    {
        GroupLayer g => (g, g.Children.Count),
        { } l => (l.Parent, doc.IndexOf(l) + 1),
        null => (null, doc.Layers.Count),
    };

    /// <summary>New empty layer directly above the active one (inside it if it is a group); it becomes active.</summary>
    public void AddLayer()
    {
        if (IsStroking || Document is not { } doc) return;
        var (parent, index) = InsertionPoint(doc);
        var command = AddLayerCommand.NewRaster(doc, parent, index, NextName(doc, "Layer"));
        Execute(command);
        SetActiveLayer(command.Layer);
    }

    /// <summary>New empty group where <see cref="AddLayer"/> would put a layer; it becomes active.</summary>
    public void AddGroup()
    {
        if (IsStroking || Document is not { } doc) return;
        var (parent, index) = InsertionPoint(doc);
        var command = AddLayerCommand.NewGroup(doc, parent, index, NextName(doc, "Group"));
        Execute(command);
        SetActiveLayer(command.Layer);
    }

    /// <summary>Puts the selected layers into a new group in place of the topmost of them; the group becomes active.</summary>
    public void GroupSelected()
    {
        if (IsStroking || Document is not { } doc || _selection.Count == 0) return;
        if (ExecuteMacro(MultiLayerEdits.Group(doc, _selection.ToList(), NextName(doc, "Group"), out var group)))
            SetActiveLayer(group!);
    }

    public bool CanUngroup => ActiveLayer is GroupLayer;

    public bool CanFlattenGroup => !IsStroking && ActiveLayer is GroupLayer;

    /// <summary>Replaces the active group with one raster layer of its content (<see cref="FlattenGroupCommand"/>); that layer becomes active.</summary>
    public void FlattenActiveGroup()
    {
        if (!CanFlattenGroup || Document is not { } doc) return;
        var command = new FlattenGroupCommand(doc, (GroupLayer)ActiveLayer!);
        Execute(command);
        SetActiveLayer(command.Flat);
    }

    /// <summary>Moves the active group's members out into its place and removes it; the members become the selection.</summary>
    public void UngroupActive()
    {
        if (IsStroking || Document is not { } doc || ActiveLayer is not GroupLayer group) return;
        var members = group.Children.ToList();
        if (!ExecuteMacro(MultiLayerEdits.Ungroup(doc, group))) return;
        if (members.Count > 0) SetSelection(members, members[^1]);
    }

    /// <summary>Duplicates every selected layer (a group with everything in it); the copies become the selection.</summary>
    public void DuplicateSelected()
    {
        if (IsStroking || Document is not { } doc || ActiveLayer is not { } active) return;
        var sources = MultiLayerEdits.Outermost(doc, _selection);
        if (!ExecuteMacro(MultiLayerEdits.Duplicate(doc, sources, out var copies))) return;
        int i = sources.IndexOf(active);
        SetSelection(copies, copies[i >= 0 ? i : copies.Count - 1]);
    }

    /// <summary>Deletes the selected layers unless that would delete every layer.</summary>
    public void DeleteSelected()
    {
        if (IsStroking || Document is not { } doc) return;
        ExecuteMacro(MultiLayerEdits.Delete(doc, _selection.ToList()));
    }

    public bool CanDeleteSelected =>
        Document is { } doc && _selection.Count > 0 && !doc.Layers.All(MultiLayerEdits.Outermost(doc, _selection).Contains);

    /// <summary>Shows the selected layers if any is hidden, otherwise hides them all.</summary>
    public void ToggleSelectedVisible()
    {
        if (IsStroking || Document is not { } doc || _selection.Count == 0) return;
        bool show = _selection.Any(l => !l.Visible);
        ExecuteMacro(MultiLayerEdits.SetProperties(doc, _selection.ToList(), p => p with { Visible = show }, show ? "Show layers" : "Hide layers"));
    }

    /// <summary>
    /// Adds an image as a new layer above the active one, keyed at <paramref name="frame"/> (default: the current
    /// frame; clamped to the animation); it becomes active. Returns whether it was added.
    /// </summary>
    public bool ImportImageLayer(uint[] straightPixels, int width, int height, string name, int? frame = null)
    {
        if (IsStroking || Document is not { } doc) return false;
        StopPlayback();
        var (parent, index) = InsertionPoint(doc);
        int at = Math.Clamp(frame ?? CurrentFrame, 0, doc.FrameCount - 1);
        var command = AddLayerCommand.FromImage(doc, parent, index, name, straightPixels, width, height, at);
        Execute(command);
        SetActiveLayer(command.Layer);
        return true;
    }

    // ---------------------------------------------------------------- media (video layers, sounds)

    /// <summary>An imported sound, ready to go on the timeline (see <see cref="ImportVideo"/> / <see cref="ImportAudio"/>).</summary>
    public sealed record ImportedSound(string Name, byte[] Data, string Format, double DurationSeconds, byte[]? Peaks);

    /// <summary>
    /// Adds footage as a video layer above the active layer, starting at <paramref name="startFrame"/>, with its
    /// sound (if any) and — when <paramref name="extend"/> — the animation lengthened to fit, as one undo step. The
    /// video layer becomes active.
    /// </summary>
    public void ImportVideo(string name, Gopaint.Core.Media.VideoClip clip, int startFrame, ImportedSound? sound, bool extend)
    {
        if (IsStroking || Document is not { } doc) return;
        StopPlayback();
        var (parent, index) = InsertionPoint(doc);
        var macro = new Gopaint.Core.History.MacroCommand("Import video");
        var add = AddLayerCommand.NewVideo(doc, parent, index, name, clip, startFrame);
        macro.Apply(add);
        int end = ((VideoLayer)add.Layer).EndFrame;
        if (sound is not null)
        {
            var audio = AddAudioClipCommand.Create(doc, sound.Name, sound.Data, sound.Format, sound.DurationSeconds, sound.Peaks, startFrame);
            macro.Apply(audio);
            end = Math.Max(end, startFrame + audio.Clip.FrameSpan(doc.Fps));
        }
        if (extend && end > doc.FrameCount) macro.Apply(new SetTimingCommand(doc, doc.Fps, end));
        Execute(macro);
        SetActiveLayer(add.Layer);
    }

    /// <summary>Adds a sound at <paramref name="startFrame"/> (lengthening the animation to fit when <paramref name="extend"/>), as one undo step.</summary>
    public Gopaint.Core.Media.AudioClip? ImportAudio(ImportedSound sound, int startFrame, bool extend)
    {
        if (IsStroking || Document is not { } doc) return null;
        StopPlayback();
        var macro = new Gopaint.Core.History.MacroCommand("Import audio");
        var add = AddAudioClipCommand.Create(doc, sound.Name, sound.Data, sound.Format, sound.DurationSeconds, sound.Peaks, startFrame);
        macro.Apply(add);
        int end = startFrame + add.Clip.FrameSpan(doc.Fps);
        if (extend && end > doc.FrameCount) macro.Apply(new SetTimingCommand(doc, doc.Fps, end));
        Execute(macro);
        return add.Clip;
    }

    /// <summary>Moves a video layer's clip; pass <paramref name="mergeWithPrevious"/> after the first step of a drag.</summary>
    public void MoveVideo(VideoLayer layer, int startFrame, bool mergeWithPrevious = false)
    {
        if (IsStroking || Document is not { } doc || !doc.Contains(layer)) return;
        startFrame = Math.Max(0, startFrame);
        if (startFrame == layer.StartFrame && !mergeWithPrevious) return;
        Execute(new SetVideoStartCommand(doc, layer, startFrame), mergeWithPrevious);
    }

    /// <summary>Moves / mutes / changes the volume of a sound; pass <paramref name="mergeWithPrevious"/> after the first step of a drag.</summary>
    public void SetAudio(Gopaint.Core.Media.AudioClip clip, Func<Gopaint.Core.Media.AudioClipSettings, Gopaint.Core.Media.AudioClipSettings> change,
        bool mergeWithPrevious = false)
    {
        if (IsStroking || Document is not { } doc || !doc.AudioClips.Contains(clip)) return;
        var after = change(clip.Settings);
        if (after == clip.Settings && !mergeWithPrevious) return;
        Execute(new SetAudioClipCommand(doc, clip, after), mergeWithPrevious);
    }

    public void RemoveAudio(Gopaint.Core.Media.AudioClip clip)
    {
        if (IsStroking || Document is not { } doc || !doc.AudioClips.Contains(clip)) return;
        Execute(new RemoveAudioClipCommand(doc, clip));
    }

    /// <summary>Changes several layers' settings as one undo step.</summary>
    public void SetPropertiesOf(IReadOnlyCollection<Layer> layers, Func<LayerProperties, LayerProperties> change, string name)
    {
        if (IsStroking || Document is not { } doc) return;
        ExecuteMacro(MultiLayerEdits.SetProperties(doc, layers, change, name));
    }

    /// <summary>Moves the selected layers as a block directly above / below <paramref name="anchor"/>, in its group.</summary>
    public void MoveSelectedNextTo(Layer anchor, bool above)
    {
        if (IsStroking || Document is not { } doc || _selection.Contains(anchor)) return;
        ExecuteMacro(MultiLayerEdits.MoveBlock(doc, _selection.ToList(), anchor, above));
    }

    /// <summary>Moves the selected layers as a block onto the top of <paramref name="group"/>'s members.</summary>
    public void MoveSelectedInto(GroupLayer group)
    {
        if (IsStroking || Document is not { } doc) return;
        group.Collapsed = false;
        if (!ExecuteMacro(MultiLayerEdits.MoveBlockTo(doc, _selection.ToList(), group, group.Children.Count))) StateChanged?.Invoke();
    }

    /// <summary>True when <paramref name="layer"/> is selected or inside a selected group (it moves with a drag).</summary>
    public bool MovesWithSelection(Layer layer) =>
        _selection.Contains(layer) || _selection.Any(s => s is GroupLayer g && layer.IsInside(g));

    public bool CanMergeSelected =>
        _selection.Count >= 2 && _selection.All(l => l is RasterLayer) && _selection.All(l => ReferenceEquals(l.Parent, _selection[0].Parent));

    /// <summary>Why the last <see cref="MergeSelected"/> was refused (None when it merged).</summary>
    public MergeDownBlocker LastMergeBlocker { get; private set; }

    /// <summary>Merges the selected layers into the lowest (see <see cref="MultiLayerEdits.Merge"/>); it becomes active.</summary>
    public void MergeSelected()
    {
        if (IsStroking || Document is not { } doc || !CanMergeSelected) return;
        var layers = _selection.OfType<RasterLayer>().ToList();
        var target = layers[0];
        bool merged = ExecuteMacro(MultiLayerEdits.Merge(doc, layers, out var blocker));
        LastMergeBlocker = blocker;
        if (merged) SetActiveLayer(target);
        else StateChanged?.Invoke();
    }

    /// <summary>
    /// Moves the active layer one place up (+1) or down (-1) in its group; past the top or bottom of the group it
    /// steps out of it, landing just above / below the group.
    /// </summary>
    public void MoveActiveLayer(int delta)
    {
        if (IsStroking || Document is not { } doc || ActiveLayer is not { } layer) return;
        int to = doc.IndexOf(layer) + delta;
        if (to >= 0 && to < doc.SiblingsOf(layer).Count) Execute(new MoveLayerCommand(doc, layer, to));
        else if (layer.Parent is { } group && MoveLayerCommand.ToSlot(doc, layer, group.Parent, doc.IndexOf(group) + (delta > 0 ? 1 : 0)) is { } move)
            Execute(move);
    }

    /// <summary>
    /// Why the active layer can't be merged down right now (<see cref="MergeDownBlocker.None"/> if it can).
    /// Ignores <see cref="IsStroking"/>: the panel refreshes on state changes, not on pen-down, so a stroke must not
    /// leave the button disabled. <see cref="MergeDown"/> itself refuses while stroking.
    /// </summary>
    public MergeDownBlocker MergeDownBlocker =>
        Document is { } doc && ActiveLayer is { } active ? MergeDownCommand.Check(doc, active) : MergeDownBlocker.NotInDocument;

    public bool CanMergeDown => !IsStroking && MergeDownBlocker == MergeDownBlocker.None;

    /// <summary>Merges the active layer into the one below (see <see cref="MergeDownCommand"/>); that layer becomes active.</summary>
    public void MergeDown()
    {
        if (!CanMergeDown) return;
        var command = new MergeDownCommand(Document!, (RasterLayer)ActiveLayer!);
        Execute(command);
        SetActiveLayer(command.Lower);
    }

    /// <summary>
    /// Changes a layer's settings. Pass <paramref name="mergeWithPrevious"/> for every change after the first of
    /// one continuous gesture (slider drag) so it undoes as one step.
    /// </summary>
    public void SetLayerProperties(Layer layer, Func<LayerProperties, LayerProperties> change, bool mergeWithPrevious = false)
    {
        if (IsStroking || Document is not { } doc) return;
        var after = layer.Sanitize(change(layer.Properties));
        if (after == layer.Properties) return;
        Execute(new SetLayerPropertiesCommand(doc, layer, after), mergeWithPrevious);
    }

    public void ToggleActiveClip()
    {
        if (ActiveLayer is { } l) SetLayerProperties(l, p => p with { ClipToBelow = !p.ClipToBelow });
    }

    public void ToggleActiveAlphaLock()
    {
        if (ActiveLayer is RasterLayer l) SetLayerProperties(l, p => p with { AlphaLock = !p.AlphaLock });
    }

    public void SetActiveBlendMode(BlendMode mode)
    {
        if (ActiveLayer is { } l) SetLayerProperties(l, p => p with { BlendMode = mode });
    }

    private void OnLayersChanged(LayersChangedEventArgs e)
    {
        if (Document is not { } doc) return;
        // Undo/redo can remove the active layer; fall back to whatever now sits where it was (a raster layer if any).
        _selection.RemoveAll(l => !doc.Contains(l));
        if (ActiveLayer is null || !doc.Contains(ActiveLayer))
        {
            var all = doc.AllLayers.ToList();
            ActiveLayer = null;
            if (all.Count > 0)
            {
                int i = Math.Clamp(_activeStackIndex, 0, all.Count - 1);
                for (int k = i; k >= 0 && ActiveLayer is null; k--) ActiveLayer = all[k] as RasterLayer;
                for (int k = i + 1; k < all.Count && ActiveLayer is null; k++) ActiveLayer = all[k] as RasterLayer;
                ActiveLayer ??= all[i];
            }
        }
        _activeStackIndex = ActiveLayer is null ? -1 : doc.StackIndexOf(ActiveLayer);
        var sorted = InStackOrder(doc, ActiveLayer is null ? _selection : _selection.Append(ActiveLayer));
        _selection.Clear();
        _selection.AddRange(sorted);
        StateChanged?.Invoke();
    }

    /// <summary>"Layer 4", "Group 2": the first number not used by a layer name yet.</summary>
    private static string NextName(Document doc, string prefix)
    {
        var names = doc.AllLayers.Select(l => l.Name).ToHashSet();
        int n = doc.AllLayers.Count(l => prefix == "Group" ? l is GroupLayer : l is RasterLayer) + 1;
        while (names.Contains($"{prefix} {n}")) n++;
        return $"{prefix} {n}";
    }
}
