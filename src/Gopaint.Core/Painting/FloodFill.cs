using System.Runtime.CompilerServices;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.Core.Painting;

/// <summary>Which pixels decide where a fill stops.</summary>
public enum FillSource
{
    /// <summary>Everything visible at the frame (colour under separate line art).</summary>
    Picture,
    /// <summary>Only the active layer's drawing.</summary>
    ActiveLayer,
}

/// <summary>Fill bucket options. Immutable; tools swap whole instances.</summary>
public sealed record FillSettings
{
    public FillSource Source { get; init; } = FillSource.Picture;
    /// <summary>0..1: how far (largest per-channel difference) a pixel may be from the clicked one and still fill.</summary>
    public float Tolerance { get; init; } = 0.1f;
    /// <summary>Pixels the fill grows past its region into the borders (under antialiased line edges).</summary>
    public int Expand { get; init; } = 1;
    /// <summary>Gaps in the borders up to about this many pixels wide count as closed (0 = off).</summary>
    public int CloseGaps { get; init; }

    public const int MaxExpand = 4;
    public const int MaxCloseGaps = 20;

    /// <summary>Dilation radius that closes gaps of <see cref="CloseGaps"/> pixels (a gap closes when both sides grow halfway).</summary>
    public int CloseGapRadius => (Math.Clamp(CloseGaps, 0, MaxCloseGaps) + 1) / 2;
}

/// <summary>
/// Flood fill as a coverage mask. The mask goes into a <see cref="StrokeBuffer"/> and commits as an ordinary
/// <see cref="StrokeCommand"/>, so alpha lock, undo and the new-drawing-on-a-blank-frame merge all apply.
/// <para>
/// Algorithm, on a full-canvas byte mask:
/// <list type="number">
/// <item><b>fillable</b> = pixels within the tolerance of the clicked pixel (premultiplied, per channel).</item>
/// <item>Close gaps (radius r): pixels within r of a border are set aside, the fill floods the rest from the seed,
/// then grows back by r through fillable pixels only — so it reaches the borders again but crosses a gap no
/// wider than 2r by at most about r. Clicking a spot that is itself within r of a border falls back to a plain fill.</item>
/// <item>Expand (e): the region grows e pixels into border pixels only (never into other fillable areas), covering
/// the soft edge of antialiased lines. With gap closing it may also grow into the pixels set aside near borders:
/// growing back leaves sharp inner corners unfilled, and this fills them, at the cost of crossing a closed gap by
/// at most e more pixels.</item>
/// </list>
/// Growth steps alternate 4- and 8-neighbourhoods, an octagonal approximation of a round brush.
/// </para>
/// </summary>
public static class FloodFill
{
    /// <summary>
    /// Builds the fill of the region at (<paramref name="x"/>, <paramref name="y"/>) into <paramref name="layer"/>'s
    /// drawing at <paramref name="frame"/> (which must exist), or null when the click is off-canvas or changes nothing.
    /// </summary>
    public static StrokeCommand? Create(Document doc, RasterLayer layer, int frame, int x, int y, uint straightColor,
        FillSettings settings)
    {
        if (!doc.Bounds.Contains(x, y)) return null;
        var cel = layer.Track.CelAt(frame)
            ?? throw new InvalidOperationException($"Layer '{layer.Name}' has no drawing at frame {frame}.");
        var reference = Reference(doc, frame, settings.Source == FillSource.ActiveLayer ? cel.Grid : null);
        var mask = ComputeMask(reference, doc.Width, doc.Height, x, y,
            (int)MathF.Round(Math.Clamp(settings.Tolerance, 0f, 1f) * 255f),
            settings.CloseGapRadius,
            Math.Clamp(settings.Expand, 0, FillSettings.MaxExpand));

        var buffer = new StrokeBuffer(doc.Bounds);
        WriteMask(mask, doc.Width, doc.Height, buffer);
        if (buffer.IsEmpty) return null;
        return StrokeCommand.Create(doc, layer, cel, buffer, straightColor, StrokeMode.Paint, "Fill");
    }

    /// <summary>
    /// Premultiplied pixels the fill looks at: the composite of the frame, or (when <paramref name="layerGrid"/> is
    /// given) that grid alone. Row-major, Width × Height.
    /// </summary>
    public static uint[] Reference(Document doc, int frame, SparseTileGrid? layerGrid)
    {
        int w = doc.Width, h = doc.Height;
        var pixels = new uint[w * h];
        var coords = doc.CanvasTiles.ToArray();
        Parallel.For(0, coords.Length, () => new uint[Tile.PixelCount], (i, _, tile) =>
        {
            var coord = coords[i];
            ReadOnlySpan<uint> src;
            if (layerGrid is null)
            {
                FrameCompositor.CompositeTile(doc, frame, coord, tile, skipVideo: true); // borders from drawings, not footage
                src = tile;
            }
            else
            {
                var t = layerGrid.GetTile(coord);
                if (t is null) return tile; // transparent: already zero
                src = t.Pixels;
            }
            var rect = coord.PixelBounds.Intersect(doc.Bounds);
            for (int py = rect.Y; py < rect.Bottom; py++)
                src.Slice((py - coord.Y * Tile.Size) * Tile.Size + (rect.X - coord.X * Tile.Size), rect.Width)
                    .CopyTo(pixels.AsSpan(py * w + rect.X, rect.Width));
            return tile;
        }, _ => { });
        return pixels;
    }

    /// <summary>
    /// The fill region as a Width × Height mask (255 = fill, 0 = not). <paramref name="closeGaps"/> is the dilation
    /// radius (closes gaps up to about twice that); see the class remarks.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static byte[] ComputeMask(ReadOnlySpan<uint> reference, int w, int h, int seedX, int seedY, int tolerance255,
        int closeGaps, int expand)
    {
        int n = w * h, seed = seedY * w + seedX;
        uint s = reference[seed];
        var fillable = new byte[n];
        for (int i = 0; i < n; i++)
        {
            uint p = reference[i];
            if (p == s || (Math.Abs((int)(p & 0xFF) - (int)(s & 0xFF)) <= tolerance255
                && Math.Abs((int)((p >> 8) & 0xFF) - (int)((s >> 8) & 0xFF)) <= tolerance255
                && Math.Abs((int)((p >> 16) & 0xFF) - (int)((s >> 16) & 0xFF)) <= tolerance255
                && Math.Abs((int)(p >> 24) - (int)(s >> 24)) <= tolerance255))
                fillable[i] = 1;
        }

        var region = new byte[n];
        byte[]? nearBorder = null;
        if (closeGaps > 0)
        {
            // Borders dilated by the gap radius; the fill floods what's left, then grows back.
            nearBorder = new byte[n];
            for (int i = 0; i < n; i++) nearBorder[i] = (byte)(fillable[i] == 0 ? 1 : 0);
            Grow(nearBorder, w, h, closeGaps, allowed: null);
            var open = new byte[n];
            for (int i = 0; i < n; i++) open[i] = (byte)(fillable[i] != 0 && nearBorder[i] == 0 ? 1 : 0);
            if (open[seed] != 0)
            {
                ScanlineFill(open, region, w, h, seedX, seedY);
                Grow(region, w, h, closeGaps, allowed: fillable);
            }
        }
        if (region[seed] == 0) ScanlineFill(fillable, region, w, h, seedX, seedY); // no gap closing, or clicked near a border

        if (expand > 0)
        {
            var border = new byte[n];
            for (int i = 0; i < n; i++) border[i] = (byte)(fillable[i] == 0 || (nearBorder is not null && nearBorder[i] != 0) ? 1 : 0);
            Grow(region, w, h, expand, allowed: border);
        }
        for (int i = 0; i < n; i++) if (region[i] != 0) region[i] = 255;
        return region;
    }

    /// <summary>4-connected span fill of the pixels where <paramref name="inside"/> != 0, marking them in <paramref name="region"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ScanlineFill(byte[] inside, byte[] region, int w, int h, int sx, int sy)
    {
        var stack = new Stack<(int X, int Y)>();
        stack.Push((sx, sy));
        while (stack.Count > 0)
        {
            var (x, y) = stack.Pop();
            int row = y * w;
            if (inside[row + x] == 0 || region[row + x] != 0) continue;
            int left = x, right = x;
            while (left > 0 && inside[row + left - 1] != 0 && region[row + left - 1] == 0) left--;
            while (right < w - 1 && inside[row + right + 1] != 0 && region[row + right + 1] == 0) right++;
            for (int i = left; i <= right; i++) region[row + i] = 1;
            for (int dy = -1; dy <= 1; dy += 2)
            {
                int ny = y + dy;
                if (ny < 0 || ny >= h) continue;
                int nrow = ny * w;
                bool inSpan = false;
                for (int i = left; i <= right; i++)
                {
                    bool can = inside[nrow + i] != 0 && region[nrow + i] == 0;
                    if (can && !inSpan) stack.Push((i, ny));
                    inSpan = can;
                }
            }
        }
    }

    /// <summary>
    /// Grows the set (<paramref name="set"/> != 0) by <paramref name="steps"/> layers into pixels where
    /// <paramref name="allowed"/> != 0 (anywhere when null). Odd layers use 8 neighbours, even layers 4.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Grow(byte[] set, int w, int h, int steps, byte[]? allowed)
    {
        var frontier = new List<int>();
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int i = row + x;
                if (set[i] == 0) continue;
                if ((x > 0 && set[i - 1] == 0) || (x < w - 1 && set[i + 1] == 0) ||
                    (y > 0 && set[i - w] == 0) || (y < h - 1 && set[i + w] == 0))
                    frontier.Add(i);
            }
        }
        var next = new List<int>();
        for (int step = 1; step <= steps && frontier.Count > 0; step++)
        {
            bool diagonals = (step & 1) == 1;
            next.Clear();
            foreach (int i in frontier)
            {
                int x = i % w, y = i / w;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = y + dy;
                    if (ny < 0 || ny >= h) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if ((dx | dy) == 0 || (!diagonals && dx != 0 && dy != 0)) continue;
                        int nx = x + dx;
                        if (nx < 0 || nx >= w) continue;
                        int j = ny * w + nx;
                        if (set[j] != 0 || (allowed is not null && allowed[j] == 0)) continue;
                        set[j] = 1;
                        next.Add(j);
                    }
                }
            }
            (frontier, next) = (next, frontier);
        }
    }

    /// <summary>Copies the non-empty tiles of a canvas mask into <paramref name="buffer"/>.</summary>
    private static void WriteMask(byte[] mask, int w, int h, StrokeBuffer buffer)
    {
        foreach (var coord in new PixelRect(0, 0, w, h).CoveredTiles())
        {
            var rect = coord.PixelBounds.Intersect(new PixelRect(0, 0, w, h));
            bool any = false;
            for (int y = rect.Y; y < rect.Bottom && !any; y++)
                any = mask.AsSpan(y * w + rect.X, rect.Width).IndexOfAnyExcept((byte)0) >= 0;
            if (!any) continue;
            var local = new PixelRect(rect.X - coord.X * Tile.Size, rect.Y - coord.Y * Tile.Size, rect.Width, rect.Height);
            var tile = buffer.GetMaskForWrite(coord, local);
            for (int y = rect.Y; y < rect.Bottom; y++)
                mask.AsSpan(y * w + rect.X, rect.Width).CopyTo(tile.AsSpan((local.Y + y - rect.Y) * Tile.Size + local.X));
        }
    }
}
