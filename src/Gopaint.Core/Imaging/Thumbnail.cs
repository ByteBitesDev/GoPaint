using System.Runtime.CompilerServices;

namespace Gopaint.Core.Imaging;

/// <summary>Small previews of a grid (layer thumbnails): box-filtered, so thin lines fade instead of vanishing.</summary>
public static class Thumbnail
{
    /// <summary>
    /// The visible picture of <paramref name="frame"/> fitted into <paramref name="maxW"/> × <paramref name="maxH"/>
    /// (premultiplied RGBA, row-major; size from <see cref="FitSize"/>).
    /// </summary>
    public static (uint[] Pixels, int W, int H) RenderFrame(Model.Document doc, int frame, int maxW, int maxH)
    {
        var coords = doc.CanvasTiles.ToArray();
        var tiles = new Tile?[coords.Length];
        Parallel.For(0, coords.Length, i =>
        {
            var t = new Tile();
            Model.FrameCompositor.CompositeTile(doc, frame, coords[i], t.WritablePixels);
            if (!t.IsFullyTransparent()) tiles[i] = t;
        });
        var grid = new SparseTileGrid();
        for (int i = 0; i < coords.Length; i++) if (tiles[i] is { } t) grid.SetTile(coords[i], t);
        var (w, h) = FitSize(doc.Width, doc.Height, maxW, maxH);
        return (Render(grid, doc.Width, doc.Height, w, h), w, h);
    }

    /// <summary>Fits a <paramref name="docW"/> × <paramref name="docH"/> canvas into <paramref name="maxW"/> × <paramref name="maxH"/>, keeping its aspect.</summary>
    public static (int W, int H) FitSize(int docW, int docH, int maxW, int maxH)
    {
        double scale = Math.Min((double)maxW / docW, (double)maxH / docH);
        return (Math.Max(1, (int)Math.Round(docW * scale)), Math.Max(1, (int)Math.Round(docH * scale)));
    }

    /// <summary>
    /// Renders the canvas area (0,0)–(<paramref name="docW"/>, <paramref name="docH"/>) of <paramref name="grid"/>
    /// at <paramref name="w"/> × <paramref name="h"/>. Each output pixel is the average of the canvas pixels it
    /// covers (missing tiles count as transparent). Returns <b>premultiplied</b> RGBA, row-major.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static uint[] Render(SparseTileGrid? grid, int docW, int docH, int w, int h)
    {
        var result = new uint[w * h];
        if (grid is null || grid.TileCount == 0) return result;

        // Which output column/row each canvas column/row falls into, and how many canvas pixels each bucket has.
        var colOf = new int[docW];
        var rowOf = new int[docH];
        var colCount = new int[w];
        var rowCount = new int[h];
        for (int x = 0; x < docW; x++) colCount[colOf[x] = (int)((long)x * w / docW)]++;
        for (int y = 0; y < docH; y++) rowCount[rowOf[y] = (int)((long)y * h / docH)]++;

        var sums = new long[w * h * 4];
        var bounds = new PixelRect(0, 0, docW, docH);
        foreach (var coord in grid.Coords)
        {
            var tile = grid.GetTile(coord);
            if (tile is null) continue;
            var rect = coord.PixelBounds.Intersect(bounds);
            var px = tile.Pixels;
            for (int y = rect.Y; y < rect.Bottom; y++)
            {
                int rowBase = rowOf[y] * w;
                int src = (y - coord.Y * Tile.Size) * Tile.Size - coord.X * Tile.Size;
                for (int x = rect.X; x < rect.Right; x++)
                {
                    uint p = px[src + x];
                    if (p == 0) continue;
                    int o = (rowBase + colOf[x]) * 4;
                    sums[o] += p & 0xFF;
                    sums[o + 1] += (p >> 8) & 0xFF;
                    sums[o + 2] += (p >> 16) & 0xFF;
                    sums[o + 3] += p >> 24;
                }
            }
        }

        for (int by = 0; by < h; by++)
            for (int bx = 0; bx < w; bx++)
            {
                long area = (long)colCount[bx] * rowCount[by];
                if (area == 0) continue;
                int i = by * w + bx, o = i * 4;
                result[i] = (uint)((sums[o] + area / 2) / area)
                    | (uint)((sums[o + 1] + area / 2) / area) << 8
                    | (uint)((sums[o + 2] + area / 2) / area) << 16
                    | (uint)((sums[o + 3] + area / 2) / area) << 24;
            }
        return result;
    }
}
