using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.Core.IO;

/// <summary>
/// Everything a <c>.gopaint</c> file stores, captured on the thread that owns the document. Tiles are frozen and
/// shared, never copied, so capturing costs O(tiles) and the snapshot can be written on a worker thread while the
/// user keeps editing: edits replace tiles in grids, they never change a frozen tile.
/// </summary>
public sealed class DocumentSnapshot
{
    internal sealed record CelSnap(int Id, (TileCoord Coord, Tile Tile)[] Tiles);

    /// <summary>A layer; <see cref="Children"/> holds a group's members (bottom first) and is null for raster layers.</summary>
    internal sealed record LayerSnap(int Id, string Kind, LayerProperties Properties, CelSnap[] Cels,
        KeyValuePair<int, CelId?>[] Keys, LayerSnap[]? Children);

    private DocumentSnapshot() { }

    internal int Width { get; private init; }
    internal int Height { get; private init; }
    internal int Fps { get; private init; }
    internal int FrameCount { get; private init; }
    internal int NextLayerId { get; private init; }
    internal int NextCelId { get; private init; }
    /// <summary>Bottom first.</summary>
    internal LayerSnap[] Layers { get; private init; } = Array.Empty<LayerSnap>();

    public static DocumentSnapshot Capture(Document doc) => new()
    {
        Width = doc.Width,
        Height = doc.Height,
        Fps = doc.Fps,
        FrameCount = doc.FrameCount,
        NextLayerId = doc.NextLayerIdValue,
        NextCelId = doc.NextCelIdValue,
        Layers = doc.Layers.Select(CaptureLayer).ToArray(),
    };

    /// <summary>
    /// A separate document with the captured state, sharing the snapshot's frozen tiles (O(tiles), no pixel copies):
    /// render it on a worker thread (export) while the original keeps being edited. Same ids as the original.
    /// </summary>
    public Document ToDocument()
    {
        var doc = new Document(Width, Height, Fps, FrameCount) { NextLayerIdValue = NextLayerId, NextCelIdValue = NextCelId };
        foreach (var l in Layers) Restore(doc, null, l);
        return doc;
    }

    private static void Restore(Document doc, GroupLayer? parent, LayerSnap snap)
    {
        Layer layer;
        if (snap.Children is { } children)
        {
            var group = new GroupLayer(new LayerId(snap.Id), snap.Properties.Name);
            group.Apply(snap.Properties);
            doc.InsertLayer(parent, doc.ChildrenOf(parent).Count, group);
            foreach (var c in children) Restore(doc, group, c);
            return;
        }
        var raster = new RasterLayer(new LayerId(snap.Id), snap.Properties.Name);
        raster.Apply(snap.Properties);
        foreach (var cel in snap.Cels)
        {
            var grid = new SparseTileGrid();
            foreach (var (coord, tile) in cel.Tiles) grid.SetTile(coord, tile);
            raster.Track.AddCel(new RasterCel(new CelId(cel.Id), grid));
        }
        foreach (var (frame, celId) in snap.Keys) raster.Track.SetKey(frame, celId);
        layer = raster;
        doc.InsertLayer(parent, doc.ChildrenOf(parent).Count, layer);
    }

    private static LayerSnap CaptureLayer(Layer layer) => layer switch
    {
        RasterLayer r => new LayerSnap(r.Id.Value, "raster", r.Properties,
            r.Track.Library.Values.OrderBy(c => c.Id.Value).Select(CaptureCel).ToArray(),
            r.Track.Keys.ToArray(), null),
        GroupLayer g => new LayerSnap(g.Id.Value, "group", g.Properties, Array.Empty<CelSnap>(),
            Array.Empty<KeyValuePair<int, CelId?>>(), g.Children.Select(CaptureLayer).ToArray()),
        _ => throw new NotSupportedException($"Layer kind {layer.GetType().Name} can't be saved yet."),
    };

    private static CelSnap CaptureCel(RasterCel cel) =>
        new(cel.Id.Value, cel.Grid.Coords.Select(c => (c, cel.Grid.GetTile(c)!.Freeze())).ToArray());
}
