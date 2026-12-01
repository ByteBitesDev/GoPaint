using System.Runtime.CompilerServices;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.Core.Export;

/// <summary>
/// Renders frames for export: the visible picture (<see cref="FrameCompositor"/>, so export == display), scaled
/// (box-averaged in premultiplied space below 1×, whole-pixel blocks above), then flattened onto the background
/// colour or kept transparent (straight alpha). Output pixels are straight RGBA packed as <see cref="Rgba.Pack"/>.
/// <para>
/// Render frames in increasing order: a frame whose exposures are the same as the previous rendered frame's
/// (<see cref="ExposureSnapshot"/>) is a <i>hold</i> and returns the previous array without compositing. Every
/// other frame gets a new array, so callers may keep earlier ones. Don't modify returned arrays.
/// </para>
/// </summary>
public sealed class FrameRenderer
{
    private readonly Document _doc;
    private readonly ExportOptions _options;
    private readonly uint[] _canvas; // premultiplied, canvas-sized
    private ExposureSnapshot? _lastExposure;
    private uint[]? _last;

    public FrameRenderer(Document doc, ExportOptions options)
    {
        _doc = doc;
        _options = options;
        (Width, Height) = options.OutputSize(doc.Width, doc.Height);
        _canvas = new uint[doc.Width * doc.Height];
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Straight RGBA, <see cref="Width"/> × <see cref="Height"/>; <paramref name="isHold"/> = same picture as the last call.</summary>
    public uint[] Render(int frame, out bool isHold)
    {
        var exposure = ExposureSnapshot.Capture(_doc, frame);
        isHold = _last is not null && _lastExposure!.ChangedTiles(exposure) is { Count: 0 };
        _lastExposure = exposure;
        if (isHold) return _last!;

        CompositeCanvas(frame);
        var output = Scale();
        if (_options.KeepsTransparency)
            for (int i = 0; i < output.Length; i++) output[i] = Rgba.Unpremultiply(output[i]);
        else
            Flatten(output, _options.Background);
        return _last = output;
    }

    private void CompositeCanvas(int frame)
    {
        int w = _doc.Width;
        var coords = _doc.CanvasTiles.ToArray();
        Parallel.For(0, coords.Length, () => new uint[Tile.PixelCount], (i, _, tile) =>
        {
            var coord = coords[i];
            FrameCompositor.CompositeTile(_doc, frame, coord, tile);
            var rect = coord.PixelBounds.Intersect(_doc.Bounds);
            for (int y = rect.Y; y < rect.Bottom; y++)
                tile.AsSpan((y - coord.Y * Tile.Size) * Tile.Size + (rect.X - coord.X * Tile.Size), rect.Width)
                    .CopyTo(_canvas.AsSpan(y * w + rect.X, rect.Width));
            return tile;
        }, _ => { });
    }

    /// <summary>The canvas at the output size (premultiplied), in a new array.</summary>
    private uint[] Scale()
    {
        int sw = _doc.Width, sh = _doc.Height, w = Width, h = Height;
        if (w == sw && h == sh) return (uint[])_canvas.Clone();
        var result = new uint[w * h];
        if (w >= sw && h >= sh)
        {
            // Upscale: each output pixel shows the canvas pixel it falls in (crisp blocks).
            Parallel.For(0, h, y =>
            {
                int srcRow = (int)((long)y * sh / h) * sw;
                for (int x = 0; x < w; x++) result[y * w + x] = _canvas[srcRow + (int)((long)x * sw / w)];
            });
            return result;
        }
        BoxDownscale(_canvas, sw, sh, result, w, h);
        return result;
    }

    /// <summary>Each output pixel = the average of the source pixels that fall into it (the <see cref="Thumbnail"/> buckets).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void BoxDownscale(uint[] src, int sw, int sh, uint[] dst, int w, int h)
    {
        var colOf = new int[sw];
        var colCount = new int[w];
        for (int x = 0; x < sw; x++) colCount[colOf[x] = (int)((long)x * w / sw)]++;
        // Source rows of output row y: [rowStart[y], rowStart[y + 1]).
        var rowStart = new int[h + 1];
        for (int y = 0, r = 0; y <= h; y++)
        {
            while (r < sh && (int)((long)r * h / sh) < y) r++;
            rowStart[y] = r;
        }
        Parallel.For(0, h, y =>
        {
            var sums = new long[w * 4];
            for (int sy = rowStart[y]; sy < rowStart[y + 1]; sy++)
            {
                int row = sy * sw;
                for (int x = 0; x < sw; x++)
                {
                    uint p = src[row + x];
                    if (p == 0) continue;
                    int o = colOf[x] * 4;
                    sums[o] += p & 0xFF;
                    sums[o + 1] += (p >> 8) & 0xFF;
                    sums[o + 2] += (p >> 16) & 0xFF;
                    sums[o + 3] += p >> 24;
                }
            }
            int rows = rowStart[y + 1] - rowStart[y];
            for (int x = 0; x < w; x++)
            {
                long area = (long)colCount[x] * rows;
                if (area == 0) continue;
                int o = x * 4;
                dst[y * w + x] = (uint)((sums[o] + area / 2) / area)
                    | (uint)((sums[o + 1] + area / 2) / area) << 8
                    | (uint)((sums[o + 2] + area / 2) / area) << 16
                    | (uint)((sums[o + 3] + area / 2) / area) << 24;
            }
        });
    }

    /// <summary>Premultiplied pixels over an opaque background colour → opaque straight pixels, in place.</summary>
    internal static void Flatten(uint[] pixels, uint background)
    {
        uint br = Rgba.R(background), bg = Rgba.G(background), bb = Rgba.B(background);
        uint opaqueBackground = Rgba.Pack((byte)br, (byte)bg, (byte)bb, 255);
        for (int i = 0; i < pixels.Length; i++)
        {
            uint p = pixels[i];
            uint a = Rgba.A(p);
            if (a == 255) continue;
            if (a == 0) { pixels[i] = opaqueBackground; continue; }
            uint inv = 255 - a;
            pixels[i] = Rgba.Pack(
                (byte)Math.Min(255u, Rgba.R(p) + Rgba.Div255(br * inv)),
                (byte)Math.Min(255u, Rgba.G(p) + Rgba.Div255(bg * inv)),
                (byte)Math.Min(255u, Rgba.B(p) + Rgba.Div255(bb * inv)),
                255);
        }
    }
}
