using System.Runtime.CompilerServices;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Painting;

/// <summary>Stamps dabs into a <see cref="StrokeBuffer"/>. A GPU implementation could replace the CPU one.</summary>
public interface IDabRasterizer
{
    void Rasterize(in Dab dab, StrokeBuffer buffer);
}

/// <summary>
/// Round, antialiased dab with a hardness falloff, evaluated at pixel centres on the CPU.
/// Coverage = min(edge antialiasing, smoothstep falloff from <c>hardness·r</c> to <c>r</c>) × opacity.
/// <para>Performance:</para>
/// <list type="bullet">
/// <item>Rows only visit the circle's horizontal span, not the bounding square.</item>
/// <item>Large dabs look coverage up in a table indexed by squared distance (no per-pixel <c>sqrt</c>). The
/// table is reused while radius/opacity stay the same — the common case at steady pressure (cf. Krita's dab cache).</item>
/// </list>
/// </summary>
public sealed class RoundDabRasterizer : IDabRasterizer
{
    private const int LutSize = 4096;
    /// <summary>Below this many pixels the direct formula is cheaper than building a table.</summary>
    private const float LutMinArea = 2048f;

    private readonly float _hardness;
    private readonly float[] _lut = new float[LutSize + 2];
    private float _lutRadius = -1f, _lutOpacity = -1f;

    public RoundDabRasterizer(float hardness) => _hardness = Math.Clamp(hardness, 0f, 1f);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Rasterize(in Dab dab, StrokeBuffer buffer)
    {
        float r = dab.Radius;
        float outer = r + 0.5f; // coverage is zero beyond r + 0.5 (antialiasing band)
        var bounds = PixelRect.FromEdges(
            (int)MathF.Floor(dab.X - outer), (int)MathF.Floor(dab.Y - outer),
            (int)MathF.Ceiling(dab.X + outer), (int)MathF.Ceiling(dab.Y + outer)).Intersect(buffer.Clip);
        if (bounds.IsEmpty || dab.Opacity <= 0f) return;

        float opacity255 = Math.Clamp(dab.Opacity, 0f, 1f) * 255f;
        // Tiny dabs: scale opacity by radius so thin lines fade instead of turning into fat 1px lines.
        if (r < 1f) opacity255 *= r;

        bool useLut = MathF.PI * outer * outer >= LutMinArea;
        float outer2 = outer * outer;
        float rimStart = Math.Max(0f, r - 0.5f);
        float rimStart2 = rimStart * rimStart;
        float lutScale = LutSize / outer2;
        if (useLut) EnsureLut(r, opacity255);

        float inner = r * _hardness;
        float falloff = r - inner;

        foreach (var coord in bounds.CoveredTiles())
        {
            var region = bounds.Intersect(coord.PixelBounds);
            int ox = coord.X * Tile.Size, oy = coord.Y * Tile.Size;
            byte[]? mask = null;
            int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;

            for (int y = region.Y; y < region.Bottom; y++)
            {
                float dy = y + 0.5f - dab.Y;
                float dy2 = dy * dy;
                if (dy2 >= outer2) continue;
                // Horizontal span of the circle on this row (pixel centres within outer radius).
                float half = MathF.Sqrt(outer2 - dy2);
                int x0 = Math.Max(region.X, (int)MathF.Floor(dab.X - half - 0.5f));
                int x1 = Math.Min(region.Right, (int)MathF.Ceiling(dab.X + half + 0.5f));
                if (x0 >= x1) continue;

                mask ??= buffer.GetMaskForWrite(coord, default); // dirty rect is set precisely below
                int row = (y - oy) * Tile.Size - ox;
                bool wrote = false;
                for (int x = x0; x < x1; x++)
                {
                    float dx = x + 0.5f - dab.X;
                    float d2 = dx * dx + dy2;
                    if (d2 >= outer2) continue;
                    byte v;
                    if (!useLut || d2 >= rimStart2)
                    {
                        // Exact formula for small dabs and for the 1px antialiasing rim (steep; a table would alias it).
                        v = Coverage(MathF.Sqrt(d2), r, inner, falloff, opacity255);
                    }
                    else
                    {
                        float f = d2 * lutScale;
                        int li = (int)f;
                        float c = _lut[li] + (_lut[li + 1] - _lut[li]) * (f - li);
                        v = (byte)(c + 0.5f);
                    }
                    if (v == 0) continue;
                    ref byte m = ref mask[row + x];
                    if (v > m) m = v;
                    if (x < minX) minX = x;
                    if (x >= maxX) maxX = x + 1;
                    wrote = true;
                }
                if (wrote)
                {
                    if (y < minY) minY = y;
                    maxY = y + 1;
                }
            }

            if (mask is not null && minX < maxX)
                buffer.GetMaskForWrite(coord, PixelRect.FromEdges(minX - ox, minY - oy, maxX - ox, maxY - oy));
        }
    }

    /// <summary>
    /// Unrounded coverage table over squared distance 0..(r+0.5)² for the current radius and opacity,
    /// sampled with linear interpolation (the interior falloff is smooth, so this is accurate at any size).
    /// </summary>
    private void EnsureLut(float r, float opacity255)
    {
        if (r == _lutRadius && opacity255 == _lutOpacity) return;
        _lutRadius = r;
        _lutOpacity = opacity255;
        float outer = r + 0.5f;
        float inner = r * _hardness;
        float falloff = r - inner;
        float step = outer * outer / LutSize;
        for (int i = 0; i < _lut.Length; i++)
            _lut[i] = CoverageF(MathF.Sqrt(i * step), r, inner, falloff) * opacity255;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Coverage(float d, float r, float inner, float falloff, float opacity255) =>
        (byte)(CoverageF(d, r, inner, falloff) * opacity255 + 0.5f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float CoverageF(float d, float r, float inner, float falloff)
    {
        float edge = r - d + 0.5f;
        if (edge <= 0f) return 0f;
        float cov = Math.Min(edge, 1f);
        // Falloffs narrower than a pixel are "hard": the 1px antialiasing band alone shapes the edge.
        // (Applying a sub-pixel smoothstep would cut the outer half of the AA band and alias the rim.)
        if (d > inner && falloff >= 1f)
        {
            float t = Math.Clamp(1f - (d - inner) / falloff, 0f, 1f); // 1 at inner radius → 0 at r
            cov = Math.Min(cov, t * t * (3f - 2f * t));
        }
        return cov;
    }
}
