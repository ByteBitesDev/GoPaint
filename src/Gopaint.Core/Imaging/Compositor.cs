using System.Runtime.CompilerServices;

namespace Gopaint.Core.Imaging;

/// <summary>
/// Layer blend modes (W3C compositing definitions, applied to premultiplied RGBA8). The names are what the
/// file format stores, so renaming one is a format change. Color Dodge / Burn / Soft Light are not in yet.
/// </summary>
public enum BlendMode
{
    Normal,
    Multiply,
    Screen,
    Overlay,
    Darken,
    Lighten,
    /// <summary>Linear Dodge.</summary>
    Add,
    Difference,
    /// <summary>
    /// Groups only (their default): the members blend straight into what is below the group instead of being
    /// composited on their own first. Not a pixel blend: <see cref="Compositor.BlendRegion"/> refuses it.
    /// </summary>
    PassThrough,
}

public static class BlendModes
{
    /// <summary>The modes a raster layer (or an isolated group) can blend with — every mode but pass-through.</summary>
    public static readonly BlendMode[] Pixel = Enum.GetValues<BlendMode>().Where(m => m != BlendMode.PassThrough).ToArray();
}

/// <summary>
/// One input to <see cref="Compositor.CompositeTile"/>: a tile's premultiplied pixels
/// (<see cref="Tile.PixelCount"/> long, or empty for "no tile") drawn with an opacity and blend mode.
/// <para>
/// <see cref="Clip"/>: the layer is masked by the alpha of the nearest non-clipping input before it (its
/// <i>base</i>); an empty base hides it. A clipping input with no base is drawn unclipped. Every
/// non-clipping input becomes the base for the clipping inputs after it, even when its opacity is 0 —
/// so a hidden base is passed as an empty input, not left out.
/// </para>
/// </summary>
public readonly record struct CompositeLayer(ReadOnlyMemory<uint> Pixels, float Opacity, BlendMode Mode, bool Clip = false)
{
    public static CompositeLayer FromGrid(SparseTileGrid? grid, TileCoord coord, float opacity, BlendMode mode, bool clip = false) =>
        new(grid?.GetTile(coord)?.Memory ?? ReadOnlyMemory<uint>.Empty, opacity, mode, clip);

    internal uint Opacity255 => ToOpacity255(Opacity);

    /// <summary>Layer opacity 0..1 → 0..255 exactly as the compositor applies it.</summary>
    public static uint ToOpacity255(float opacity) => (uint)Math.Clamp((int)MathF.Round(opacity * 255f), 0, 255);
}

/// <summary>Per-tile CPU compositor over premultiplied RGBA8.</summary>
public static class Compositor
{
    public static readonly PixelRect FullTile = new(0, 0, Tile.Size, Tile.Size);

    /// <summary>
    /// Composites <paramref name="layers"/> (bottom first) for one tile into <paramref name="dst"/>,
    /// which is overwritten. The result is premultiplied over transparent.
    /// </summary>
    public static void CompositeTile(ReadOnlySpan<CompositeLayer> layers, Span<uint> dst) =>
        CompositeRegion(layers, dst, FullTile);

    /// <summary>
    /// Like <see cref="CompositeTile"/> but only for the tile-local rectangle <paramref name="local"/>;
    /// pixels of <paramref name="dst"/> outside it are left untouched.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void CompositeRegion(ReadOnlySpan<CompositeLayer> layers, Span<uint> dst, PixelRect local)
    {
        if (dst.Length < Tile.PixelCount) throw new ArgumentException("Destination too small.", nameof(dst));
        local = local.Intersect(FullTile);
        if (local.IsEmpty) return;

        for (int y = local.Y; y < local.Bottom; y++)
            dst.Slice(y * Tile.Size + local.X, local.Width).Clear();

        bool first = true;
        bool haveBase = false;
        ReadOnlyMemory<uint> basePixels = default;
        foreach (var layer in layers)
        {
            if (!layer.Clip)
            {
                haveBase = true;
                basePixels = layer.Pixels;
            }
            if (layer.Pixels.IsEmpty) continue;
            uint opacity = layer.Opacity255;
            if (opacity == 0) continue;
            ReadOnlySpan<uint> mask = default;
            if (layer.Clip && haveBase)
            {
                if (basePixels.IsEmpty) continue; // clipped to nothing
                mask = basePixels.Span;
            }
            BlendRegion(layer.Pixels.Span, dst, local, opacity, layer.Mode, mask, first);
            first = false;
        }
    }

    /// <summary>
    /// Blends one layer's tile into <paramref name="dst"/> over a tile-local rectangle. When
    /// <paramref name="clipMask"/> is non-empty (a full tile), the source is also scaled by its alpha.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void BlendRegion(ReadOnlySpan<uint> src, Span<uint> dst, PixelRect local, uint opacity,
        BlendMode mode, ReadOnlySpan<uint> clipMask = default, bool dstIsTransparent = false)
    {
        bool clipped = !clipMask.IsEmpty;
        for (int y = local.Y; y < local.Bottom; y++)
        {
            int start = y * Tile.Size + local.X;
            var s = src.Slice(start, local.Width);
            var d = dst.Slice(start, local.Width);
            var m = clipped ? clipMask.Slice(start, local.Width) : default;
            if (dstIsTransparent && opacity == 255 && !clipped)
            {
                s.CopyTo(d); // Every mode over transparent == source.
                continue;
            }
            switch (mode)
            {
                case BlendMode.Normal:
                    if (clipped) BlendNormalClipped(s, d, opacity, m);
                    else BlendNormal(s, d, opacity);
                    break;
                case BlendMode.Multiply: BlendSeparable<MultiplyOp>(s, d, opacity, m); break;
                case BlendMode.Screen: BlendSeparable<ScreenOp>(s, d, opacity, m); break;
                case BlendMode.Overlay: BlendSeparable<OverlayOp>(s, d, opacity, m); break;
                case BlendMode.Darken: BlendSeparable<DarkenOp>(s, d, opacity, m); break;
                case BlendMode.Lighten: BlendSeparable<LightenOp>(s, d, opacity, m); break;
                case BlendMode.Add: BlendSeparable<AddOp>(s, d, opacity, m); break;
                case BlendMode.Difference: BlendSeparable<DifferenceOp>(s, d, opacity, m); break;
                default: throw new NotSupportedException($"Blend mode {mode} is not implemented.");
            }
        }
    }

    /// <summary>
    /// Fades <paramref name="dst"/> (the backdrop) towards <paramref name="result"/> over a tile-local rectangle:
    /// dst = dst + (result − dst)·f per premultiplied channel, f = opacity (× clip-mask alpha when
    /// <paramref name="clipMask"/> is non-empty). How a pass-through group's opacity applies.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void LerpRegion(ReadOnlySpan<uint> result, Span<uint> dst, PixelRect local, uint opacity,
        ReadOnlySpan<uint> clipMask = default)
    {
        bool clipped = !clipMask.IsEmpty;
        for (int y = local.Y; y < local.Bottom; y++)
        {
            for (int i = y * Tile.Size + local.X, end = i + local.Width; i < end; i++)
            {
                uint r = result[i], d = dst[i];
                if (r == d) continue;
                uint f = clipped ? ClipFactor(opacity, clipMask[i]) : opacity;
                if (f == 0) continue;
                if (f == 255) { dst[i] = r; continue; }
                uint a = Lerp(Rgba.A(d), Rgba.A(r), f);
                dst[i] = Rgba.Pack(
                    (byte)Math.Min(Lerp(Rgba.R(d), Rgba.R(r), f), a),
                    (byte)Math.Min(Lerp(Rgba.G(d), Rgba.G(r), f), a),
                    (byte)Math.Min(Lerp(Rgba.B(d), Rgba.B(r), f), a),
                    (byte)a);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Lerp(uint from, uint to, uint f) =>
        to >= from ? from + Rgba.Div255((to - from) * f) : from - Rgba.Div255((from - to) * f);

    /// <summary>Premultiplied source-over: dst = src·o + dst·(1 − srcA·o).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void BlendNormal(ReadOnlySpan<uint> src, Span<uint> dst, uint opacity)
    {
        for (int i = 0; i < src.Length; i++)
        {
            uint s = src[i];
            if (s == 0) continue;
            if (opacity != 255) s = Scale(s, opacity);
            dst[i] = OverNormal(s, dst[i]);
        }
    }

    /// <summary><see cref="BlendNormal"/> with the source additionally scaled by the clip mask's alpha.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BlendNormalClipped(ReadOnlySpan<uint> src, Span<uint> dst, uint opacity, ReadOnlySpan<uint> mask)
    {
        for (int i = 0; i < src.Length; i++)
        {
            uint s = src[i];
            if (s == 0) continue;
            uint f = ClipFactor(opacity, mask[i]);
            if (f == 0) continue;
            if (f != 255) s = Scale(s, f);
            dst[i] = OverNormal(s, dst[i]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint OverNormal(uint s, uint d)
    {
        uint sa = Rgba.A(s);
        if (sa == 255 || d == 0) return s;
        uint inv = 255 - sa;
        return Rgba.Pack(
            (byte)(Rgba.R(s) + Rgba.Div255(Rgba.R(d) * inv)),
            (byte)(Rgba.G(s) + Rgba.Div255(Rgba.G(d) * inv)),
            (byte)(Rgba.B(s) + Rgba.Div255(Rgba.B(d) * inv)),
            (byte)(sa + Rgba.Div255(Rgba.A(d) * inv)));
    }

    /// <summary>Combined opacity × clip-mask alpha, 0..255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ClipFactor(uint opacity, uint maskPixel)
    {
        uint ma = Rgba.A(maskPixel);
        return ma == 255 ? opacity : Rgba.Div255(ma * opacity);
    }

    /// <summary>
    /// A separable blend function in premultiplied form. Given source/backdrop channels <c>cs, cb</c> and alphas
    /// <c>as, ab</c> (all 0..255), returns <c>as·ab·B(Cb, Cs)</c> scaled to 0..255² (W3C "mix" term).
    /// </summary>
    private interface IBlendOp
    {
        static abstract uint Mix(uint cs, uint cb, uint sa, uint ba);
    }

    private struct MultiplyOp : IBlendOp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Mix(uint cs, uint cb, uint sa, uint ba) => cs * cb;
    }

    private struct ScreenOp : IBlendOp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Mix(uint cs, uint cb, uint sa, uint ba) => cs * ba + cb * sa - cs * cb;
    }

    private struct OverlayOp : IBlendOp
    {
        // HardLight with source and backdrop swapped: multiply where the backdrop is dark, screen where light.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Mix(uint cs, uint cb, uint sa, uint ba) =>
            2 * cb <= ba ? 2 * cs * cb : sa * ba - 2 * (ba - cb) * (sa - cs);
    }

    private struct DarkenOp : IBlendOp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Mix(uint cs, uint cb, uint sa, uint ba) => Math.Min(cs * ba, cb * sa);
    }

    private struct LightenOp : IBlendOp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Mix(uint cs, uint cb, uint sa, uint ba) => Math.Max(cs * ba, cb * sa);
    }

    private struct AddOp : IBlendOp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Mix(uint cs, uint cb, uint sa, uint ba) => Math.Min(sa * ba, cs * ba + cb * sa);
    }

    private struct DifferenceOp : IBlendOp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Mix(uint cs, uint cb, uint sa, uint ba)
        {
            uint a = cs * ba, b = cb * sa;
            return a > b ? a - b : b - a;
        }
    }

    /// <summary>
    /// co = cs·(1 − ab) + cb·(1 − as) + as·ab·B(Cb, Cs); αo = as + ab·(1 − as). Specialized per op by the JIT.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BlendSeparable<TOp>(ReadOnlySpan<uint> src, Span<uint> dst, uint opacity, ReadOnlySpan<uint> mask)
        where TOp : struct, IBlendOp
    {
        bool clipped = !mask.IsEmpty;
        for (int i = 0; i < src.Length; i++)
        {
            uint s = src[i];
            if (s == 0) continue;
            uint f = clipped ? ClipFactor(opacity, mask[i]) : opacity;
            if (f == 0) continue;
            if (f != 255) s = Scale(s, f);
            uint d = dst[i];
            if (d == 0) { dst[i] = s; continue; }

            uint sa = Rgba.A(s), ba = Rgba.A(d);
            uint invS = 255 - sa, invB = 255 - ba;
            uint ao = sa + Rgba.Div255(ba * invS);
            uint r = Channel<TOp>(Rgba.R(s), Rgba.R(d), sa, ba, invS, invB, ao);
            uint g = Channel<TOp>(Rgba.G(s), Rgba.G(d), sa, ba, invS, invB, ao);
            uint b = Channel<TOp>(Rgba.B(s), Rgba.B(d), sa, ba, invS, invB, ao);
            dst[i] = Rgba.Pack((byte)r, (byte)g, (byte)b, (byte)ao);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Channel<TOp>(uint cs, uint cb, uint sa, uint ba, uint invS, uint invB, uint ao)
        where TOp : struct, IBlendOp
    {
        // The sum is ≤ 255·(as + ab) − as·ab ≤ 255², so Div255 stays exact; clamp to alpha for rounding.
        uint c = Rgba.Div255(cs * invB + cb * invS + TOp.Mix(cs, cb, sa, ba));
        return c > ao ? ao : c;
    }

    /// <summary>Multiplies every channel of a premultiplied pixel by <paramref name="f"/>/255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Scale(uint p, uint f) => Rgba.Pack(
        (byte)Rgba.Div255(Rgba.R(p) * f),
        (byte)Rgba.Div255(Rgba.G(p) * f),
        (byte)Rgba.Div255(Rgba.B(p) * f),
        (byte)Rgba.Div255(Rgba.A(p) * f));
}
