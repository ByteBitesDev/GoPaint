namespace Gopaint.Core.Imaging;

/// <summary>
/// Unbounded sparse grid of <see cref="Tile"/>s. Absent tiles are fully transparent.
/// Tiles are shared copy-on-write: <see cref="Clone"/> and <see cref="CaptureTile"/> freeze tiles, and
/// <see cref="GetTileForWrite"/> clones frozen ones before handing them out.
/// </summary>
public sealed class SparseTileGrid
{
    private readonly Dictionary<TileCoord, Tile> _tiles = new();

    public int TileCount => _tiles.Count;

    public IEnumerable<TileCoord> Coords => _tiles.Keys;

    /// <summary>Union of the pixel bounds of all present tiles (empty if none).</summary>
    public PixelRect TileBounds
    {
        get
        {
            var r = default(PixelRect);
            foreach (var c in _tiles.Keys) r = r.Union(c.PixelBounds);
            return r;
        }
    }

    public Tile? GetTile(TileCoord coord) => _tiles.GetValueOrDefault(coord);

    /// <summary>Pixel at absolute coordinates (premultiplied; 0 where no tile exists).</summary>
    public uint GetPixel(int x, int y)
    {
        var c = TileCoord.FromPixel(x, y);
        return _tiles.TryGetValue(c, out var t) ? t[x - c.X * Tile.Size, y - c.Y * Tile.Size] : 0u;
    }

    /// <summary>
    /// Returns a tile that may be written to, creating it if absent and cloning it if frozen.
    /// </summary>
    internal Tile GetTileForWrite(TileCoord coord)
    {
        if (_tiles.TryGetValue(coord, out var t))
        {
            if (!t.IsFrozen) return t;
            t = t.Clone();
        }
        else
        {
            t = new Tile();
        }
        _tiles[coord] = t;
        return t;
    }

    /// <summary>
    /// Freezes and returns the current tile at <paramref name="coord"/> (null if absent) so it can be held
    /// as an undo snapshot; later writes will copy instead of mutating it.
    /// </summary>
    internal Tile? CaptureTile(TileCoord coord)
    {
        if (!_tiles.TryGetValue(coord, out var t)) return null;
        return t.Freeze();
    }

    /// <summary>Replaces (or removes, when null) the tile at <paramref name="coord"/>. The tile is frozen.</summary>
    internal void SetTile(TileCoord coord, Tile? tile)
    {
        if (tile is null) _tiles.Remove(coord);
        else _tiles[coord] = tile.Freeze();
    }

    /// <summary>Drops tiles whose pixels are all transparent.</summary>
    internal void Prune()
    {
        List<TileCoord>? empty = null;
        foreach (var (c, t) in _tiles)
            if (t.IsFullyTransparent()) (empty ??= new()).Add(c);
        if (empty is null) return;
        foreach (var c in empty) _tiles.Remove(c);
    }

    /// <summary>Cheap copy: shares every tile (freezing them) instead of copying pixels.</summary>
    public SparseTileGrid Clone()
    {
        var copy = new SparseTileGrid();
        foreach (var (c, t) in _tiles) copy._tiles[c] = t.Freeze();
        return copy;
    }

    /// <summary>
    /// Writes straight-alpha RGBA pixels (row-major, <paramref name="width"/> wide) at the given offset,
    /// premultiplying them. Fully transparent source regions do not allocate tiles.
    /// </summary>
    internal void WriteStraightPixels(int originX, int originY, int width, int height, ReadOnlySpan<uint> straight)
    {
        if (straight.Length < width * height) throw new ArgumentException("Pixel buffer too small.", nameof(straight));
        var area = new PixelRect(originX, originY, width, height);
        foreach (var coord in area.CoveredTiles())
        {
            var region = area.Intersect(coord.PixelBounds);
            Tile? tile = null;
            for (int y = region.Y; y < region.Bottom; y++)
            {
                int srcRow = (y - originY) * width;
                for (int x = region.X; x < region.Right; x++)
                {
                    uint p = Rgba.Premultiply(straight[srcRow + x - originX]);
                    if (p == 0 && tile is null) continue;
                    tile ??= GetTileForWrite(coord);
                    tile.WritablePixels[(y - coord.Y * Tile.Size) * Tile.Size + (x - coord.X * Tile.Size)] = p;
                }
            }
        }
    }
}
