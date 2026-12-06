using System.Buffers.Binary;
using System.IO.Compression;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Export;

/// <summary>
/// Streams an animated PNG (APNG) that loops forever: full colour, with or without alpha, lossless — the PNG
/// encoder's filtering and compression per frame. The first frame is the default image (<c>IDAT</c>), so viewers
/// without APNG support show it as a still. Later frames store only the rectangle that changed, replacing those pixels
/// (blend "source", dispose "none"), which is right with transparency too. Delays are in document frames over the
/// frame rate, so they are exact. The frame count in <c>acTL</c> is patched in by <see cref="Finish"/>: the stream
/// must be seekable.
/// </summary>
public sealed class ApngWriter
{
    private static readonly byte[] Signature = { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A };

    private readonly Stream _s;
    private readonly int _w, _h, _bpp, _fps;
    private readonly CompressionLevel _level;
    private readonly long _actlPos;
    private uint[]? _shown;
    private int _frames, _sequence;

    /// <param name="alpha">Store RGBA (else RGB: every pixel must be opaque).</param>
    /// <param name="fps">Frame rate the delays given to <see cref="AddFrame"/> are counted in.</param>
    public ApngWriter(Stream stream, int width, int height, bool alpha, int fps, CompressionLevel level = CompressionLevel.Optimal)
    {
        if (!stream.CanSeek) throw new ArgumentException("APNG needs a seekable stream.", nameof(stream));
        if (width <= 0 || height <= 0) throw new ArgumentException("Bad image size.");
        _s = stream;
        (_w, _h, _bpp, _fps, _level) = (width, height, alpha ? 4 : 3, Math.Clamp(fps, 1, 65535), level);

        _s.Write(Signature);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = (byte)(alpha ? 6 : 2);
        PngWriter.WriteChunk(_s, "IHDR", header);
        _actlPos = _s.Position;
        PngWriter.WriteChunk(_s, "acTL", ActlData(1)); // frame count patched in by Finish
    }

    /// <summary>Adds a frame (straight RGBA, width × height) shown for <paramref name="frames"/> document frames.</summary>
    public void AddFrame(ReadOnlySpan<uint> straight, int frames)
    {
        var rect = new PixelRect(0, 0, _w, _h);
        if (_shown is null) _shown = straight[..(_w * _h)].ToArray();
        else
        {
            rect = ChangedRect(straight);
            if (rect.IsEmpty) rect = new PixelRect(0, 0, 1, 1); // nothing changed: one unchanged pixel carries the delay
            for (int y = rect.Y; y < rect.Bottom; y++)
                straight.Slice(y * _w + rect.X, rect.Width).CopyTo(_shown.AsSpan(y * _w + rect.X, rect.Width));
        }

        var fctl = new byte[26];
        BinaryPrimitives.WriteInt32BigEndian(fctl.AsSpan(0), _sequence++);
        BinaryPrimitives.WriteInt32BigEndian(fctl.AsSpan(4), rect.Width);
        BinaryPrimitives.WriteInt32BigEndian(fctl.AsSpan(8), rect.Height);
        BinaryPrimitives.WriteInt32BigEndian(fctl.AsSpan(12), rect.X);
        BinaryPrimitives.WriteInt32BigEndian(fctl.AsSpan(16), rect.Y);
        BinaryPrimitives.WriteUInt16BigEndian(fctl.AsSpan(20), (ushort)Math.Clamp(frames, 1, 65535));
        BinaryPrimitives.WriteUInt16BigEndian(fctl.AsSpan(22), (ushort)_fps);
        fctl[24] = 0; // dispose: none
        fctl[25] = 0; // blend: source (the rectangle replaces what was there, alpha included)
        PngWriter.WriteChunk(_s, "fcTL", fctl);

        var data = PngWriter.Compress(_shown, _w, rect, _bpp, _level);
        if (_frames == 0) PngWriter.WriteChunk(_s, "IDAT", data);
        else
        {
            var fdat = new byte[4 + data.Length];
            BinaryPrimitives.WriteInt32BigEndian(fdat, _sequence++);
            data.CopyTo(fdat, 4);
            PngWriter.WriteChunk(_s, "fdAT", fdat);
        }
        _frames++;
    }

    /// <summary>Writes the end and the real frame count. The stream is left open.</summary>
    public void Finish()
    {
        if (_frames == 0) throw new InvalidOperationException("An APNG needs at least one frame.");
        PngWriter.WriteChunk(_s, "IEND", ReadOnlySpan<byte>.Empty);
        long end = _s.Position;
        _s.Position = _actlPos;
        PngWriter.WriteChunk(_s, "acTL", ActlData(_frames));
        _s.Position = end;
    }

    private static byte[] ActlData(int frames)
    {
        var d = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(d, frames);
        BinaryPrimitives.WriteInt32BigEndian(d.AsSpan(4), 0); // loop forever
        return d;
    }

    private PixelRect ChangedRect(ReadOnlySpan<uint> straight)
    {
        int x0 = _w, y0 = _h, x1 = 0, y1 = 0;
        for (int y = 0; y < _h; y++)
        {
            var a = straight.Slice(y * _w, _w);
            var b = _shown.AsSpan(y * _w, _w);
            if (a.SequenceEqual(b)) continue;
            int l = 0, r = _w - 1;
            while (a[l] == b[l]) l++;
            while (a[r] == b[r]) r--;
            x0 = Math.Min(x0, l);
            x1 = Math.Max(x1, r + 1);
            if (y < y0) y0 = y;
            y1 = y + 1;
        }
        return PixelRect.FromEdges(x0, y0, x1, y1);
    }
}
