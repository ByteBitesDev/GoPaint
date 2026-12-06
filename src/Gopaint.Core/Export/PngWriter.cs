using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Export;

/// <summary>
/// Minimal PNG encoder: 8-bit RGB (when every pixel is opaque) or RGBA, non-interlaced, each row filtered with the
/// filter whose output has the smallest sum of absolute values (the libpng heuristic), zlib-compressed.
/// </summary>
public static class PngWriter
{
    private static readonly byte[] Signature = { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>Writes straight RGBA pixels (<see cref="Rgba.Pack"/> layout, row-major) as a PNG.</summary>
    public static void Write(Stream stream, ReadOnlySpan<uint> straight, int width, int height,
        CompressionLevel level = CompressionLevel.Optimal)
    {
        if (width <= 0 || height <= 0 || straight.Length < width * height) throw new ArgumentException("Bad image size.", nameof(straight));
        bool opaque = true;
        for (int i = 0; i < width * height && opaque; i++) opaque = Rgba.A(straight[i]) == 255;
        int bpp = opaque ? 3 : 4;

        stream.Write(Signature);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;                     // bit depth
        header[9] = (byte)(opaque ? 2 : 6); // colour type: RGB / RGBA
        WriteChunk(stream, "IHDR", header);

        WriteChunk(stream, "IDAT", Compress(straight, width, new PixelRect(0, 0, width, height), bpp, level));
        WriteChunk(stream, "IEND", ReadOnlySpan<byte>.Empty);
    }

    /// <summary>Encodes to a file atomically (<c>path.tmp</c>, then moved over <paramref name="path"/>).</summary>
    public static void WriteFile(string path, ReadOnlySpan<uint> straight, int width, int height)
    {
        string tmp = path + ".tmp";
        try
        {
            using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                Write(file, straight, width, height);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>
    /// The zlib-compressed, filtered PNG image data of <paramref name="rect"/> of a <paramref name="width"/>-wide
    /// straight RGBA image, as RGB (<paramref name="bpp"/> 3) or RGBA (4). Also used for APNG frames.
    /// </summary>
    internal static byte[] Compress(ReadOnlySpan<uint> straight, int width, PixelRect rect, int bpp, CompressionLevel level)
    {
        using var idat = new MemoryStream();
        using (var z = new ZLibStream(idat, level, leaveOpen: true))
        {
            int stride = rect.Width * bpp;
            var prev = new byte[stride];
            var cur = new byte[stride];
            var filtered = new byte[5][];
            for (int f = 0; f < 5; f++) filtered[f] = new byte[stride + 1];
            for (int y = rect.Y; y < rect.Bottom; y++)
            {
                var row = straight.Slice(y * width + rect.X, rect.Width);
                for (int x = 0, o = 0; x < row.Length; x++, o += bpp)
                {
                    uint p = row[x];
                    cur[o] = Rgba.R(p);
                    cur[o + 1] = Rgba.G(p);
                    cur[o + 2] = Rgba.B(p);
                    if (bpp == 4) cur[o + 3] = Rgba.A(p);
                }
                z.Write(BestFilter(cur, prev, bpp, filtered));
                (prev, cur) = (cur, prev);
            }
        }
        return idat.ToArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static byte[] BestFilter(byte[] cur, byte[] prev, int bpp, byte[][] outs)
    {
        int n = cur.Length;
        long best = long.MaxValue;
        int bestFilter = 0;
        for (int f = 0; f < 5; f++)
        {
            var o = outs[f];
            o[0] = (byte)f;
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                int predictor = f switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) >> 1,
                    _ => Paeth(a, b, c),
                };
                byte v = (byte)(cur[i] - predictor);
                o[i + 1] = v;
                sum += v < 128 ? v : 256 - v;
            }
            if (sum < best) { best = sum; bestFilter = f; }
        }
        return outs[bestFilter];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    internal static void WriteChunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(buf, data.Length);
        for (int i = 0; i < 4; i++) buf[4 + i] = (byte)type[i];
        s.Write(buf);
        s.Write(data);
        uint crc = Crc32.Update(Crc32.Update(0xFFFFFFFFu, buf[4..]), data) ^ 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(buf, crc);
        s.Write(buf[..4]);
    }

    /// <summary>The CRC-32 PNG chunks use (polynomial 0xEDB88320).</summary>
    internal static class Crc32
    {
        private static readonly uint[] Table = Build();

        private static uint[] Build()
        {
            var t = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[n] = c;
            }
            return t;
        }

        public static uint Update(uint crc, ReadOnlySpan<byte> data)
        {
            foreach (byte b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return crc;
        }
    }
}
