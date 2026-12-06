using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>Which tiles of which cel changed.</summary>
public sealed record TilesChangedEventArgs(Layer Layer, Cel Cel, IReadOnlyCollection<TileCoord> Tiles);

/// <summary>How much of the picture a layer change can affect.</summary>
public enum LayerChangeKind
{
    /// <summary>Name or alpha lock: no pixels change.</summary>
    Metadata,
    /// <summary>Visibility, opacity or blend mode: only pixels covered by this layer's tiles (a group: its members' tiles) change.</summary>
    Appearance,
    /// <summary>Layers added, removed, reordered, (un)grouped or (un)clipped: anything may change.</summary>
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
/// The canvas became <paramref name="Width"/> × <paramref name="Height"/>; content moved by (<paramref name="OffsetX"/>,
/// <paramref name="OffsetY"/>) — old pixel (x, y) is now at (x + OffsetX, y + OffsetY).
/// </summary>
public sealed record CanvasResizedEventArgs(int Width, int Height, int OffsetX, int OffsetY);

/// <summary>An audio clip was added, removed or retimed / re-mixed.</summary>
public sealed record AudioChangedEventArgs(Media.AudioClip Clip);

/// <summary>
/// Root of the model: canvas size, frame rate, and the layer tree (each list bottom first; groups hold their own).
/// Public members are read-only; edits go through commands or <see cref="DocumentBuilder"/> before
/// the document is in use.
/// </summary>
public sealed class Document
{
    private readonly List<Layer> _layers = new();
    private readonly List<Media.AudioClip> _audio = new();
    private int _nextAudioId = 1;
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

    public int Width { get; internal set; }
    public int Height { get; internal set; }
    public int Fps { get; internal set; }
    public int FrameCount { get; internal set; }

    public PixelRect Bounds => new(0, 0, Width, Height);

    /// <summary>Top-level layers, bottom first. Groups hold their members (<see cref="GroupLayer.Children"/>).</summary>
    public IReadOnlyList<Layer> Layers => _layers;

    /// <summary>All tile coordinates covering the canvas, row-major.</summary>
    public IEnumerable<TileCoord> CanvasTiles => Bounds.CoveredTiles();

    /// <summary>Raised after pixels of a cel change (stroke, undo, redo).</summary>
    public event Action<TilesChangedEventArgs>? TilesChanged;

    /// <summary>Raised after the layer stack or a layer's properties change (command, undo, redo).</summary>
    public event Action<LayersChangedEventArgs>? LayersChanged;

    /// <summary>Sounds on the timeline, in the order they were added.</summary>
    public IReadOnlyList<Media.AudioClip> AudioClips => _audio;

    /// <summary>Raised after an audio clip is added, removed or changed (command, undo, redo).</summary>
    public event Action<AudioChangedEventArgs>? AudioChanged;

    /// <summary>Raised after keys, frame rate or length change (command, undo, redo).</summary>
    public event Action<TimelineChangedEventArgs>? TimelineChanged;

    /// <summary>Raised after the canvas size changes (crop, canvas size, undo, redo): every pixel may have moved.</summary>
    public event Action<CanvasResizedEventArgs>? CanvasResized;

    internal void RaiseCanvasResized(CanvasResizedEventArgs e) => CanvasResized?.Invoke(e);

    /// <summary>Finds a layer anywhere in the tree.</summary>
    public Layer? FindLayer(LayerId id)
    {
        foreach (var l in AllLayers)
            if (l.Id == id) return l;
        return null;
    }

    /// <summary>
    /// Every layer at any depth in stack order: bottom first, a group right after (above) its members — the
    /// layer panel's rows read top-down are this list reversed.
    /// </summary>
    public IEnumerable<Layer> AllLayers
    {
        get
        {
            foreach (var l in _layers)
            {
                if (l is GroupLayer g)
                    foreach (var d in g.Descendants) yield return d;
                yield return l;
            }
        }
    }

    /// <summary>The list <paramref name="parent"/>'s members live in (bottom first); null = the top level.</summary>
    public IReadOnlyList<Layer> ChildrenOf(GroupLayer? parent) => parent is null ? _layers : parent.ChildList;

    /// <summary>The list <paramref name="layer"/> lives in, i.e. it and its siblings.</summary>
    public IReadOnlyList<Layer> SiblingsOf(Layer layer) => ChildrenOf(layer.Parent);

    /// <summary>True when <paramref name="layer"/> is in this document's tree (at any depth).</summary>
    public bool Contains(Layer layer)
    {
        var l = layer;
        while (l.Parent is { } p)
        {
            if (!p.ChildList.Contains(l)) return false;
            l = p;
        }
        return _layers.Contains(l);
    }

    /// <summary>
    /// Index among its siblings (0 = bottom of its group, or of the document at the top level), or -1 if the layer
    /// isn't in this document.
    /// </summary>
    public int IndexOf(Layer layer) => Contains(layer) ? ListOf(layer.Parent).IndexOf(layer) : -1;

    /// <summary>Position in <see cref="AllLayers"/> (global stack order), or -1. O(layers).</summary>
    public int StackIndexOf(Layer layer)
    {
        int i = 0;
        foreach (var l in AllLayers)
        {
            if (ReferenceEquals(l, layer)) return i;
            i++;
        }
        return -1;
    }

    /// <summary>True when <paramref name="layer"/> can be put into <paramref name="parent"/> (not into itself or its own members).</summary>
    public bool CanContain(GroupLayer? parent, Layer layer) =>
        parent is null || (Contains(parent) && !ReferenceEquals(parent, layer) && !(layer is GroupLayer g && parent.IsInside(g)));

    /// <summary>Frames at which <paramref name="cel"/> of <paramref name="layer"/> is exposed are affected.</summary>
    internal void RaiseTilesChanged(Layer layer, Cel cel, IReadOnlyCollection<TileCoord> tiles) =>
        TilesChanged?.Invoke(new TilesChangedEventArgs(layer, cel, tiles));

    internal void RaiseLayersChanged(Layer layer, LayerChangeKind kind) =>
        LayersChanged?.Invoke(new LayersChangedEventArgs(layer, kind));

    internal void RaiseTimelineChanged(Layer? layer) => TimelineChanged?.Invoke(new TimelineChangedEventArgs(layer));

    internal void RaiseAudioChanged(Media.AudioClip clip) => AudioChanged?.Invoke(new AudioChangedEventArgs(clip));

    internal int NextAudioIdValue { get => _nextAudioId; set => _nextAudioId = value; }

    internal Media.AudioClipId NewAudioId() => new(_nextAudioId++);

    internal void InsertAudio(int index, Media.AudioClip clip) => _audio.Insert(index, clip);

    internal void RemoveAudio(Media.AudioClip clip) => _audio.Remove(clip);

    /// <summary>Next ids to hand out — saved in files so ids stay unique after loading.</summary>
    internal int NextCelIdValue { get => _nextCelId; set => _nextCelId = value; }
    internal int NextLayerIdValue { get => _nextLayerId; set => _nextLayerId = value; }

    internal CelId NewCelId() => new(_nextCelId++);

    internal LayerId NewLayerId() => new(_nextLayerId++);

    private List<Layer> ListOf(GroupLayer? parent) => parent is null ? _layers : parent.ChildList;

    internal void InsertLayer(GroupLayer? parent, int index, Layer layer)
    {
        ListOf(parent).Insert(index, layer);
        layer.Parent = parent;
    }

    /// <summary>Removes the layer at <paramref name="index"/> of <paramref name="parent"/>; it keeps its <see cref="Layer.Parent"/>.</summary>
    internal void RemoveLayer(GroupLayer? parent, int index) => ListOf(parent).RemoveAt(index);
}
