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

    /// <summary>Tight bounds of the non-transparent pixels (empty if none). Scans every tile: O(pixels).</summary>
    public PixelRect ContentBounds()
    {
        var r = default(PixelRect);
        foreach (var (c, t) in _tiles)
        {
            var px = t.Pixels;
            int minX = Tile.Size, minY = Tile.Size, maxX = -1, maxY = -1;
            for (int y = 0; y < Tile.Size; y++)
            {
                var row = px.Slice(y * Tile.Size, Tile.Size);
                int first = row.IndexOfAnyExcept(0u);
                if (first < 0) continue;
                int last = row.LastIndexOfAnyExcept(0u);
                if (minY == Tile.Size) minY = y;
                maxY = y;
                if (first < minX) minX = first;
                if (last > maxX) maxX = last;
            }
            if (maxY < 0) continue;
            r = r.Union(PixelRect.FromEdges(c.X * Tile.Size + minX, c.Y * Tile.Size + minY, c.X * Tile.Size + maxX + 1, c.Y * Tile.Size + maxY + 1));
        }
        return r;
    }

    /// <summary>Every tile, frozen, by coordinate (an undo snapshot of the whole grid).</summary>
    internal Dictionary<TileCoord, Tile> CaptureAll()
    {
        var all = new Dictionary<TileCoord, Tile>(_tiles.Count);
        foreach (var (c, t) in _tiles) all[c] = t.Freeze();
        return all;
    }

    /// <summary>Replaces the whole tile set (tiles are frozen), keeping this grid object.</summary>
    internal void ReplaceAll(IReadOnlyDictionary<TileCoord, Tile> tiles)
    {
        _tiles.Clear();
        foreach (var (c, t) in tiles) _tiles[c] = t.Freeze();
    }

    /// <summary>
    /// The tiles of this grid moved by (<paramref name="dx"/>, <paramref name="dy"/>) whole pixels and cut to
    /// <paramref name="clip"/> (pixels outside it are dropped). Tiles that stay whole on a tile boundary are shared;
    /// <paramref name="newBytes"/> counts the ones that had to be copied.
    /// </summary>
    internal Dictionary<TileCoord, Tile> Shifted(int dx, int dy, PixelRect clip, out long newBytes)
    {
        newBytes = 0;
        var result = new Dictionary<TileCoord, Tile>();
        if (_tiles.Count == 0 || clip.IsEmpty) return result;
        var moved = TileBounds;
        var target = new PixelRect(moved.X + dx, moved.Y + dy, moved.Width, moved.Height).Intersect(clip);
        bool aligned = dx % Tile.Size == 0 && dy % Tile.Size == 0;
        foreach (var coord in target.CoveredTiles())
        {
            var bounds = coord.PixelBounds;
            var region = bounds.Intersect(clip);
            if (aligned && region == bounds)
            {
                if (_tiles.TryGetValue(new TileCoord(coord.X - dx / Tile.Size, coord.Y - dy / Tile.Size), out var same))
                    result[coord] = same.Freeze();
                continue;
            }
            Tile? tile = null;
            for (int y = region.Y; y < region.Bottom; y++)
            {
                int sy = y - dy;
                int x = region.X;
                while (x < region.Right)
                {
                    int sx = x - dx;
                    var sc = TileCoord.FromPixel(sx, sy);
                    int run = Math.Min(region.Right - x, (sc.X + 1) * Tile.Size - sx);
                    if (_tiles.TryGetValue(sc, out var st))
                    {
                        var from = st.Pixels.Slice((sy - sc.Y * Tile.Size) * Tile.Size + (sx - sc.X * Tile.Size), run);
                        if (from.IndexOfAnyExcept(0u) >= 0)
                        {
                            tile ??= new Tile();
                            from.CopyTo(tile.WritablePixels.Slice((y - bounds.Y) * Tile.Size + (x - bounds.X), run));
                        }
                    }
                    x += run;
                }
            }
            if (tile is null) continue;
            result[coord] = tile.Freeze();
            newBytes += Tile.PixelCount * 4L;
        }
        return result;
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
