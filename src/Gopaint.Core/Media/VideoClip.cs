using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Media;

/// <summary>Turns one encoded video frame (e.g. JPEG) into straight RGBA pixels. The App registers one (<see cref="VideoClip.Decoder"/>).</summary>
public interface IFrameDecoder
{
    /// <summary>Decoded straight RGBA (<see cref="Rgba.Pack"/> layout, row-major), or null if the bytes can't be read.</summary>
    (uint[] Pixels, int Width, int Height)? Decode(byte[] data);
}

/// <summary>
/// Embedded footage: frames kept <b>encoded</b> (JPEG from the App, or <see cref="RawFrameCodec"/>) in memory and in
/// the file, decoded on demand — a decoded 1080p frame is ~10 MB, so a clip can't live as tiles. One clip frame shows
/// for <see cref="Step"/> document frames (1 = on ones, 2 = on twos).
/// <para>
/// <see cref="GridAt"/> places a frame on the canvas: scaled to fit (bilinear), centred, opaque, letterboxed with
/// transparency. Grids are cached (small LRU), so asking for the same frame again returns the same grid object —
/// which is how <see cref="Model.ExposureSnapshot"/> sees a repeated frame as a hold. Thread-safe; frames can be
/// decoded ahead with <see cref="Prefetch"/>. The bytes are immutable and may be shared by several clips
/// (<see cref="CloneShared"/>), each with its own cache.
/// </para>
/// </summary>
public sealed class VideoClip
{
    private const int CacheSize = 12;

    private readonly byte[][] _frames;
    private readonly Dictionary<int, SparseTileGrid> _cache = new();
    private readonly LinkedList<int> _lru = new();
    private readonly Dictionary<int, Task<SparseTileGrid>> _inFlight = new();
    private readonly object _lock = new();

    /// <param name="frames">Encoded frames, all <paramref name="frameWidth"/> × <paramref name="frameHeight"/>.</param>
    /// <param name="canvasWidth">Canvas the clip is placed on (the document's size).</param>
    /// <param name="placement">Where frames land; null = scaled to fit the canvas and centred.</param>
    public VideoClip(IReadOnlyList<byte[]> frames, int frameWidth, int frameHeight, int canvasWidth, int canvasHeight,
        int step = 1, double sourceFps = 0, PixelRect? placement = null)
    {
        if (frames.Count == 0) throw new ArgumentException("A clip needs at least one frame.", nameof(frames));
        if (frameWidth <= 0 || frameHeight <= 0 || canvasWidth <= 0 || canvasHeight <= 0) throw new ArgumentException("Bad size.");
        _frames = frames.ToArray();
        FrameWidth = frameWidth;
        FrameHeight = frameHeight;
        CanvasWidth = canvasWidth;
        CanvasHeight = canvasHeight;
        Step = Math.Max(1, step);
        SourceFps = sourceFps;
        double scale = Math.Min((double)canvasWidth / frameWidth, (double)canvasHeight / frameHeight);
        int w = Math.Max(1, (int)Math.Round(frameWidth * scale)), h = Math.Max(1, (int)Math.Round(frameHeight * scale));
        FitPlacement = new PixelRect((canvasWidth - w) / 2, (canvasHeight - h) / 2, w, h);
        Placement = placement is { IsEmpty: false } p ? p : FitPlacement;
    }

    /// <summary>Decoder for frames that aren't <see cref="RawFrameCodec"/> (JPEG): set by the App at startup.</summary>
    public static IFrameDecoder? Decoder { get; set; }

    public IReadOnlyList<byte[]> Frames => _frames;
    public int FrameCount => _frames.Length;
    public int FrameWidth { get; }
    public int FrameHeight { get; }
    public int CanvasWidth { get; }
    public int CanvasHeight { get; }
    public int Step { get; }
    /// <summary>Frame rate of the source, for information (frames were resampled to the document's rate on import).</summary>
    public double SourceFps { get; }
    /// <summary>Where the frames land on the canvas (may reach outside it after a crop).</summary>
    public PixelRect Placement { get; }
    /// <summary>The default placement: scaled to fit the canvas, centred.</summary>
    public PixelRect FitPlacement { get; }
    public bool IsFitPlacement => Placement == FitPlacement;
    /// <summary>Document frames the clip covers: <see cref="FrameCount"/> × <see cref="Step"/>.</summary>
    public int Span => FrameCount * Step;

    /// <summary>The same frames (shared bytes) with an empty cache of its own.</summary>
    public VideoClip CloneShared() => new(_frames, FrameWidth, FrameHeight, CanvasWidth, CanvasHeight, Step, SourceFps, Placement);

    /// <summary>The same frames (shared bytes) on a canvas of a new size, landing at <paramref name="placement"/>.</summary>
    public VideoClip WithCanvas(int canvasWidth, int canvasHeight, PixelRect placement) =>
        new(_frames, FrameWidth, FrameHeight, canvasWidth, canvasHeight, Step, SourceFps, placement);

    /// <summary>Frame <paramref name="index"/> on the canvas (frozen tiles; empty if it can't be decoded).</summary>
    public SparseTileGrid GridAt(int index)
    {
        if ((uint)index >= (uint)_frames.Length) throw new ArgumentOutOfRangeException(nameof(index));
        Task<SparseTileGrid>? task;
        lock (_lock)
        {
            if (_cache.TryGetValue(index, out var cached))
            {
                Touch(index);
                return cached;
            }
            _inFlight.TryGetValue(index, out task);
        }
        // Decode outside the lock (a prefetch already decoding it is waited for instead).
        var result = task is not null ? task.GetAwaiter().GetResult() : Build(index);
        lock (_lock)
        {
            if (_cache.TryGetValue(index, out var raced)) { Touch(index); return raced; }
            Remember(index, result);
            return result;
        }
    }

    /// <summary>Starts decoding <paramref name="indices"/> on the thread pool (those not cached or already decoding).</summary>
    public void Prefetch(IEnumerable<int> indices)
    {
        lock (_lock)
        {
            foreach (int i in indices)
            {
                if ((uint)i >= (uint)_frames.Length || _cache.ContainsKey(i) || _inFlight.ContainsKey(i)) continue;
                int index = i;
                _inFlight[index] = Task.Run(() =>
                {
                    var grid = Build(index);
                    lock (_lock)
                    {
                        _inFlight.Remove(index);
                        if (!_cache.ContainsKey(index)) Remember(index, grid);
                    }
                    return grid;
                });
            }
        }
    }

    /// <summary>Decoded frames currently cached (tests, stats).</summary>
    public int CachedCount { get { lock (_lock) return _cache.Count; } }

    private void Touch(int index)
    {
        _lru.Remove(index);
        _lru.AddFirst(index);
    }

    private void Remember(int index, SparseTileGrid grid)
    {
        _cache[index] = grid;
        _lru.Remove(index);
        _lru.AddFirst(index);
        while (_lru.Count > CacheSize)
        {
            _cache.Remove(_lru.Last!.Value);
            _lru.RemoveLast();
        }
    }

    private SparseTileGrid Build(int index)
    {
        var grid = new SparseTileGrid();
        var data = _frames[index];
        var decoded = RawFrameCodec.IsRaw(data) ? RawFrameCodec.Decode(data) : Decoder?.Decode(data);
        if (decoded is not { } frame || frame.Width <= 0 || frame.Height <= 0) return grid;
        Place(frame.Pixels, frame.Width, frame.Height, grid);
        return grid;
    }

    /// <summary>Scales the frame (bilinear) into <see cref="Placement"/>, opaque, as frozen tiles.</summary>
    private void Place(uint[] src, int sw, int sh, SparseTileGrid grid)
    {
        var rect = Placement;
        var coords = rect.CoveredTiles().ToArray();
        var tiles = new Tile[coords.Length];
        double sx = (double)sw / rect.Width, sy = (double)sh / rect.Height;
        Parallel.For(0, coords.Length, t =>
        {
            var coord = coords[t];
            var tile = new Tile();
            var px = tile.WritablePixels;
            var area = coord.PixelBounds.Intersect(rect);
            for (int y = area.Y; y < area.Bottom; y++)
            {
                double fy = (y - rect.Y + 0.5) * sy - 0.5;
                int y0 = Math.Clamp((int)Math.Floor(fy), 0, sh - 1), y1 = Math.Min(y0 + 1, sh - 1);
                uint wy = (uint)Math.Clamp((int)Math.Round((fy - Math.Floor(fy)) * 256), 0, 256);
                if (fy < 0) wy = 0;
                int row = (y - coord.Y * Tile.Size) * Tile.Size - coord.X * Tile.Size;
                for (int x = area.X; x < area.Right; x++)
                {
                    double fx = (x - rect.X + 0.5) * sx - 0.5;
                    int x0 = Math.Clamp((int)Math.Floor(fx), 0, sw - 1), x1 = Math.Min(x0 + 1, sw - 1);
                    uint wx = (uint)Math.Clamp((int)Math.Round((fx - Math.Floor(fx)) * 256), 0, 256);
                    if (fx < 0) wx = 0;
                    px[row + x] = Bilinear(src[y0 * sw + x0], src[y0 * sw + x1], src[y1 * sw + x0], src[y1 * sw + x1], wx, wy);
                }
            }
            tiles[t] = tile;
        });
        for (int i = 0; i < coords.Length; i++) grid.SetTile(coords[i], tiles[i]);
    }

    private static uint Bilinear(uint a, uint b, uint c, uint d, uint wx, uint wy)
    {
        if (wx == 0 && wy == 0) return a | 0xFF000000u;
        uint Ch(int shift)
        {
            uint ca = (a >> shift) & 0xFF, cb = (b >> shift) & 0xFF, cc = (c >> shift) & 0xFF, cd = (d >> shift) & 0xFF;
            uint top = ca * (256 - wx) + cb * wx, bottom = cc * (256 - wx) + cd * wx;
            return (top * (256 - wy) + bottom * wy + 32768) >> 16;
        }
        return Ch(0) | Ch(8) << 8 | Ch(16) << 16 | 0xFF000000u;
    }
}

/// <summary>
/// Lossless frame encoding Core can decode by itself: "GPRF", width, height, then deflated RGBA. Used by tests and as
/// a fallback; the App normally stores JPEG.
/// </summary>
public static class RawFrameCodec
{
    private static readonly byte[] Magic = "GPRF"u8.ToArray();

    public static bool IsRaw(byte[] data) => data.Length >= 12 && data.AsSpan(0, 4).SequenceEqual(Magic);

    public static byte[] Encode(ReadOnlySpan<uint> straight, int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write(Magic);
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(header, width);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], height);
        ms.Write(header);
        using (var z = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            z.Write(MemoryMarshal.AsBytes(straight[..(width * height)]));
        return ms.ToArray();
    }

    public static (uint[] Pixels, int Width, int Height) Decode(byte[] data)
    {
        int w = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4)), h = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8));
        if (w <= 0 || h <= 0 || (long)w * h > 1 << 26) throw new InvalidDataException("Bad raw frame size.");
        var pixels = new uint[w * h];
        using var z = new DeflateStream(new MemoryStream(data, 12, data.Length - 12), CompressionMode.Decompress);
        z.ReadExactly(MemoryMarshal.AsBytes(pixels.AsSpan()));
        return (pixels, w, h);
    }
}
