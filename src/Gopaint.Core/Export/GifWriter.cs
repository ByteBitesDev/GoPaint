using System.Runtime.CompilerServices;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Export;

/// <summary>
/// Collects the colours of every frame to build one global GIF palette: exact when the animation has at most
/// <see cref="GifWriter.MaxColors"/> distinct colours (flat animation art often does), otherwise median cut over a
/// 5-bit-per-channel histogram, each palette colour being the pixel-weighted average of its box.
/// </summary>
public sealed class GifPaletteBuilder
{
    private const int Bins = 1 << 15;
    private readonly long[] _count = new long[Bins];
    private readonly long[] _sumR = new long[Bins], _sumG = new long[Bins], _sumB = new long[Bins];
    private HashSet<uint>? _exact = new();

    /// <summary>Adds a frame's straight pixels; those with alpha below 128 are left out when <paramref name="transparent"/>.</summary>
    public void Add(ReadOnlySpan<uint> straight, bool transparent)
    {
        uint last = 0x1000000; // not a colour
        foreach (uint p in straight)
        {
            if (transparent && Rgba.A(p) < 128) continue;
            uint rgb = p & 0xFFFFFF;
            int bin = Bin(rgb);
            _count[bin]++;
            _sumR[bin] += Rgba.R(p);
            _sumG[bin] += Rgba.G(p);
            _sumB[bin] += Rgba.B(p);
            if (_exact is not null && rgb != last)
            {
                _exact.Add(rgb);
                if (_exact.Count > GifWriter.MaxColors) _exact = null;
                last = rgb;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Bin(uint rgb) => (int)(((rgb >> 3) & 0x1F) | ((rgb >> 6) & 0x3E0) | ((rgb >> 9) & 0x7C00));

    /// <summary>Every colour added is in the palette (at most <see cref="GifWriter.MaxColors"/>): dithering would only add noise.</summary>
    public bool IsExact => _exact is not null;

    /// <summary>Up to <see cref="GifWriter.MaxColors"/> opaque colours (straight RGB, alpha 255).</summary>
    public uint[] Build()
    {
        if (_exact is not null)
            return _exact.Count == 0 ? new[] { 0xFF000000u } : _exact.OrderBy(c => c).Select(c => c | 0xFF000000u).ToArray();

        var bins = Enumerable.Range(0, Bins).Where(b => _count[b] > 0).ToList();
        var boxes = new List<List<int>> { bins };
        while (boxes.Count < GifWriter.MaxColors)
        {
            // Split the box with the most pixels × widest channel range that still has more than one bin.
            int pick = -1;
            long pickScore = -1;
            int pickChannel = 0;
            for (int i = 0; i < boxes.Count; i++)
            {
                var box = boxes[i];
                if (box.Count < 2) continue;
                int channel = WidestChannel(box, out int range);
                long pixels = box.Sum(b => _count[b]);
                long score = pixels * range;
                if (score > pickScore) { pickScore = score; pick = i; pickChannel = channel; }
            }
            if (pick < 0) break;
            var sorted = boxes[pick].OrderBy(b => Channel(b, pickChannel)).ToList();
            long half = sorted.Sum(b => _count[b]) / 2, acc = 0;
            int cut = 1;
            for (; cut < sorted.Count - 1; cut++)
            {
                acc += _count[sorted[cut - 1]];
                if (acc >= half) break;
            }
            boxes[pick] = sorted.GetRange(0, cut);
            boxes.Add(sorted.GetRange(cut, sorted.Count - cut));
        }
        return boxes.Select(box =>
        {
            long n = box.Sum(b => _count[b]);
            long r = box.Sum(b => _sumR[b]), g = box.Sum(b => _sumG[b]), bl = box.Sum(b => _sumB[b]);
            return Rgba.Pack((byte)((r + n / 2) / n), (byte)((g + n / 2) / n), (byte)((bl + n / 2) / n), 255);
        }).ToArray();
    }

    private static int Channel(int bin, int channel) => (bin >> (5 * channel)) & 0x1F;

    private static int WidestChannel(List<int> box, out int range)
    {
        int best = 0;
        range = -1;
        for (int c = 0; c < 3; c++)
        {
            int lo = 31, hi = 0;
            foreach (int b in box) { int v = Channel(b, c); lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
            if (hi - lo > range) { range = hi - lo; best = c; }
        }
        range = Math.Max(range, 1);
        return best;
    }
}

/// <summary>
/// Streams an animated GIF89a that loops forever, with one global palette (index <see cref="TransparentIndex"/>
/// is reserved for transparency).
/// <list type="bullet">
/// <item>Opaque mode: the first frame is stored whole; later frames store only the rectangle that changed, with
/// unchanged pixels transparent over the previous frame (disposal "do not dispose").</item>
/// <item>Transparent mode: pixels with alpha below 128 are transparent; every frame is stored whole and cleared
/// before the next (disposal "restore to background"), so a pixel can turn transparent again.</item>
/// </list>
/// Delays are in centiseconds (GIF's unit); players treat delays under 2 as slow, so they are raised to 2.
/// <see cref="GifDither"/> spreads the error of colours the palette lacks (pass None for an exact palette).
/// </summary>
public sealed class GifWriter
{
    /// <summary>Palette colours besides the transparent index.</summary>
    public const int MaxColors = 255;
    public const byte TransparentIndex = 255;

    private readonly Stream _s;
    private readonly int _w, _h;
    private readonly uint[] _palette;
    private readonly bool _transparent;
    private readonly GifDither _dither;
    private readonly int _spread; // ordered dither amplitude, from the palette's colour spacing
    private int[]? _errCur, _errNext; // diffusion: per-channel error of this row and the next, 1 pixel of margin each side
    private readonly Dictionary<uint, byte> _lookup = new();
    private byte[]? _shown; // indices currently displayed (opaque mode)
    private readonly byte[] _indices;

    public GifWriter(Stream stream, int width, int height, uint[] palette, bool transparent, GifDither dither = GifDither.None)
    {
        if (width is <= 0 or > 65535 || height is <= 0 or > 65535) throw new ArgumentException("GIF size must be 1…65535.");
        if (palette.Length is 0 or > MaxColors) throw new ArgumentException("Palette must have 1…255 colours.", nameof(palette));
        _s = stream;
        _w = width;
        _h = height;
        _palette = palette;
        _transparent = transparent;
        _dither = dither;
        _spread = dither == GifDither.Pattern ? PatternSpread(palette) : 0;
        _indices = new byte[width * height];

        Write("GIF89a"u8);
        WriteU16(width);
        WriteU16(height);
        _s.WriteByte(0xF7); // global colour table, 8 bits per channel, 256 entries
        _s.WriteByte(TransparentIndex); // background colour index
        _s.WriteByte(0);
        var table = new byte[256 * 3];
        for (int i = 0; i < palette.Length; i++)
        {
            table[i * 3] = Rgba.R(palette[i]);
            table[i * 3 + 1] = Rgba.G(palette[i]);
            table[i * 3 + 2] = Rgba.B(palette[i]);
        }
        _s.Write(table);
        // NETSCAPE2.0 application extension: loop forever.
        _s.Write(new byte[] { 0x21, 0xFF, 0x0B });
        Write("NETSCAPE2.0"u8);
        _s.Write(new byte[] { 0x03, 0x01, 0x00, 0x00, 0x00 });
    }

    /// <summary>Adds one frame (straight RGBA, width × height) shown for <paramref name="delayCs"/> centiseconds.</summary>
    public void AddFrame(ReadOnlySpan<uint> straight, int delayCs)
    {
        switch (_dither)
        {
            case GifDither.Pattern: IndexPattern(straight); break;
            case GifDither.Diffusion: IndexDiffusion(straight); break;
            default:
                for (int i = 0; i < _indices.Length; i++)
                {
                    uint p = straight[i];
                    _indices[i] = _transparent && Rgba.A(p) < 128 ? TransparentIndex : Nearest(p & 0xFFFFFF);
                }
                break;
        }

        int x0 = 0, y0 = 0, x1 = _w, y1 = _h; // stored rectangle (exclusive end)
        byte[] data;
        if (_transparent || _shown is null)
        {
            data = _indices;
            if (!_transparent) _shown = (byte[])_indices.Clone();
        }
        else
        {
            x0 = _w; y0 = _h; x1 = 0; y1 = 0;
            for (int y = 0; y < _h; y++)
                for (int x = 0, i = y * _w; x < _w; x++, i++)
                    if (_indices[i] != _shown[i])
                    {
                        if (x < x0) x0 = x;
                        if (x >= x1) x1 = x + 1;
                        if (y < y0) y0 = y;
                        y1 = y + 1;
                    }
            if (x1 <= x0) { x0 = 0; y0 = 0; x1 = 1; y1 = 1; } // nothing changed: one transparent pixel carries the delay
            int rw = x1 - x0, rh = y1 - y0;
            data = new byte[rw * rh];
            for (int y = 0; y < rh; y++)
                for (int x = 0; x < rw; x++)
                {
                    int i = (y0 + y) * _w + x0 + x;
                    byte v = _indices[i];
                    data[y * rw + x] = v == _shown[i] ? TransparentIndex : v;
                    _shown[i] = v;
                }
        }

        // Graphic control extension: disposal, transparency, delay.
        int disposal = _transparent ? 2 : 1;
        _s.Write(new byte[] { 0x21, 0xF9, 0x04, (byte)((disposal << 2) | 1) });
        WriteU16(Math.Clamp(delayCs, 2, 65535));
        _s.WriteByte(TransparentIndex);
        _s.WriteByte(0);
        // Image descriptor.
        _s.WriteByte(0x2C);
        WriteU16(x0);
        WriteU16(y0);
        WriteU16(x1 - x0);
        WriteU16(y1 - y0);
        _s.WriteByte(0);
        Lzw(data);
    }

    // 8×8 Bayer matrix (0…63).
    private static readonly byte[] Bayer =
    {
        0, 32, 8, 40, 2, 34, 10, 42, 48, 16, 56, 24, 50, 18, 58, 26, 12, 44, 4, 36, 14, 46, 6, 38, 60, 28, 52, 20, 62, 30, 54, 22,
        3, 35, 11, 43, 1, 33, 9, 41, 51, 19, 59, 27, 49, 17, 57, 25, 15, 47, 7, 39, 13, 45, 5, 37, 63, 31, 55, 23, 61, 29, 53, 21,
    };

    /// <summary>
    /// Ordered dither: each pixel is nudged by a fixed per-position offset (±half the palette's typical spacing)
    /// before the nearest colour is taken, so a gradient between two palette colours becomes a mix of both and the
    /// same input gives the same pattern in every frame.
    /// </summary>
    private void IndexPattern(ReadOnlySpan<uint> straight)
    {
        for (int y = 0, i = 0; y < _h; y++)
            for (int x = 0; x < _w; x++, i++)
            {
                uint p = straight[i];
                if (_transparent && Rgba.A(p) < 128) { _indices[i] = TransparentIndex; continue; }
                int d = (Bayer[(y & 7) * 8 + (x & 7)] * 2 - 63) * _spread / 128; // -spread/2 … +spread/2
                _indices[i] = Nearest(Pack(Rgba.R(p) + d, Rgba.G(p) + d, Rgba.B(p) + d));
            }
    }

    /// <summary>Floyd–Steinberg: each pixel's error goes 7/16 right, 3/16 down-left, 5/16 down, 1/16 down-right.</summary>
    private void IndexDiffusion(ReadOnlySpan<uint> straight)
    {
        int n = (_w + 2) * 3;
        _errCur ??= new int[n];
        _errNext ??= new int[n];
        Array.Clear(_errCur);
        for (int y = 0, i = 0; y < _h; y++)
        {
            Array.Clear(_errNext);
            for (int x = 0; x < _w; x++, i++)
            {
                uint p = straight[i];
                if (_transparent && Rgba.A(p) < 128) { _indices[i] = TransparentIndex; continue; } // no error through holes
                int e = (x + 1) * 3;
                int r = Math.Clamp(Rgba.R(p) + (_errCur[e] >> 4), 0, 255);
                int g = Math.Clamp(Rgba.G(p) + (_errCur[e + 1] >> 4), 0, 255);
                int b = Math.Clamp(Rgba.B(p) + (_errCur[e + 2] >> 4), 0, 255);
                byte idx = Nearest(Pack(r, g, b));
                _indices[i] = idx;
                uint q = _palette[idx];
                Spread(e, r - Rgba.R(q), 0);
                Spread(e, g - Rgba.G(q), 1);
                Spread(e, b - Rgba.B(q), 2);
            }
            (_errCur, _errNext) = (_errNext, _errCur);
        }

        void Spread(int e, int err, int c)
        {
            _errCur![e + 3 + c] += err * 7;
            _errNext![e - 3 + c] += err * 3;
            _errNext[e + c] += err * 5;
            _errNext[e + 3 + c] += err;
        }
    }

    private static uint Pack(int r, int g, int b) =>
        (uint)Math.Clamp(r, 0, 255) | (uint)Math.Clamp(g, 0, 255) << 8 | (uint)Math.Clamp(b, 0, 255) << 16;

    /// <summary>Typical distance from a palette colour to its nearest neighbour, per channel (8…48).</summary>
    private static int PatternSpread(uint[] palette)
    {
        if (palette.Length < 2) return 0;
        var nearest = new List<double>(palette.Length);
        for (int i = 0; i < palette.Length; i++)
        {
            int best = int.MaxValue;
            for (int j = 0; j < palette.Length; j++)
            {
                if (i == j) continue;
                int dr = Rgba.R(palette[i]) - Rgba.R(palette[j]), dg = Rgba.G(palette[i]) - Rgba.G(palette[j]), db = Rgba.B(palette[i]) - Rgba.B(palette[j]);
                best = Math.Min(best, dr * dr + dg * dg + db * db);
            }
            nearest.Add(Math.Sqrt(best / 3.0));
        }
        nearest.Sort();
        return Math.Clamp((int)Math.Round(nearest[nearest.Count / 2] * 1.5), 8, 48);
    }

    /// <summary>Writes the trailer. The stream is left open.</summary>
    public void Finish() => _s.WriteByte(0x3B);

    private byte Nearest(uint rgb)
    {
        if (_lookup.TryGetValue(rgb, out byte idx)) return idx;
        int r = (int)(rgb & 0xFF), g = (int)((rgb >> 8) & 0xFF), b = (int)((rgb >> 16) & 0xFF);
        int best = 0, bestDist = int.MaxValue;
        for (int i = 0; i < _palette.Length; i++)
        {
            int dr = r - Rgba.R(_palette[i]), dg = g - Rgba.G(_palette[i]), db = b - Rgba.B(_palette[i]);
            int d = 3 * dr * dr + 4 * dg * dg + 2 * db * db;
            if (d < bestDist) { bestDist = d; best = i; if (d == 0) break; }
        }
        if (_lookup.Count > 1 << 20) _lookup.Clear(); // gradients: keep the cache bounded
        _lookup[rgb] = (byte)best;
        return (byte)best;
    }

    /// <summary>GIF LZW with 8-bit minimum code size, in sub-blocks of at most 255 bytes.</summary>
    private void Lzw(ReadOnlySpan<byte> data)
    {
        const int minCodeSize = 8, clear = 1 << minCodeSize, end = clear + 1, maxCode = 4095;
        _s.WriteByte(minCodeSize);
        var block = new byte[256];
        int blockLen = 0;
        uint bits = 0;
        int bitCount = 0;
        void Emit(int code, int size)
        {
            bits |= (uint)code << bitCount;
            bitCount += size;
            while (bitCount >= 8)
            {
                block[1 + blockLen++] = (byte)bits;
                bits >>= 8;
                bitCount -= 8;
                if (blockLen == 255) { block[0] = 255; _s.Write(block, 0, 256); blockLen = 0; }
            }
        }

        var table = new Dictionary<int, int>(maxCode);
        int codeSize = minCodeSize + 1, next = end + 1;
        Emit(clear, codeSize);
        int prefix = data[0];
        for (int i = 1; i < data.Length; i++)
        {
            byte k = data[i];
            int key = (prefix << 8) | k;
            if (table.TryGetValue(key, out int code)) { prefix = code; continue; }
            Emit(prefix, codeSize);
            if (next <= maxCode)
            {
                table[key] = next++;
                if (next - 1 == (1 << codeSize) && codeSize < 12) codeSize++;
            }
            else
            {
                Emit(clear, codeSize);
                table.Clear();
                codeSize = minCodeSize + 1;
                next = end + 1;
            }
            prefix = k;
        }
        Emit(prefix, codeSize);
        Emit(end, codeSize);
        if (bitCount > 0) Emit(0, 8 - bitCount);
        if (blockLen > 0) { block[0] = (byte)blockLen; _s.Write(block, 0, blockLen + 1); }
        _s.WriteByte(0); // block terminator
    }

    private void Write(ReadOnlySpan<byte> bytes) => _s.Write(bytes);

    private void WriteU16(int v)
    {
        _s.WriteByte((byte)v);
        _s.WriteByte((byte)(v >> 8));
    }
}
