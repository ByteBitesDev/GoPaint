using Gopaint.Core.History;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>
/// Inserts a layer (a group with everything in it) at a position in a group or at the top level. The layer object
/// is created once, when the command is built, so redo puts back the very same object and other commands holding it
/// (strokes on it) stay valid.
/// </summary>
public sealed class AddLayerCommand : ICommand
{
    private readonly Document _doc;
    private readonly GroupLayer? _parent;
    private readonly int _index;

    private AddLayerCommand(Document doc, GroupLayer? parent, int index, Layer layer, string name)
    {
        if (parent is not null && !doc.Contains(parent)) throw new ArgumentException("Group is not in the document.", nameof(parent));
        if (index < 0 || index > doc.ChildrenOf(parent).Count) throw new ArgumentOutOfRangeException(nameof(index));
        _doc = doc;
        _parent = parent;
        _index = index;
        Layer = layer;
        Name = name;
    }

    public string Name { get; }
    public long MemoryBytes => 0; // duplicated tiles are shared with the source
    public Layer Layer { get; }

    /// <summary>
    /// A new raster layer at <paramref name="index"/> of the top level holding an image, keyed at <paramref name="frame"/>
    /// (earlier frames show nothing). <paramref name="straightPixels"/> is a <paramref name="width"/> × <paramref name="height"/>
    /// straight-alpha RGBA image; it is centred on the canvas and cropped to it.
    /// </summary>
    public static AddLayerCommand FromImage(Document doc, int index, string name, ReadOnlySpan<uint> straightPixels,
        int width, int height, int frame) => FromImage(doc, null, index, name, straightPixels, width, height, frame);

    /// <summary>Like the top-level <c>FromImage</c>, inside <paramref name="parent"/> (null = top level).</summary>
    public static AddLayerCommand FromImage(Document doc, GroupLayer? parent, int index, string name, ReadOnlySpan<uint> straightPixels,
        int width, int height, int frame)
    {
        if (width <= 0 || height <= 0 || straightPixels.Length < width * height) throw new ArgumentException("Bad image size.", nameof(straightPixels));
        var layer = new RasterLayer(doc.NewLayerId(), name);
        var grid = new SparseTileGrid();
        int ox = (doc.Width - width) / 2, oy = (doc.Height - height) / 2;
        var area = new PixelRect(ox, oy, width, height).Intersect(doc.Bounds);
        if (!area.IsEmpty)
        {
            // Copy the visible part row by row so tiles never spill outside the canvas.
            var rows = new uint[area.Width * area.Height];
            for (int y = 0; y < area.Height; y++)
                straightPixels.Slice((area.Y - oy + y) * width + (area.X - ox), area.Width).CopyTo(rows.AsSpan(y * area.Width, area.Width));
            grid.WriteStraightPixels(area.X, area.Y, area.Width, area.Height, rows);
            foreach (var c in grid.Coords.ToList()) grid.CaptureTile(c); // freeze: undo snapshots may share them
        }
        var cel = new RasterCel(doc.NewCelId(), grid);
        layer.Track.AddCel(cel);
        layer.Track.SetKey(Math.Max(0, frame), cel.Id);
        return new AddLayerCommand(doc, parent, index, layer, "Import image");
    }

    /// <summary>A new empty raster layer at <paramref name="index"/> of the top level, with a drawing on frame 0.</summary>
    public static AddLayerCommand NewRaster(Document doc, int index, string name) => NewRaster(doc, null, index, name);

    /// <summary>A new empty raster layer at <paramref name="index"/> of <paramref name="parent"/> (null = top level), with a drawing on frame 0.</summary>
    public static AddLayerCommand NewRaster(Document doc, GroupLayer? parent, int index, string name)
    {
        var layer = new RasterLayer(doc.NewLayerId(), name);
        var cel = new RasterCel(doc.NewCelId(), new SparseTileGrid());
        layer.Track.AddCel(cel);
        layer.Track.SetKey(0, cel.Id);
        return new AddLayerCommand(doc, parent, index, layer, "New layer");
    }

    /// <summary>A video layer showing <paramref name="clip"/> from <paramref name="startFrame"/>, at <paramref name="index"/> of <paramref name="parent"/>.</summary>
    public static AddLayerCommand NewVideo(Document doc, GroupLayer? parent, int index, string name, Media.VideoClip clip, int startFrame) =>
        new(doc, parent, index, new VideoLayer(doc.NewLayerId(), name, clip, Math.Max(0, startFrame)), "Import video");

    /// <summary>A new empty pass-through group at <paramref name="index"/> of <paramref name="parent"/> (null = top level).</summary>
    public static AddLayerCommand NewGroup(Document doc, GroupLayer? parent, int index, string name) =>
        new(doc, parent, index, new GroupLayer(doc.NewLayerId(), name), "New group");

    /// <summary>
    /// A copy of <paramref name="source"/> placed directly above it: same settings, keys and drawings — for a group,
    /// a copy of everything in it. Each cel gets a new id but shares its tiles copy-on-write, so duplicating costs
    /// no pixel memory.
    /// </summary>
    public static AddLayerCommand Duplicate(Document doc, Layer source)
    {
        int index = doc.IndexOf(source);
        if (index < 0) throw new ArgumentException("Layer is not in the document.", nameof(source));
        var copy = Copy(doc, source, source.Name + " copy");
        return new AddLayerCommand(doc, source.Parent, index + 1, copy, source is GroupLayer ? "Duplicate group" : "Duplicate layer");
    }

    private static Layer Copy(Document doc, Layer source, string name)
    {
        switch (source)
        {
            case RasterLayer raster:
            {
                var copy = new RasterLayer(doc.NewLayerId(), name);
                copy.Apply(raster.Properties with { Name = name });
                var ids = new Dictionary<CelId, CelId>();
                foreach (var (id, cel) in raster.Track.Library)
                {
                    var clone = new RasterCel(doc.NewCelId(), cel.Grid.Clone());
                    copy.Track.AddCel(clone);
                    ids[id] = clone.Id;
                }
                foreach (var (frame, celId) in raster.Track.Keys)
                    copy.Track.SetKey(frame, celId is { } c ? ids[c] : null);
                return copy;
            }
            case GroupLayer group:
            {
                var copy = new GroupLayer(doc.NewLayerId(), name) { Collapsed = group.Collapsed };
                copy.Apply(group.Properties with { Name = name });
                foreach (var child in group.Children)
                {
                    var c = Copy(doc, child, child.Name);
                    copy.ChildList.Add(c);
                    c.Parent = copy;
                }
                return copy;
            }
            case VideoLayer video:
            {
                var copy = new VideoLayer(doc.NewLayerId(), name, video.Clip, video.StartFrame); // frames are immutable: shared
                copy.Apply(video.Properties with { Name = name });
                return copy;
            }
            default:
                throw new NotSupportedException($"Can't duplicate a {source.GetType().Name}.");
        }
    }

    public void Do()
    {
        _doc.InsertLayer(_parent, _index, Layer);
        _doc.RaiseLayersChanged(Layer, LayerChangeKind.Structure);
    }

    public void Undo()
    {
        _doc.RemoveLayer(_parent, _index);
        _doc.RaiseLayersChanged(Layer, LayerChangeKind.Structure);
    }
}

/// <summary>Removes a layer (a group with everything in it); undo puts the same object back at the same position.</summary>
public sealed class RemoveLayerCommand : ICommand
{
    private readonly Document _doc;
    private GroupLayer? _parent;
    private int _index = -1;

    public RemoveLayerCommand(Document doc, Layer layer)
    {
        if (doc.IndexOf(layer) < 0) throw new ArgumentException("Layer is not in the document.", nameof(layer));
        _doc = doc;
        Layer = layer;
    }

    public string Name => Layer is GroupLayer ? "Delete group" : "Delete layer";
    public long MemoryBytes => 0; // the tiles were already counted by the strokes that made them
    public Layer Layer { get; }

    public void Do()
    {
        _parent = Layer.Parent;
        _index = _doc.IndexOf(Layer);
        _doc.RemoveLayer(_parent, _index);
        _doc.RaiseLayersChanged(Layer, LayerChangeKind.Structure);
    }

    public void Undo()
    {
        _doc.InsertLayer(_parent, _index, Layer);
        _doc.RaiseLayersChanged(Layer, LayerChangeKind.Structure);
    }
}

/// <summary>
/// Moves a layer to another position: within its group, or into another group / the top level.
/// <c>toIndex</c> is its index in the destination list once it is there (0 = bottom).
/// </summary>
public sealed class MoveLayerCommand : ICommand
{
    private readonly Document _doc;
    private readonly GroupLayer? _toParent;
    private readonly int _to;
    private GroupLayer? _fromParent;
    private int _from = -1;

    /// <summary>Moves <paramref name="layer"/> to <paramref name="toIndex"/> within its own group (or the top level).</summary>
    public MoveLayerCommand(Document doc, Layer layer, int toIndex) : this(doc, layer, layer.Parent, toIndex) { }

    public MoveLayerCommand(Document doc, Layer layer, GroupLayer? toParent, int toIndex)
    {
        if (doc.IndexOf(layer) < 0) throw new ArgumentException("Layer is not in the document.", nameof(layer));
        if (!doc.CanContain(toParent, layer)) throw new ArgumentException("A layer can't go into itself or a group inside it.", nameof(toParent));
        int count = doc.ChildrenOf(toParent).Count - (ReferenceEquals(toParent, layer.Parent) ? 1 : 0);
        if (toIndex < 0 || toIndex > count) throw new ArgumentOutOfRangeException(nameof(toIndex));
        _doc = doc;
        Layer = layer;
        _toParent = toParent;
        _to = toIndex;
    }

    /// <summary>
    /// The move that puts <paramref name="layer"/> just below what is now at <paramref name="slot"/> of
    /// <paramref name="parent"/> (slot = Count: on top), or null when it is already there.
    /// </summary>
    public static MoveLayerCommand? ToSlot(Document doc, Layer layer, GroupLayer? parent, int slot)
    {
        int to = slot;
        if (ReferenceEquals(parent, layer.Parent))
        {
            int from = doc.IndexOf(layer);
            if (from < slot) to--;
            if (to == from) return null;
        }
        return new MoveLayerCommand(doc, layer, parent, to);
    }

    public string Name => "Move layer";
    public long MemoryBytes => 0;
    public Layer Layer { get; }

    public void Do()
    {
        _fromParent = Layer.Parent;
        _from = _doc.IndexOf(Layer);
        _doc.RemoveLayer(_fromParent, _from);
        _doc.InsertLayer(_toParent, _to, Layer);
        _doc.RaiseLayersChanged(Layer, LayerChangeKind.Structure);
    }

    public void Undo()
    {
        _doc.RemoveLayer(_toParent, _to);
        _doc.InsertLayer(_fromParent, _from, Layer);
        _doc.RaiseLayersChanged(Layer, LayerChangeKind.Structure);
    }
}

/// <summary>
/// Changes a layer's name / visibility / opacity / blend mode / alpha lock / clipping. Consecutive changes to the
/// same layer can merge into one undo step (<see cref="CommandHistory.Execute(ICommand, bool)"/>), which is how
/// a slider drag becomes a single step.
/// </summary>
public sealed class SetLayerPropertiesCommand : IMergeableCommand
{
    private readonly Document _doc;
    private readonly LayerProperties _before;
    private LayerProperties _after;

    public SetLayerPropertiesCommand(Document doc, Layer layer, LayerProperties after)
    {
        _doc = doc;
        Layer = layer;
        _before = layer.Properties;
        _after = layer.Sanitize(after);
        Name = DescribeChange(_before, _after);
    }

    public string Name { get; private set; }
    public long MemoryBytes => 0;
    public Layer Layer { get; }

    public void Do() => Set(_before, _after);
    public void Undo() => Set(_after, _before);

    public bool TryMerge(ICommand next)
    {
        if (next is not SetLayerPropertiesCommand n || !ReferenceEquals(n.Layer, Layer)) return false;
        _after = n._after;
        Name = DescribeChange(_before, _after);
        return true;
    }

    private void Set(LayerProperties from, LayerProperties to)
    {
        Layer.Apply(to);
        _doc.RaiseLayersChanged(Layer, KindOf(from, to));
    }

    private static LayerChangeKind KindOf(LayerProperties a, LayerProperties b)
    {
        if (a.ClipToBelow != b.ClipToBelow) return LayerChangeKind.Structure;
        if (a.Visible != b.Visible || a.Opacity != b.Opacity || a.BlendMode != b.BlendMode) return LayerChangeKind.Appearance;
        return LayerChangeKind.Metadata;
    }

    private static string DescribeChange(LayerProperties a, LayerProperties b)
    {
        int changed = 0;
        string name = "Layer properties";
        void Check(bool differs, string what) { if (differs) { changed++; name = what; } }
        Check(a.Name != b.Name, "Rename layer");
        Check(a.Visible != b.Visible, b.Visible ? "Show layer" : "Hide layer");
        Check(a.Opacity != b.Opacity, "Layer opacity");
        Check(a.BlendMode != b.BlendMode, "Blend mode");
        Check(a.AlphaLock != b.AlphaLock, "Alpha lock");
        Check(a.ClipToBelow != b.ClipToBelow, b.ClipToBelow ? "Clip to layer below" : "Unclip layer");
        return changed == 1 ? name : "Layer properties";
    }
}

/// <summary>
/// Moves a video layer's clip on the timeline. Consecutive moves of the same layer merge (a drag is one undo step).
/// </summary>
public sealed class SetVideoStartCommand : IMergeableCommand
{
    private readonly Document _doc;
    private readonly int _before;
    private int _after;

    public SetVideoStartCommand(Document doc, VideoLayer layer, int startFrame)
    {
        _doc = doc;
        Layer = layer;
        _before = layer.StartFrame;
        _after = Math.Max(0, startFrame);
    }

    public string Name => "Move video";
    public long MemoryBytes => 0;
    public VideoLayer Layer { get; }

    public void Do() => Set(_after);
    public void Undo() => Set(_before);

    public bool TryMerge(ICommand next)
    {
        if (next is not SetVideoStartCommand n || !ReferenceEquals(n.Layer, Layer)) return false;
        _after = n._after;
        return true;
    }

    private void Set(int start)
    {
        Layer.StartFrame = start;
        _doc.RaiseTimelineChanged(Layer);
    }
}
