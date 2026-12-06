using Gopaint.Core.History;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>
/// Moves / scales / rotates / mirrors / distorts the pixels of some cels through one <see cref="Projective"/> map
/// (Transform, Move and the Layer → Mirror / Rotate actions). All pixel work happens when the command is built; it
/// then swaps before/after tiles in place, like a stroke, so cels keep their identity (cycles that reuse a drawing stay
/// one drawing) and no keys change. Pixels may land outside the canvas and are kept there, so moving something off
/// and back is lossless. Alpha lock doesn't apply.
/// </summary>
public sealed class TransformCelsCommand : ICommand
{
    private sealed record Change(RasterLayer Layer, RasterCel Cel, (TileCoord Coord, Tile? Before, Tile? After)[] Tiles, TileCoord[] Coords);

    private readonly Document _doc;
    private readonly Change[] _changes;

    private TransformCelsCommand(Document doc, string name, Change[] changes, long bytes)
    {
        _doc = doc;
        Name = name;
        _changes = changes;
        MemoryBytes = bytes;
    }

    public string Name { get; }
    public long MemoryBytes { get; }

    /// <summary>The cels this command changes.</summary>
    public IEnumerable<RasterCel> Cels => _changes.Select(c => c.Cel);

    /// <summary>
    /// How far a transform may reach: the canvas grown by its own larger side in every direction. Keeps an extreme
    /// enlargement from allocating without bound while leaving room to move things off the canvas and back.
    /// </summary>
    public static PixelRect Limit(Document doc)
    {
        int m = Math.Max(doc.Width, doc.Height);
        return new PixelRect(-m, -m, doc.Width + 2 * m, doc.Height + 2 * m);
    }

    /// <summary>
    /// Builds the command without touching the document; null when nothing would change.
    /// <paramref name="results"/> may supply already-transformed grids (from a preview) for some cels.
    /// </summary>
    public static TransformCelsCommand? Create(Document doc, IReadOnlyList<(RasterLayer Layer, RasterCel Cel)> targets,
        Projective map, TransformFilter filter, string name, IReadOnlyDictionary<RasterCel, SparseTileGrid>? results = null)
    {
        if (map.IsIdentity || targets.Count == 0) return null;
        var limit = Limit(doc);
        var distinct = targets.DistinctBy<(RasterLayer Layer, RasterCel Cel), RasterCel>(t => t.Cel, ReferenceEqualityComparer.Instance).ToArray();
        var grids = new SparseTileGrid[distinct.Length];
        var bytes = new long[distinct.Length];
        Parallel.For(0, distinct.Length, i =>
        {
            var cel = distinct[i].Cel;
            if (results is not null && results.TryGetValue(cel, out var ready)) grids[i] = ready;
            else grids[i] = GridTransform.Apply(cel.Grid, map, filter, limit, out bytes[i]);
        });

        var changes = new List<Change>();
        long total = 0;
        for (int i = 0; i < distinct.Length; i++)
        {
            var (layer, cel) = distinct[i];
            var after = grids[i];
            var coords = new HashSet<TileCoord>(cel.Grid.Coords);
            coords.UnionWith(after.Coords);
            var tiles = new List<(TileCoord, Tile?, Tile?)>();
            foreach (var c in coords)
            {
                var before = cel.Grid.CaptureTile(c);
                var a = after.GetTile(c);
                if (ReferenceEquals(before, a)) continue;
                tiles.Add((c, before, a));
                if (a is not null && !ReferenceEquals(a, before)) total += Tile.PixelCount * 4L;
            }
            if (tiles.Count == 0) continue;
            changes.Add(new Change(layer, cel, tiles.ToArray(), tiles.Select(t => t.Item1).ToArray()));
        }
        return changes.Count == 0 ? null : new TransformCelsCommand(doc, name, changes.ToArray(), total);
    }

    public void Do()
    {
        foreach (var c in _changes)
        {
            foreach (var (coord, _, after) in c.Tiles) c.Cel.Grid.SetTile(coord, after);
            _doc.RaiseTilesChanged(c.Layer, c.Cel, c.Coords);
        }
    }

    public void Undo()
    {
        foreach (var c in _changes)
        {
            foreach (var (coord, before, _) in c.Tiles) c.Cel.Grid.SetTile(coord, before);
            _doc.RaiseTilesChanged(c.Layer, c.Cel, c.Coords);
        }
    }

    /// <summary>
    /// The cels a transform of <paramref name="layers"/> acts on: each raster layer's drawing shown at
    /// <paramref name="frame"/>, or every drawing in its library with <paramref name="allDrawings"/>. Groups contribute
    /// their raster members; video layers and empty frames contribute nothing. Each cel appears once.
    /// </summary>
    public static List<(RasterLayer Layer, RasterCel Cel)> Targets(Document doc, IEnumerable<Layer> layers, int frame, bool allDrawings)
    {
        var result = new List<(RasterLayer, RasterCel)>();
        var seen = new HashSet<RasterCel>(ReferenceEqualityComparer.Instance);
        var rasters = new List<RasterLayer>();
        foreach (var l in layers)
        {
            if (!doc.Contains(l)) continue;
            if (l is RasterLayer r) rasters.Add(r);
            else if (l is GroupLayer g) rasters.AddRange(g.Descendants.OfType<RasterLayer>());
        }
        foreach (var r in rasters.Distinct())
        {
            if (allDrawings)
            {
                foreach (var cel in r.Track.Library.Values.OrderBy(c => c.Id.Value))
                    if (seen.Add(cel)) result.Add((r, cel));
            }
            else if (r.Track.CelAt(frame) is { } cel && seen.Add(cel)) result.Add((r, cel));
        }
        return result;
    }

    /// <summary>Union of the targets' non-transparent pixels (empty when there are none).</summary>
    public static PixelRect Bounds(IEnumerable<(RasterLayer Layer, RasterCel Cel)> targets)
    {
        var r = default(PixelRect);
        foreach (var (_, cel) in targets) r = r.Union(cel.Grid.ContentBounds());
        return r;
    }
}
