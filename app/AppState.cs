using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.App;

public enum ToolKind
{
    Brush,
    Eraser,
    Fill,
    Eyedropper,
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
    public RasterLayer? ActiveLayer { get; private set; }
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
        // Deliver every tablet sample instead of one merged event per frame (blueprint: crisp strokes).
        Input.UseAccumulatedInput = false;
        // JIT the paint pipeline off the main thread so the first real stroke doesn't hitch.
        System.Threading.Tasks.Task.Run(Gopaint.Core.Painting.Warmup.Run);
    }

    public void OpenDocument(Document document)
    {
        if (Document is not null) Document.LayersChanged -= OnLayersChanged;
        Document = document;
        document.LayersChanged += OnLayersChanged;
        StopPlayback();
        History = new CommandHistory();
        History.Changed += OnHistoryChanged;
        CurrentFrame = 0;
        ActiveLayer = null;
        for (int i = document.Layers.Count - 1; i >= 0 && ActiveLayer is null; i--)
            ActiveLayer = document.Layers[i] as RasterLayer;
        _activeIndex = ActiveLayer is null ? -1 : document.IndexOf(ActiveLayer);
        _selection.Clear();
        if (ActiveLayer is not null) _selection.Add(ActiveLayer);
        DocumentChanged?.Invoke();
        StateChanged?.Invoke();
    }

    public void SetTool(ToolKind tool)
    {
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
    /// colour. A frame where the layer shows nothing gets a new drawing first (one undo step with the fill).
    /// Returns false when nothing was filled.
    /// </summary>
    public bool FillAt(int x, int y)
    {
        if (IsStroking || Document is not { } doc || ActiveLayer is not { Visible: true } layer || !doc.Bounds.Contains(x, y))
            return false;
        StopPlayback();
        bool created = false;
        if (TrackEditCommand.DrawingForStroke(doc, layer, CurrentFrame) is { } newDrawing)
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

    public void Execute(ICommand command, bool mergeWithPrevious = false) => History.Execute(command, mergeWithPrevious);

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
        if (ActiveLayer is not { } layer) return;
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
        if (IsStroking || Document is not { } doc || ActiveLayer is not { } layer) return;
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
    public bool Undo() => !IsStroking && History.Undo();
    public bool Redo() => !IsStroking && History.Redo();

    // ---------------------------------------------------------------- layers

    private int _activeIndex = -1; // where the active layer was, to pick a neighbour if it disappears

    private readonly List<Layer> _selection = new();

    /// <summary>Selected layers, bottom first; always contains <see cref="ActiveLayer"/> (the one tools paint on).</summary>
    public IReadOnlyList<Layer> SelectedLayers => _selection;

    /// <summary>Makes <paramref name="layer"/> active and the only selected layer.</summary>
    public void SetActiveLayer(RasterLayer layer)
    {
        if (IsStroking || Document is null || Document.IndexOf(layer) < 0) return;
        if (ReferenceEquals(layer, ActiveLayer) && _selection.Count == 1) return;
        SetSelection(new[] { layer }, layer);
    }

    /// <summary>Multi-selection from the layer panel; <paramref name="active"/> is always included.</summary>
    public void SetSelection(IEnumerable<Layer> layers, RasterLayer active)
    {
        if (IsStroking || Document is not { } doc || doc.IndexOf(active) < 0) return;
        var list = layers.Where(l => doc.IndexOf(l) >= 0).Append(active).Distinct().OrderBy(doc.IndexOf).ToList();
        if (ReferenceEquals(active, ActiveLayer) && list.SequenceEqual(_selection)) return;
        _selection.Clear();
        _selection.AddRange(list);
        ActiveLayer = active;
        _activeIndex = doc.IndexOf(active);
        StateChanged?.Invoke();
    }

    private List<RasterLayer> SelectedRaster => _selection.OfType<RasterLayer>().ToList();

    /// <summary>Executes an already-applied multi-layer edit (see <see cref="MultiLayerEdits"/>), if any.</summary>
    private bool ExecuteMacro(Gopaint.Core.History.MacroCommand? macro)
    {
        if (macro is null) return false;
        Execute(macro);
        return true;
    }

    /// <summary>Selects the layer <paramref name="delta"/> positions up (+) or down (-) the stack.</summary>
    public void SelectLayerRelative(int delta)
    {
        if (Document is null || ActiveLayer is null) return;
        int i = Document.IndexOf(ActiveLayer) + delta;
        if (i >= 0 && i < Document.Layers.Count && Document.Layers[i] is RasterLayer l) SetActiveLayer(l);
    }

    /// <summary>New empty layer directly above the active one; it becomes active.</summary>
    public void AddLayer()
    {
        if (IsStroking || Document is not { } doc) return;
        int index = ActiveLayer is null ? doc.Layers.Count : doc.IndexOf(ActiveLayer) + 1;
        var command = AddLayerCommand.NewRaster(doc, index, NextLayerName(doc));
        Execute(command);
        SetActiveLayer((RasterLayer)command.Layer);
    }

    /// <summary>Duplicates every selected layer; the copies become the selection (the active layer's copy active).</summary>
    public void DuplicateSelected()
    {
        if (IsStroking || Document is not { } doc || ActiveLayer is not { } active) return;
        var sources = SelectedRaster;
        if (!ExecuteMacro(MultiLayerEdits.Duplicate(doc, sources, out var copies))) return;
        SetSelection(copies, copies[Math.Max(0, sources.IndexOf(active))]);
    }

    /// <summary>Deletes the selected layers unless that would delete every layer.</summary>
    public void DeleteSelected()
    {
        if (IsStroking || Document is not { } doc) return;
        ExecuteMacro(MultiLayerEdits.Delete(doc, _selection.ToList()));
    }

    public bool CanDeleteSelected => Document is { } doc && _selection.Count > 0 && _selection.Count < doc.Layers.Count;

    /// <summary>Shows the selected layers if any is hidden, otherwise hides them all.</summary>
    public void ToggleSelectedVisible()
    {
        if (IsStroking || Document is not { } doc || _selection.Count == 0) return;
        bool show = _selection.Any(l => !l.Visible);
        ExecuteMacro(MultiLayerEdits.SetProperties(doc, _selection.ToList(), p => p with { Visible = show }, show ? "Show layers" : "Hide layers"));
    }

    /// <summary>Adds an image as a new layer above the active one, keyed at the current frame; it becomes active.</summary>
    public void ImportImageLayer(uint[] straightPixels, int width, int height, string name)
    {
        if (IsStroking || Document is not { } doc) return;
        StopPlayback();
        int index = ActiveLayer is null ? doc.Layers.Count : doc.IndexOf(ActiveLayer) + 1;
        var command = AddLayerCommand.FromImage(doc, index, name, straightPixels, width, height, CurrentFrame);
        Execute(command);
        SetActiveLayer((RasterLayer)command.Layer);
    }

    /// <summary>Changes several layers' settings as one undo step.</summary>
    public void SetPropertiesOf(IReadOnlyCollection<Layer> layers, Func<LayerProperties, LayerProperties> change, string name)
    {
        if (IsStroking || Document is not { } doc) return;
        ExecuteMacro(MultiLayerEdits.SetProperties(doc, layers, change, name));
    }

    /// <summary>Moves the selected layers as a block directly above / below <paramref name="anchor"/>.</summary>
    public void MoveSelectedNextTo(Layer anchor, bool above)
    {
        if (IsStroking || Document is not { } doc || _selection.Contains(anchor)) return;
        ExecuteMacro(MultiLayerEdits.MoveBlock(doc, _selection.ToList(), anchor, above));
    }

    public bool CanMergeSelected => _selection.Count >= 2 && _selection.All(l => l is RasterLayer);

    /// <summary>Why the last <see cref="MergeSelected"/> was refused (None when it merged).</summary>
    public MergeDownBlocker LastMergeBlocker { get; private set; }

    /// <summary>Merges the selected layers into the lowest (see <see cref="MultiLayerEdits.Merge"/>); it becomes active.</summary>
    public void MergeSelected()
    {
        if (IsStroking || Document is not { } doc || !CanMergeSelected) return;
        var target = (RasterLayer)_selection[0];
        bool merged = ExecuteMacro(MultiLayerEdits.Merge(doc, SelectedRaster, out var blocker));
        LastMergeBlocker = blocker;
        if (merged) SetActiveLayer(target);
        else StateChanged?.Invoke();
    }

    public void MoveActiveLayer(int delta)
    {
        if (IsStroking || Document is not { } doc || ActiveLayer is null) return;
        int to = doc.IndexOf(ActiveLayer) + delta;
        if (to < 0 || to >= doc.Layers.Count) return;
        Execute(new MoveLayerCommand(doc, ActiveLayer, to));
    }

    /// <summary>Moves <paramref name="layer"/> to stack position <paramref name="toIndex"/> (0 = bottom); no-op if it is already there.</summary>
    public void MoveLayer(Layer layer, int toIndex)
    {
        if (IsStroking || Document is not { } doc) return;
        int from = doc.IndexOf(layer);
        if (from < 0 || toIndex < 0 || toIndex >= doc.Layers.Count || toIndex == from) return;
        Execute(new MoveLayerCommand(doc, layer, toIndex));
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
        var command = new MergeDownCommand(Document!, ActiveLayer!);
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
        var after = change(layer.Properties);
        if (after == layer.Properties) return;
        Execute(new SetLayerPropertiesCommand(doc, layer, after), mergeWithPrevious);
    }

    public void ToggleActiveClip()
    {
        if (ActiveLayer is { } l) SetLayerProperties(l, p => p with { ClipToBelow = !p.ClipToBelow });
    }

    public void ToggleActiveAlphaLock()
    {
        if (ActiveLayer is { } l) SetLayerProperties(l, p => p with { AlphaLock = !p.AlphaLock });
    }

    public void SetActiveBlendMode(BlendMode mode)
    {
        if (ActiveLayer is { } l) SetLayerProperties(l, p => p with { BlendMode = mode });
    }

    private void OnLayersChanged(LayersChangedEventArgs e)
    {
        if (Document is not { } doc) return;
        // Undo/redo can remove the active layer; fall back to whatever now sits where it was.
        _selection.RemoveAll(l => doc.IndexOf(l) < 0);
        if (ActiveLayer is null || doc.IndexOf(ActiveLayer) < 0)
        {
            ActiveLayer = null;
            if (doc.Layers.Count > 0)
            {
                int i = Math.Clamp(_activeIndex, 0, doc.Layers.Count - 1);
                for (int k = i; k >= 0 && ActiveLayer is null; k--) ActiveLayer = doc.Layers[k] as RasterLayer;
                for (int k = i + 1; k < doc.Layers.Count && ActiveLayer is null; k++) ActiveLayer = doc.Layers[k] as RasterLayer;
            }
        }
        _activeIndex = ActiveLayer is null ? -1 : doc.IndexOf(ActiveLayer);
        if (ActiveLayer is not null && !_selection.Contains(ActiveLayer)) _selection.Add(ActiveLayer);
        _selection.Sort((a, b) => doc.IndexOf(a).CompareTo(doc.IndexOf(b)));
        StateChanged?.Invoke();
    }

    private static string NextLayerName(Document doc)
    {
        for (int n = doc.Layers.Count + 1; ; n++)
        {
            string name = $"Layer {n}";
            bool taken = false;
            foreach (var l in doc.Layers) taken |= l.Name == name;
            if (!taken) return name;
        }
    }
}
