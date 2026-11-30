using System;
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

    /// <summary>Set by the canvas while a stroke is in progress; document edits wait until pen-up.</summary>
    public bool IsStroking { get; set; }

    /// <summary>A different document was opened.</summary>
    public event Action? DocumentChanged;
    /// <summary>Tool, brush, active layer or frame changed.</summary>
    public event Action? StateChanged;

    public override void _EnterTree()
    {
        Instance = this;
        Shortcuts.Register();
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
        History = new CommandHistory();
        History.Changed += () => StateChanged?.Invoke();
        CurrentFrame = 0;
        ActiveLayer = null;
        for (int i = document.Layers.Count - 1; i >= 0 && ActiveLayer is null; i--)
            ActiveLayer = document.Layers[i] as RasterLayer;
        _activeIndex = ActiveLayer is null ? -1 : document.IndexOf(ActiveLayer);
        DocumentChanged?.Invoke();
        StateChanged?.Invoke();
    }

    public void SetTool(ToolKind tool)
    {
        Tool = tool;
        StateChanged?.Invoke();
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
    public bool Undo() => !IsStroking && History.Undo();
    public bool Redo() => !IsStroking && History.Redo();

    // ---------------------------------------------------------------- layers

    private int _activeIndex = -1; // where the active layer was, to pick a neighbour if it disappears

    public void SetActiveLayer(RasterLayer layer)
    {
        if (IsStroking || Document is null || ReferenceEquals(layer, ActiveLayer) || Document.IndexOf(layer) < 0) return;
        ActiveLayer = layer;
        _activeIndex = Document.IndexOf(layer);
        StateChanged?.Invoke();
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

    public void DuplicateActiveLayer()
    {
        if (IsStroking || Document is not { } doc || ActiveLayer is null) return;
        var command = AddLayerCommand.Duplicate(doc, ActiveLayer);
        Execute(command);
        SetActiveLayer((RasterLayer)command.Layer);
    }

    /// <summary>Deletes the active layer unless it is the last one.</summary>
    public void DeleteActiveLayer()
    {
        if (IsStroking || Document is not { } doc || ActiveLayer is null || doc.Layers.Count <= 1) return;
        Execute(new RemoveLayerCommand(doc, ActiveLayer));
    }

    public void MoveActiveLayer(int delta)
    {
        if (IsStroking || Document is not { } doc || ActiveLayer is null) return;
        int to = doc.IndexOf(ActiveLayer) + delta;
        if (to < 0 || to >= doc.Layers.Count) return;
        Execute(new MoveLayerCommand(doc, ActiveLayer, to));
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
