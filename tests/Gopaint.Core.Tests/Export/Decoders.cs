using System.Buffers.Binary;
using System.IO.Compression;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Tests.Export;

/// <summary>Small reference decoders, only for checking the encoders by round trip.</summary>
internal static class Decoders
{
    /// <summary>Decodes an 8-bit RGB/RGBA non-interlaced PNG to straight pixels; checks every chunk CRC.</summary>
    public static (uint[] Pixels, int W, int H, int ColorType) Png(byte[] file)
    {
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, file[..8]);
        int pos = 8, w = 0, h = 0, colorType = 0;
        var idat = new MemoryStream();
        while (pos < file.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(pos));
            string type = System.Text.Encoding.ASCII.GetString(file, pos + 4, 4);
            var data = file.AsSpan(pos + 8, len);
            uint crc = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos + 8 + len));
            Assert.Equal(Crc(file.AsSpan(pos + 4, len + 4)), crc);
            if (type == "IHDR")
            {
                w = BinaryPrimitives.ReadInt32BigEndian(data);
                h = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                Assert.Equal(8, data[8]);
                colorType = data[9];
            }
            else if (type == "IDAT") idat.Write(data);
            else if (type == "IEND") break;
            pos += 12 + len;
        }
        int bpp = colorType == 6 ? 4 : 3, stride = w * bpp;
        idat.Position = 0;
        var raw = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionMode.Decompress)) z.CopyTo(raw);
        var bytes = raw.ToArray();
        Assert.Equal(h * (stride + 1), bytes.Length);
        var prev = new byte[stride];
        var pixels = new uint[w * h];
        for (int y = 0; y < h; y++)
        {
            int f = bytes[y * (stride + 1)];
            var cur = bytes.AsSpan(y * (stride + 1) + 1, stride).ToArray();
            for (int i = 0; i < stride; i++)
            {
                int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                int pred = f switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) >> 1, 4 => pa <= pb && pa <= pc ? a : pb <= pc ? b : c, _ => throw new Exception("bad filter") };
                cur[i] = (byte)(cur[i] + pred);
            }
            for (int x = 0; x < w; x++)
                pixels[y * w + x] = Rgba.Pack(cur[x * bpp], cur[x * bpp + 1], cur[x * bpp + 2], bpp == 4 ? cur[x * bpp + 3] : (byte)255);
            prev = cur;
        }
        return (pixels, w, h, colorType);
    }

    public sealed record ApngFrame(uint[] Pixels, int DelayNum, int DelayDen, int X, int Y, int W, int H);

    /// <summary>
    /// Decodes an APNG (8-bit RGB/RGBA, dispose none, blend source as <c>ApngWriter</c> writes them) into full
    /// composed frames; checks CRCs, sequence numbers and that acTL's frame count matches.
    /// </summary>
    public static (List<ApngFrame> Frames, int W, int H, int ColorType, int Plays) Apng(byte[] file)
    {
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, file[..8]);
        int pos = 8, w = 0, h = 0, colorType = 0, declared = -1, plays = -1, seq = 0;
        var frames = new List<ApngFrame>();
        uint[]? canvas = null;
        (int W, int H, int X, int Y, int Num, int Den)? fctl = null;
        MemoryStream? data = null;
        void Flush()
        {
            if (fctl is not { } f || data is null) return;
            int bpp = colorType == 6 ? 4 : 3;
            var sub = Unfilter(data.ToArray(), f.W, f.H, bpp);
            for (int y = 0; y < f.H; y++)
                for (int x = 0; x < f.W; x++) canvas![(f.Y + y) * w + f.X + x] = sub[y * f.W + x];
            frames.Add(new ApngFrame((uint[])canvas!.Clone(), f.Num, f.Den, f.X, f.Y, f.W, f.H));
            fctl = null;
            data = null;
        }
        while (pos < file.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(pos));
            string type = System.Text.Encoding.ASCII.GetString(file, pos + 4, 4);
            var d = file.AsSpan(pos + 8, len);
            Assert.Equal(Crc(file.AsSpan(pos + 4, len + 4)), BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos + 8 + len)));
            switch (type)
            {
                case "IHDR":
                    w = BinaryPrimitives.ReadInt32BigEndian(d);
                    h = BinaryPrimitives.ReadInt32BigEndian(d[4..]);
                    colorType = d[9];
                    canvas = new uint[w * h];
                    break;
                case "acTL":
                    declared = BinaryPrimitives.ReadInt32BigEndian(d);
                    plays = BinaryPrimitives.ReadInt32BigEndian(d[4..]);
                    break;
                case "fcTL":
                    Flush();
                    Assert.Equal(seq++, BinaryPrimitives.ReadInt32BigEndian(d));
                    Assert.Equal(0, d[24]); // dispose none
                    Assert.Equal(0, d[25]); // blend source
                    fctl = (BinaryPrimitives.ReadInt32BigEndian(d[4..]), BinaryPrimitives.ReadInt32BigEndian(d[8..]),
                        BinaryPrimitives.ReadInt32BigEndian(d[12..]), BinaryPrimitives.ReadInt32BigEndian(d[16..]),
                        BinaryPrimitives.ReadUInt16BigEndian(d[20..]), BinaryPrimitives.ReadUInt16BigEndian(d[22..]));
                    Assert.True(fctl.Value.X + fctl.Value.W <= w && fctl.Value.Y + fctl.Value.H <= h);
                    data = new MemoryStream();
                    break;
                case "IDAT":
                    Assert.Empty(frames); // the default image is the first frame
                    data!.Write(d);
                    break;
                case "fdAT":
                    Assert.Equal(seq++, BinaryPrimitives.ReadInt32BigEndian(d));
                    data!.Write(d[4..]);
                    break;
                case "IEND":
                    Flush();
                    pos = file.Length;
                    continue;
            }
            pos += 12 + len;
        }
        Assert.Equal(declared, frames.Count);
        return (frames, w, h, colorType, plays);
    }

    private static uint[] Unfilter(byte[] compressed, int w, int h, int bpp)
    {
        var raw = new MemoryStream();
        using (var z = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress)) z.CopyTo(raw);
        var bytes = raw.ToArray();
        int stride = w * bpp;
        Assert.Equal(h * (stride + 1), bytes.Length);
        var prev = new byte[stride];
        var pixels = new uint[w * h];
        for (int y = 0; y < h; y++)
        {
            int f = bytes[y * (stride + 1)];
            var cur = bytes.AsSpan(y * (stride + 1) + 1, stride).ToArray();
            for (int i = 0; i < stride; i++)
            {
                int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                int pred = f switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) >> 1, 4 => pa <= pb && pa <= pc ? a : pb <= pc ? b : c, _ => throw new Exception("bad filter") };
                cur[i] = (byte)(cur[i] + pred);
            }
            for (int x = 0; x < w; x++)
                pixels[y * w + x] = Rgba.Pack(cur[x * bpp], cur[x * bpp + 1], cur[x * bpp + 2], bpp == 4 ? cur[x * bpp + 3] : (byte)255);
            prev = cur;
        }
        return pixels;
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            c ^= b;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFF;
    }

    public sealed record GifFrame(uint[] Pixels, int DelayCs, int Disposal, int X, int Y, int W, int H);

    /// <summary>
    /// Decodes a GIF (global palette only) into the full canvas as shown after each frame; transparent pixels of
    /// the canvas are 0. Also reports whether a NETSCAPE loop block is present.
    /// </summary>
    public static (List<GifFrame> Frames, int W, int H, bool Loops) Gif(byte[] file)
    {
        Assert.Equal("GIF89a", System.Text.Encoding.ASCII.GetString(file, 0, 6));
        int w = file[6] | file[7] << 8, h = file[8] | file[9] << 8;
        int flags = file[10];
        int pos = 13;
        var palette = new uint[256];
        if ((flags & 0x80) != 0)
        {
            int size = 2 << (flags & 7);
            for (int i = 0; i < size; i++) palette[i] = Rgba.Pack(file[pos + i * 3], file[pos + i * 3 + 1], file[pos + i * 3 + 2], 255);
            pos += size * 3;
        }
        var canvas = new uint[w * h];
        var frames = new List<GifFrame>();
        int delay = 0, disposal = 0, transparentIndex = -1;
        bool loops = false;
        while (true)
        {
            byte b = file[pos++];
            if (b == 0x3B) break;
            if (b == 0x21)
            {
                byte label = file[pos++];
                if (label == 0xF9)
                {
                    int packed = file[pos + 1];
                    disposal = (packed >> 2) & 7;
                    delay = file[pos + 2] | file[pos + 3] << 8;
                    transparentIndex = (packed & 1) != 0 ? file[pos + 4] : -1;
                }
                if (label == 0xFF && System.Text.Encoding.ASCII.GetString(file, pos + 1, 11) == "NETSCAPE2.0") loops = true;
                while (file[pos] != 0) pos += file[pos] + 1; // skip sub-blocks
                pos++;
                continue;
            }
            Assert.Equal(0x2C, b);
            int fx = file[pos] | file[pos + 1] << 8, fy = file[pos + 2] | file[pos + 3] << 8;
            int fw = file[pos + 4] | file[pos + 5] << 8, fh = file[pos + 6] | file[pos + 7] << 8;
            Assert.Equal(0, file[pos + 8] & 0x80); // no local palette
            pos += 9;
            int minCode = file[pos++];
            var data = new MemoryStream();
            while (file[pos] != 0) { data.Write(file, pos + 1, file[pos]); pos += file[pos] + 1; }
            pos++;
            var indices = Lzw(data.ToArray(), minCode, fw * fh);
            for (int y = 0; y < fh; y++)
                for (int x = 0; x < fw; x++)
                {
                    int idx = indices[y * fw + x];
                    if (idx == transparentIndex) continue;
                    canvas[(fy + y) * w + fx + x] = palette[idx];
                }
            frames.Add(new GifFrame((uint[])canvas.Clone(), delay, disposal, fx, fy, fw, fh));
            if (disposal == 2)
                for (int y = 0; y < fh; y++) Array.Clear(canvas, (fy + y) * w + fx, fw);
        }
        return (frames, w, h, loops);
    }

    private static byte[] Lzw(byte[] data, int minCode, int count)
    {
        int clear = 1 << minCode, end = clear + 1;
        var output = new List<byte>(count);
        var prefix = new int[4096];
        var suffix = new byte[4096];
        var length = new int[4096];
        for (int i = 0; i < clear; i++) { suffix[i] = (byte)i; length[i] = 1; prefix[i] = -1; }
        int codeSize = minCode + 1, next = end + 1, old = -1;
        int bitPos = 0;
        byte[] Seq(int code)
        {
            var s = new byte[length[code]];
            for (int i = s.Length - 1; i >= 0; i--) { s[i] = suffix[code]; code = prefix[code]; }
            return s;
        }
        while (true)
        {
            int code = 0;
            for (int i = 0; i < codeSize; i++, bitPos++)
                if ((data[bitPos >> 3] >> (bitPos & 7) & 1) != 0) code |= 1 << i;
            if (code == clear) { codeSize = minCode + 1; next = end + 1; old = -1; continue; }
            if (code == end) break;
            byte[] seq;
            if (old < 0) seq = Seq(code);
            else
            {
                if (code < next) seq = Seq(code);
                else { var o = Seq(old); seq = o.Append(o[0]).ToArray(); }
                if (next < 4096)
                {
                    prefix[next] = old;
                    suffix[next] = seq[0];
                    length[next] = length[old] + 1;
                    next++;
                    if (next == 1 << codeSize && codeSize < 12) codeSize++;
                }
            }
            output.AddRange(seq);
            old = code;
        }
        Assert.Equal(count, output.Count);
        return output.ToArray();
    }
}
