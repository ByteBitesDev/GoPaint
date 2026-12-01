using Gopaint.Core.Imaging;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Model;

/// <summary>Resolves which cels are exposed at a frame and composites them. Shared by the view and export.</summary>
public static class FrameCompositor
{
    /// <summary>
    /// Composites every visible layer's exposed cel at <paramref name="frame"/> for one tile into
    /// <paramref name="dst"/> (premultiplied, overwritten), honouring opacity, blend modes and clipping.
    /// Pixels outside the canvas are left transparent.
    /// When <paramref name="preview"/> is given, its stroke is merged into its cel exactly as committing would.
    /// </summary>
    public static void CompositeTile(Document doc, int frame, TileCoord coord, Span<uint> dst, StrokePreview? preview = null)
    {
        var scratch = t_scratch ??= new Scratch();
        var stack = FrameStack.Resolve(doc, frame);
        var inputs = scratch.Inputs.Length >= stack.Length
            ? scratch.Inputs
            : scratch.Inputs = new CompositeLayer[Math.Max(16, stack.Length)];
        for (int i = 0; i < stack.Length; i++)
        {
            var entry = stack[i];
            inputs[i] = entry.At(coord);
            if (preview is null || entry.Grid is null || !ReferenceEquals(entry.Grid, preview.Cel.Grid)) continue;

            var mask = preview.Buffer.GetMask(coord);
            if (mask.IsEmpty) continue;
            var tile = entry.Grid.GetTile(coord);
            StrokeMerge.Apply(tile is null ? default : tile.Pixels, mask, preview.StraightColor,
                preview.Mode, entry.Layer.AlphaLock, scratch.Merged);
            inputs[i] = inputs[i] with { Pixels = scratch.Merged };
        }

        Compositor.CompositeTile(inputs.AsSpan(0, stack.Length), dst);
        Array.Clear(inputs, 0, stack.Length); // don't keep tiles alive from the thread-static buffer
        ClearOutsideCanvas(doc, coord, dst);
    }

    /// <summary>
    /// The visible (composited, premultiplied) pixel at (<paramref name="x"/>, <paramref name="y"/>) of
    /// <paramref name="frame"/> — what the eyedropper picks. 0 outside the canvas.
    /// </summary>
    public static uint SamplePixel(Document doc, int frame, int x, int y)
    {
        if (!doc.Bounds.Contains(x, y)) return 0;
        var scratch = t_scratch ??= new Scratch();
        var coord = TileCoord.FromPixel(x, y);
        CompositeTile(doc, frame, coord, scratch.Sample);
        return scratch.Sample[(y - coord.Y * Tile.Size) * Tile.Size + (x - coord.X * Tile.Size)];
    }

    private sealed class Scratch
    {
        public readonly uint[] Sample = new uint[Tile.PixelCount];
        public CompositeLayer[] Inputs = new CompositeLayer[16];
        public readonly uint[] Merged = new uint[Tile.PixelCount];
    }

    // Per thread so tiles can be composited in parallel.
    [ThreadStatic] private static Scratch? t_scratch;

    private static void ClearOutsideCanvas(Document doc, TileCoord coord, Span<uint> dst)
    {
        var tileRect = coord.PixelBounds;
        var inside = tileRect.Intersect(doc.Bounds);
        if (inside == tileRect) return;
        for (int y = 0; y < Tile.Size; y++)
        {
            int py = tileRect.Y + y;
            var row = dst.Slice(y * Tile.Size, Tile.Size);
            if (py < inside.Y || py >= inside.Bottom || inside.IsEmpty) { row.Clear(); continue; }
            int left = inside.X - tileRect.X, right = inside.Right - tileRect.X;
            row[..left].Clear();
            row[right..].Clear();
        }
    }
}
