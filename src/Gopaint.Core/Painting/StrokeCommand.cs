using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.Core.Painting;

/// <summary>
/// A finished stroke on one raster cel, stored as before/after tile references. Tiles are frozen and
/// shared copy-on-write, so the command holds no pixel copies beyond the new "after" tiles.
/// </summary>
public sealed class StrokeCommand : ICommand
{
    private readonly Document _document;
    private readonly RasterLayer _layer;
    private readonly RasterCel _cel;
    private readonly (TileCoord Coord, Tile? Before, Tile? After)[] _changes;
    private readonly TileCoord[] _coords;

    private StrokeCommand(Document document, RasterLayer layer, RasterCel cel, string name,
        (TileCoord, Tile?, Tile?)[] changes)
    {
        _document = document;
        _layer = layer;
        _cel = cel;
        Name = name;
        _changes = changes;
        _coords = Array.ConvertAll(changes, c => c.Item1);
        long bytes = 0;
        foreach (var c in changes) if (c.Item3 is not null) bytes += Tile.PixelCount * sizeof(uint);
        MemoryBytes = bytes;
    }

    public string Name { get; }
    public long MemoryBytes { get; }
    public IReadOnlyList<TileCoord> Tiles => _coords;
    public RasterLayer Layer => _layer;
    public RasterCel Cel => _cel;

    /// <summary>
    /// Builds the command from a stroke buffer without touching the document; returns null if the stroke
    /// changes nothing. Execute it through <see cref="CommandHistory"/>.
    /// </summary>
    public static StrokeCommand? Create(Document document, RasterLayer layer, RasterCel cel, StrokeBuffer buffer,
        uint straightColor, StrokeMode mode, string? name = null)
    {
        // Snapshot (freeze) the "before" tiles on this thread, then merge tiles in parallel — each tile is
        // independent and only read from shared state.
        var coords = buffer.Tiles.ToArray();
        var befores = Array.ConvertAll(coords, cel.Grid.CaptureTile);
        var results = new (TileCoord, Tile?, Tile?)?[coords.Length];
        bool alphaLock = layer.AlphaLock;
        Parallel.For(0, coords.Length, i =>
        {
            var before = befores[i];
            var after = new Tile();
            StrokeMerge.Apply(before is null ? default : before.Pixels, buffer.GetMask(coords[i]), straightColor,
                mode, alphaLock, after.WritablePixels);

            if (before is not null && before.Pixels.SequenceEqual(after.Pixels)) return;
            Tile? afterOrNull = after.IsFullyTransparent() ? null : after.Freeze();
            if (before is null && afterOrNull is null) return;
            results[i] = (coords[i], before, afterOrNull);
        });

        var changes = new List<(TileCoord, Tile?, Tile?)>(coords.Length);
        foreach (var r in results) if (r is { } change) changes.Add(change);
        if (changes.Count == 0) return null;
        name ??= mode == StrokeMode.Erase ? "Erase" : "Brush stroke";
        return new StrokeCommand(document, layer, cel, name, changes.ToArray());
    }

    public void Do()
    {
        foreach (var (coord, _, after) in _changes) _cel.Grid.SetTile(coord, after);
        _document.RaiseTilesChanged(_layer, _cel, _coords);
    }

    public void Undo()
    {
        foreach (var (coord, before, _) in _changes) _cel.Grid.SetTile(coord, before);
        _document.RaiseTilesChanged(_layer, _cel, _coords);
    }
}
