using Gopaint.Core.History;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>
/// Inserts a layer. The layer object is created once, when the command is built, so redo puts back the very
/// same object and other commands holding it (strokes on it) stay valid.
/// </summary>
public sealed class AddLayerCommand : ICommand
{
    private readonly Document _doc;
    private readonly int _index;

    private AddLayerCommand(Document doc, int index, Layer layer, string name)
    {
        if (index < 0 || index > doc.Layers.Count) throw new ArgumentOutOfRangeException(nameof(index));
        _doc = doc;
        _index = index;
        Layer = layer;
        Name = name;
    }

    public string Name { get; }
    public long MemoryBytes => 0; // duplicated tiles are shared with the source
    public Layer Layer { get; }

    /// <summary>
    /// A new raster layer at stack position <paramref name="index"/> holding an image, keyed at <paramref name="frame"/>
    /// (earlier frames show nothing). <paramref name="straightPixels"/> is a <paramref name="width"/> × <paramref name="height"/>
    /// straight-alpha RGBA image; it is centred on the canvas and cropped to it.
    /// </summary>
    public static AddLayerCommand FromImage(Document doc, int index, string name, ReadOnlySpan<uint> straightPixels,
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
        return new AddLayerCommand(doc, index, layer, "Import image");
    }

    /// <summary>A new empty raster layer at stack position <paramref name="index"/>, with a drawing on frame 0.</summary>
    public static AddLayerCommand NewRaster(Document doc, int index, string name)
    {
        var layer = new RasterLayer(doc.NewLayerId(), name);
        var cel = new RasterCel(doc.NewCelId(), new SparseTileGrid());
        layer.Track.AddCel(cel);
        layer.Track.SetKey(0, cel.Id);
        return new AddLayerCommand(doc, index, layer, "New layer");
    }

    /// <summary>
    /// A copy of <paramref name="source"/> placed directly above it: same settings, keys and drawings. Each cel
    /// gets a new id but shares its tiles copy-on-write, so duplicating costs no pixel memory.
    /// </summary>
    public static AddLayerCommand Duplicate(Document doc, RasterLayer source)
    {
        int index = doc.IndexOf(source);
        if (index < 0) throw new ArgumentException("Layer is not in the document.", nameof(source));
        var copy = new RasterLayer(doc.NewLayerId(), source.Name + " copy");
        copy.Apply(source.Properties with { Name = copy.Name });
        var ids = new Dictionary<CelId, CelId>();
        foreach (var (id, cel) in source.Track.Library)
        {
            var clone = new RasterCel(doc.NewCelId(), cel.Grid.Clone());
            copy.Track.AddCel(clone);
            ids[id] = clone.Id;
        }
        foreach (var (frame, celId) in source.Track.Keys)
            copy.Track.SetKey(frame, celId is { } c ? ids[c] : null);
        return new AddLayerCommand(doc, index + 1, copy, "Duplicate layer");
    }

    public void Do()
    {
        _doc.InsertLayer(_index, Layer);
        _doc.RaiseLayersChanged(Layer, LayerChangeKind.Structure);
    }

    public void Undo()
    {
        _doc.RemoveLayerAt(_index);
        _doc.RaiseLayersChanged(Layer, LayerChangeKind.Structure);
    }
}

/// <summary>Removes a layer; undo puts the same object back at the same position.</summary>
public sealed class RemoveLayerCommand : ICommand
{
    private readonly Document _doc;
    private int _index = -1;

    public RemoveLayerCommand(Document doc, Layer layer)
    {
        if (doc.IndexOf(layer) < 0) throw new ArgumentException("Layer is not in the document.", nameof(layer));
        _doc = doc;
        Layer = layer;
    }

    public string Name => "Delete layer";
    public long MemoryBytes => 0; // the tiles were already counted by the strokes that made them
    public Layer Layer { get; }

    public void Do()
    {
        _index = _doc.IndexOf(Layer);
        _doc.RemoveLayerAt(_index);
        _doc.RaiseLayersChanged(Layer, LayerChangeKind.Structure);
    }

    public void Undo()
    {
        _doc.InsertLayer(_index, Layer);
        _doc.RaiseLayersChanged(Layer, LayerChangeKind.Structure);
    }
}

/// <summary>Moves a layer to another stack position (0 = bottom).</summary>
public sealed class MoveLayerCommand : ICommand
{
    private readonly Document _doc;
    private readonly int _to;
    private int _from = -1;

    public MoveLayerCommand(Document doc, Layer layer, int toIndex)
    {
        if (doc.IndexOf(layer) < 0) throw new ArgumentException("Layer is not in the document.", nameof(layer));
        if (toIndex < 0 || toIndex >= doc.Layers.Count) throw new ArgumentOutOfRangeException(nameof(toIndex));
        _doc = doc;
        Layer = layer;
        _to = toIndex;
    }

    public string Name => "Move layer";
    public long MemoryBytes => 0;
    public Layer Layer { get; }

    public void Do()
    {
        _from = _doc.IndexOf(Layer);
        _doc.MoveLayer(_from, _to);
        _doc.RaiseLayersChanged(Layer, LayerChangeKind.Structure);
    }

    public void Undo()
    {
        _doc.MoveLayer(_to, _from);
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
        _after = after with { Opacity = Math.Clamp(after.Opacity, 0f, 1f) };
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
