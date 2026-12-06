using System.Runtime.CompilerServices;

namespace Gopaint.Core.Imaging;

/// <summary>How <see cref="GridTransform"/> samples the source when pixels don't land on pixels.</summary>
public enum TransformFilter
{
    /// <summary>Smooth: bilinear, supersampled when shrinking.</summary>
    Bilinear,
    /// <summary>Hard pixels (pixel art): the nearest source pixel.</summary>
    Nearest,
}

/// <summary>
/// Resamples a whole <see cref="SparseTileGrid"/> through a <see cref="Projective"/> map into a new grid of frozen tiles.
/// Works backwards: every destination pixel centre is mapped through the inverse and sampled in premultiplied space
/// (transparent outside the source), so edges antialias without fringes. A map that moves whole pixels
/// (<see cref="Projective.IsPixelExact"/>: integer moves, mirrors, quarter turns) copies pixels exactly whatever the
/// filter. Destination tiles are done in parallel; tiles the source can't reach are skipped, empty results dropped.
/// </summary>
public static class GridTransform
{
    /// <summary>
    /// <paramref name="src"/> mapped through <paramref name="map"/>, limited to <paramref name="limit"/> (destination
    /// pixels; keeps a huge enlargement from allocating without bound). <paramref name="newBytes"/> grows by the
    /// pixel memory of tiles that aren't shared with the source.
    /// </summary>
    public static SparseTileGrid Apply(SparseTileGrid src, Projective map, TransformFilter filter, PixelRect limit, out long newBytes)
    {
        newBytes = 0;
        var result = new SparseTileGrid();
        var content = src.ContentBounds();
        if (content.IsEmpty || !map.TryInverse(out var inverse)) return result;

        var tiles = src.Coords.ToDictionary(c => c, c => src.GetTile(c)!.Freeze());

        // Whole-tile moves share the source tiles.
        var n = map.Normalized();
        if (n.IsAffine && n.M00 == 1 && n.M11 == 1 && n.M01 == 0 && n.M10 == 0
            && n.M02 % Tile.Size == 0 && n.M12 % Tile.Size == 0)
        {
            int tdx = (int)n.M02 / Tile.Size, tdy = (int)n.M12 / Tile.Size;
            foreach (var (c, t) in tiles)
            {
                var moved = new TileCoord(c.X + tdx, c.Y + tdy);
                if (moved.PixelBounds.Intersect(limit) == moved.PixelBounds) result.SetTile(moved, t);
                else if (!moved.PixelBounds.Intersect(limit).IsEmpty)
                {
                    var copy = t.Clone();
                    ClearOutside(copy.WritablePixels, moved, limit);
                    if (!copy.IsFullyTransparent()) { result.SetTile(moved, copy); newBytes += Tile.PixelCount * 4L; }
                }
            }
            return result;
        }

        var bounds = MappedBounds(map, content).Intersect(limit);
        if (bounds.IsEmpty) return result;
        var coords = bounds.CoveredTiles().ToArray();
        var made = new Tile?[coords.Length];
        bool exact = map.IsPixelExact;
        var mode = exact || filter == TransformFilter.Nearest ? TransformFilter.Nearest : TransformFilter.Bilinear;

        Parallel.For(0, coords.Length, () => new uint[Tile.PixelCount], (i, _, buffer) =>
        {
            var coord = coords[i];
            var area = coord.PixelBounds.Intersect(bounds);
            if (!Reaches(inverse, area, tiles)) return buffer;
            Array.Clear(buffer);
            bool any = mode == TransformFilter.Nearest
                ? SampleNearest(inverse, coord, area, tiles, buffer)
                : SampleBilinear(inverse, coord, area, tiles, buffer, Supersampling(inverse, area));
            if (any)
            {
                made[i] = Tile.FromPixels(buffer);
                buffer = new uint[Tile.PixelCount];
            }
            return buffer;
        }, _ => { });

        for (int i = 0; i < coords.Length; i++)
            if (made[i] is { } t) { result.SetTile(coords[i], t); newBytes += Tile.PixelCount * 4L; }
        return result;
    }

    /// <summary>Pixel bounds of <paramref name="rect"/> mapped through <paramref name="map"/> (rounded outwards).</summary>
    public static PixelRect MappedBounds(Projective map, PixelRect rect)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (x, y) in Corners(rect))
        {
            if (map.W(x, y) <= 0) return default; // crosses the horizon: not a drawable picture
            var (px, py) = map.Apply(x, y);
            minX = Math.Min(minX, px); minY = Math.Min(minY, py);
            maxX = Math.Max(maxX, px); maxY = Math.Max(maxY, py);
        }
        const double Big = 1 << 24;
        if (minX < -Big || minY < -Big || maxX > Big || maxY > Big) return default;
        return PixelRect.FromEdges((int)Math.Floor(minX), (int)Math.Floor(minY), (int)Math.Ceiling(maxX), (int)Math.Ceiling(maxY));
    }

    private static (double X, double Y)[] Corners(PixelRect r) =>
        new (double, double)[] { (r.X, r.Y), (r.Right, r.Y), (r.Right, r.Bottom), (r.X, r.Bottom) };

    /// <summary>Whether any source tile lies under destination <paramref name="area"/> (bounding box of its inverse image).</summary>
    private static bool Reaches(Projective inverse, PixelRect area, Dictionary<TileCoord, Tile> tiles)
    {
        var back = MappedBounds(inverse, area);
        if (back.IsEmpty) return true; // can't tell: sample it
        var grown = PixelRect.FromEdges(back.X - 1, back.Y - 1, back.Right + 1, back.Bottom + 1);
        var min = TileCoord.FromPixel(grown.X, grown.Y);
        var max = TileCoord.FromPixel(grown.Right - 1, grown.Bottom - 1);
        if ((long)(max.X - min.X + 1) * (max.Y - min.Y + 1) > tiles.Count)
        {
            foreach (var c in tiles.Keys)
                if (c.X >= min.X && c.X <= max.X && c.Y >= min.Y && c.Y <= max.Y) return true;
            return false;
        }
        foreach (var c in grown.CoveredTiles())
            if (tiles.ContainsKey(c)) return true;
        return false;
    }

    /// <summary>Samples per axis when shrinking (1 = plain bilinear), from the map's area scale over the tile.</summary>
    private static int Supersampling(Projective inv, PixelRect area)
    {
        double cx = area.X + area.Width / 2.0, cy = area.Y + area.Height / 2.0;
        var (x0, y0) = inv.Apply(cx, cy);
        var (x1, y1) = inv.Apply(cx + 1, cy);
        var (x2, y2) = inv.Apply(cx, cy + 1);
        double stretch = Math.Max(Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0)),
            Math.Sqrt((x2 - x0) * (x2 - x0) + (y2 - y0) * (y2 - y0)));
        return stretch <= 1.25 ? 1 : Math.Min(4, (int)Math.Ceiling(stretch));
    }

    /// <summary>Source pixel lookups with a one-tile cache (most neighbours share a tile).</summary>
    private struct Source
    {
        private readonly Dictionary<TileCoord, Tile> _tiles;
        private int _tx, _ty;
        private uint[]? _px;
        private bool _valid;

        public Source(Dictionary<TileCoord, Tile> tiles) { _tiles = tiles; _tx = _ty = 0; _px = null; _valid = false; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Get(int x, int y)
        {
            int tx = x >> 8, ty = y >> 8; // Tile.Size = 256; arithmetic shift floors negatives
            if (!_valid || tx != _tx || ty != _ty)
            {
                _tx = tx; _ty = ty; _valid = true;
                _px = _tiles.TryGetValue(new TileCoord(tx, ty), out var t) ? Pixels(t) : null;
            }
            return _px is null ? 0u : _px[((y & 255) << 8) | (x & 255)];
        }

        private static uint[] Pixels(Tile t) => t.RawPixels;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool SampleNearest(Projective inv, TileCoord coord, PixelRect area, Dictionary<TileCoord, Tile> tiles, uint[] dst)
    {
        var src = new Source(tiles);
        bool any = false;
        int ox = coord.X * Tile.Size, oy = coord.Y * Tile.Size;
        for (int y = area.Y; y < area.Bottom; y++)
        {
            int row = (y - oy) * Tile.Size - ox;
            double py = y + 0.5;
            for (int x = area.X; x < area.Right; x++)
            {
                double px = x + 0.5;
                double w = inv.M20 * px + inv.M21 * py + inv.M22;
                double sx = (inv.M00 * px + inv.M01 * py + inv.M02) / w, sy = (inv.M10 * px + inv.M11 * py + inv.M12) / w;
                // Centres of exact maps land on .5: the 1e-7 nudge keeps rounding error from flipping the floor.
                uint p = src.Get((int)Math.Floor(sx + 1e-7), (int)Math.Floor(sy + 1e-7));
                if (p != 0) { dst[row + x] = p; any = true; }
            }
        }
        return any;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool SampleBilinear(Projective inv, TileCoord coord, PixelRect area, Dictionary<TileCoord, Tile> tiles, uint[] dst, int ss)
    {
        var src = new Source(tiles);
        bool any = false;
        int ox = coord.X * Tile.Size, oy = coord.Y * Tile.Size;
        int samples = ss * ss;
        for (int y = area.Y; y < area.Bottom; y++)
        {
            int row = (y - oy) * Tile.Size - ox;
            for (int x = area.X; x < area.Right; x++)
            {
                uint r = 0, g = 0, b = 0, a = 0;
                for (int j = 0; j < ss; j++)
                {
                    double py = y + (j + 0.5) / ss;
                    for (int i = 0; i < ss; i++)
                    {
                        double px = x + (i + 0.5) / ss;
                        double w = inv.M20 * px + inv.M21 * py + inv.M22;
                        double sx = (inv.M00 * px + inv.M01 * py + inv.M02) / w - 0.5;
                        double sy = (inv.M10 * px + inv.M11 * py + inv.M12) / w - 0.5;
                        double fx = Math.Floor(sx), fy = Math.Floor(sy);
                        int x0 = (int)fx, y0 = (int)fy;
                        uint wx = (uint)Math.Clamp((int)Math.Round((sx - fx) * 256), 0, 256);
                        uint wy = (uint)Math.Clamp((int)Math.Round((sy - fy) * 256), 0, 256);
                        uint p00 = src.Get(x0, y0), p10 = src.Get(x0 + 1, y0), p01 = src.Get(x0, y0 + 1), p11 = src.Get(x0 + 1, y0 + 1);
                        if ((p00 | p10 | p01 | p11) == 0) continue;
                        uint w00 = (256 - wx) * (256 - wy), w10 = wx * (256 - wy), w01 = (256 - wx) * wy, w11 = wx * wy; // sum 65536
                        r += Ch(p00, 0) * w00 + Ch(p10, 0) * w10 + Ch(p01, 0) * w01 + Ch(p11, 0) * w11;
                        g += Ch(p00, 8) * w00 + Ch(p10, 8) * w10 + Ch(p01, 8) * w01 + Ch(p11, 8) * w11;
                        b += Ch(p00, 16) * w00 + Ch(p10, 16) * w10 + Ch(p01, 16) * w01 + Ch(p11, 16) * w11;
                        a += Ch(p00, 24) * w00 + Ch(p10, 24) * w10 + Ch(p01, 24) * w01 + Ch(p11, 24) * w11;
                    }
                }
                if (a == 0) continue;
                // Sums are ≤ 255·65536·16 < 2³²; divide by 65536·samples with rounding.
                uint div = 65536u * (uint)samples;
                uint ra = (uint)(((ulong)a + div / 2) / div);
                if (ra == 0) continue;
                uint rr = Math.Min(ra, (uint)(((ulong)r + div / 2) / div));
                uint rg = Math.Min(ra, (uint)(((ulong)g + div / 2) / div));
                uint rb = Math.Min(ra, (uint)(((ulong)b + div / 2) / div));
                dst[row + x] = rr | rg << 8 | rb << 16 | ra << 24;
                any = true;
            }
        }
        return any;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Ch(uint p, int shift) => (p >> shift) & 0xFF;

    private static void ClearOutside(Span<uint> px, TileCoord coord, PixelRect keep)
    {
        var tile = coord.PixelBounds;
        for (int y = 0; y < Tile.Size; y++)
            for (int x = 0; x < Tile.Size; x++)
                if (!keep.Contains(tile.X + x, tile.Y + y)) px[y * Tile.Size + x] = 0;
    }
}
