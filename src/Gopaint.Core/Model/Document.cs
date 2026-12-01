using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>Which tiles of which cel changed.</summary>
public sealed record TilesChangedEventArgs(Layer Layer, Cel Cel, IReadOnlyCollection<TileCoord> Tiles);

/// <summary>How much of the picture a layer change can affect.</summary>
public enum LayerChangeKind
{
    /// <summary>Name or alpha lock: no pixels change.</summary>
    Metadata,
    /// <summary>Visibility, opacity or blend mode: only pixels covered by this layer's tiles change.</summary>
    Appearance,
    /// <summary>Layers added, removed, reordered or (un)clipped: anything may change.</summary>
    Structure,
}

/// <summary><paramref name="Layer"/> is the layer that was added, removed, moved or edited.</summary>
public sealed record LayersChangedEventArgs(Layer Layer, LayerChangeKind Kind);

/// <summary>
/// Keys of <paramref name="Layer"/> changed (which drawing shows at which frame), or — when it is null — the
/// document's frame rate or length.
/// </summary>
public sealed record TimelineChangedEventArgs(Layer? Layer);

/// <summary>
/// Root of the model: canvas size, frame rate, and the layer stack (index 0 = bottom).
/// Public members are read-only; edits go through commands or <see cref="DocumentBuilder"/> before
/// the document is in use.
/// </summary>
public sealed class Document
{
    private readonly List<Layer> _layers = new();
    private int _nextCelId = 1;
    private int _nextLayerId = 1;

    internal Document(int width, int height, int fps, int frameCount)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Canvas size must be positive.");
        if (fps <= 0) throw new ArgumentOutOfRangeException(nameof(fps));
        if (frameCount <= 0) throw new ArgumentOutOfRangeException(nameof(frameCount));
        Width = width;
        Height = height;
        Fps = fps;
        FrameCount = frameCount;
    }

    public int Width { get; }
    public int Height { get; }
    public int Fps { get; internal set; }
    public int FrameCount { get; internal set; }

    public PixelRect Bounds => new(0, 0, Width, Height);

    /// <summary>Layer stack, bottom first.</summary>
    public IReadOnlyList<Layer> Layers => _layers;

    /// <summary>All tile coordinates covering the canvas, row-major.</summary>
    public IEnumerable<TileCoord> CanvasTiles => Bounds.CoveredTiles();

    /// <summary>Raised after pixels of a cel change (stroke, undo, redo).</summary>
    public event Action<TilesChangedEventArgs>? TilesChanged;

    /// <summary>Raised after the layer stack or a layer's properties change (command, undo, redo).</summary>
    public event Action<LayersChangedEventArgs>? LayersChanged;

    /// <summary>Raised after keys, frame rate or length change (command, undo, redo).</summary>
    public event Action<TimelineChangedEventArgs>? TimelineChanged;

    public Layer? FindLayer(LayerId id)
    {
        foreach (var l in _layers)
            if (l.Id == id) return l;
        return null;
    }

    /// <summary>Index in <see cref="Layers"/> (0 = bottom), or -1 if the layer isn't in this document.</summary>
    public int IndexOf(Layer layer) => _layers.IndexOf(layer);

    /// <summary>Frames at which <paramref name="cel"/> of <paramref name="layer"/> is exposed are affected.</summary>
    internal void RaiseTilesChanged(Layer layer, Cel cel, IReadOnlyCollection<TileCoord> tiles) =>
        TilesChanged?.Invoke(new TilesChangedEventArgs(layer, cel, tiles));

    internal void RaiseLayersChanged(Layer layer, LayerChangeKind kind) =>
        LayersChanged?.Invoke(new LayersChangedEventArgs(layer, kind));

    internal void RaiseTimelineChanged(Layer? layer) => TimelineChanged?.Invoke(new TimelineChangedEventArgs(layer));

    /// <summary>Next ids to hand out — saved in files so ids stay unique after loading.</summary>
    internal int NextCelIdValue { get => _nextCelId; set => _nextCelId = value; }
    internal int NextLayerIdValue { get => _nextLayerId; set => _nextLayerId = value; }

    internal CelId NewCelId() => new(_nextCelId++);

    internal LayerId NewLayerId() => new(_nextLayerId++);

    internal void InsertLayer(int index, Layer layer) => _layers.Insert(index, layer);

    internal void RemoveLayerAt(int index) => _layers.RemoveAt(index);

    internal void MoveLayer(int from, int to)
    {
        var layer = _layers[from];
        _layers.RemoveAt(from);
        _layers.Insert(to, layer);
    }
}
