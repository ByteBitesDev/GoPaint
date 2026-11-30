using System.Runtime.CompilerServices;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Painting;

/// <summary>
/// Combines a stroke's coverage mask with a cel tile. This single function is used for both the live preview
/// and the committed result, so what you see while drawing is exactly what gets committed.
/// </summary>
public static class StrokeMerge
{
    /// <param name="before">Existing premultiplied pixels, or empty for a missing (transparent) tile.</param>
    /// <param name="mask">Coverage 0..255 per pixel, or empty for "untouched".</param>
    /// <param name="straightColor">Brush colour (straight alpha; alpha ignored).</param>
    /// <param name="output">Receives the merged premultiplied pixels (may alias nothing else).</param>
    /// <remarks>
    /// Paint = source-over. Paint + alpha lock = source-atop (alpha unchanged).
    /// Erase = destination-out. Erase + alpha lock is a no-op, since alpha lock forbids alpha changes.
    /// </remarks>
    public static void Apply(ReadOnlySpan<uint> before, ReadOnlySpan<byte> mask, uint straightColor,
        StrokeMode mode, bool alphaLock, Span<uint> output) =>
        ApplyRegion(before, mask, straightColor, mode, alphaLock, output, Compositor.FullTile);

    /// <summary>Like <see cref="Apply"/> but only writes the tile-local rectangle <paramref name="local"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ApplyRegion(ReadOnlySpan<uint> before, ReadOnlySpan<byte> mask, uint straightColor,
        StrokeMode mode, bool alphaLock, Span<uint> output, PixelRect local)
    {
        local = local.Intersect(Compositor.FullTile);
        for (int y = local.Y; y < local.Bottom; y++)
        {
            var dst = output.Slice(y * Tile.Size + local.X, local.Width);
            if (before.IsEmpty) dst.Clear();
            else before.Slice(y * Tile.Size + local.X, local.Width).CopyTo(dst);
        }
        if (mask.IsEmpty) return;
        if (mode == StrokeMode.Erase && alphaLock) return;

        uint cr = Rgba.R(straightColor), cg = Rgba.G(straightColor), cb = Rgba.B(straightColor);
        for (int y = local.Y; y < local.Bottom; y++)
        {
            int rowStart = y * Tile.Size;
            for (int i = rowStart + local.X, end = rowStart + local.Right; i < end; i++)
            {
                uint m = mask[i];
                if (m == 0) continue;
                uint d = output[i];
                uint inv = 255 - m;

                if (mode == StrokeMode.Erase)
                {
                    output[i] = d == 0 ? 0 : Compositor.Scale(d, inv);
                    continue;
                }

                uint sr = Rgba.Div255(cr * m), sg = Rgba.Div255(cg * m), sb = Rgba.Div255(cb * m);
                if (!alphaLock)
                {
                    output[i] = d == 0
                        ? Rgba.Pack((byte)sr, (byte)sg, (byte)sb, (byte)m)
                        : Rgba.Pack(
                            (byte)(sr + Rgba.Div255(Rgba.R(d) * inv)),
                            (byte)(sg + Rgba.Div255(Rgba.G(d) * inv)),
                            (byte)(sb + Rgba.Div255(Rgba.B(d) * inv)),
                            (byte)(m + Rgba.Div255(Rgba.A(d) * inv)));
                }
                else
                {
                    uint da = Rgba.A(d);
                    if (da == 0) continue;
                    output[i] = Rgba.Pack(
                        (byte)Math.Min(da, Rgba.Div255(sr * da) + Rgba.Div255(Rgba.R(d) * inv)),
                        (byte)Math.Min(da, Rgba.Div255(sg * da) + Rgba.Div255(Rgba.G(d) * inv)),
                        (byte)Math.Min(da, Rgba.Div255(sb * da) + Rgba.Div255(Rgba.B(d) * inv)),
                        (byte)da);
                }
            }
        }
    }
}
