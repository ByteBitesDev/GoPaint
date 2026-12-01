using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.Core.IO;

/// <summary>A <c>.gopaint</c> file that can't be read: corrupt, truncated, not a Gopaint file, or from a newer version.</summary>
public sealed class GopaintFormatException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Reads and writes <c>.gopaint</c> project files: a zip holding
/// <list type="bullet">
/// <item><c>manifest.json</c> — canvas, fps, length, id counters and the layer <b>tree</b> (bottom first): per layer
/// its kind (<c>raster</c> or <c>group</c>), settings, and for raster layers cels (each a list of
/// <c>[tileX, tileY, tileRef]</c>) and exposure keys; a group has <c>children</c> (bottom first) instead.</item>
/// <item><c>tiles.bin</c> (stored, not zipped) — every distinct tile once: a header, an index of (offset, length)
/// and one raw-Deflate blob of premultiplied RGBA8 pixels per tile. Tiles shared copy-on-write between cels are
/// written once and shared again after loading. Blobs compress and decompress in parallel.</item>
/// <item>Optional extra entries (e.g. <c>thumbnail.png</c>) that loading ignores.</item>
/// </list>
/// Readers refuse a newer <c>version</c> and ignore unknown JSON fields.
/// </summary>
public static class GopaintFile
{
    public const string Extension = ".gopaint";
    private const string ManifestEntry = "manifest.json";
    private const string TilesEntry = "tiles.bin";
    private static readonly byte[] TilesMagic = "GPTL"u8.ToArray();
    private const int TilesVersion = 1;
    private const int TileBytes = Tile.PixelCount * 4;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // ---------------------------------------------------------------- manifest DTOs

    private sealed class ManifestDto
    {
        public string Format { get; set; } = "gopaint";
        public int Version { get; set; }
        public CanvasDto Canvas { get; set; } = new();
        public int Fps { get; set; }
        public int FrameCount { get; set; }
        public int NextLayerId { get; set; }
        public int NextCelId { get; set; }
        public List<LayerDto> Layers { get; set; } = new();
    }

    private sealed class CanvasDto
    {
        public int Width { get; set; }
        public int Height { get; set; }
    }

    private sealed class LayerDto
    {
        public int Id { get; set; }
        public string Kind { get; set; } = "raster";
        public string Name { get; set; } = "";
        public bool Visible { get; set; } = true;
        public float Opacity { get; set; } = 1f;
        public string Blend { get; set; } = nameof(BlendMode.Normal);
        public bool AlphaLock { get; set; }
        public bool Clip { get; set; }
        public List<CelDto>? Cels { get; set; }
        public List<KeyDto>? Keys { get; set; }
        public List<LayerDto>? Children { get; set; }
    }

    private sealed class CelDto
    {
        public int Id { get; set; }
        /// <summary>[tileX, tileY, tileRef] triples.</summary>
        public List<int[]> Tiles { get; set; } = new();
    }

    private sealed class KeyDto
    {
        public int Frame { get; set; }
        public int? Cel { get; set; }
    }

    // ---------------------------------------------------------------- save

    /// <summary>
    /// Writes <paramref name="snapshot"/> to <paramref name="path"/> atomically: into <c>path.tmp</c> first, then
    /// moved over the target, so a failed save never damages an existing file.
    /// </summary>
    public static void SaveToPath(string path, DocumentSnapshot snapshot, IReadOnlyDictionary<string, byte[]>? extras = null)
    {
        string tmp = path + ".tmp";
        try
        {
            using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                Save(file, snapshot, extras);
                file.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    public static void Save(Stream stream, DocumentSnapshot snapshot, IReadOnlyDictionary<string, byte[]>? extras = null)
    {
        // Every distinct tile once, in first-seen order.
        var tileIds = new Dictionary<Tile, int>(ReferenceEqualityComparer.Instance);
        var tiles = new List<Tile>();
        int Ref(Tile t)
        {
            if (!tileIds.TryGetValue(t, out int id)) { tileIds[t] = id = tiles.Count; tiles.Add(t); }
            return id;
        }

        var manifest = new ManifestDto
        {
            Version = CoreInfo.FileFormatVersion,
            Canvas = new CanvasDto { Width = snapshot.Width, Height = snapshot.Height },
            Fps = snapshot.Fps,
            FrameCount = snapshot.FrameCount,
            NextLayerId = snapshot.NextLayerId,
            NextCelId = snapshot.NextCelId,
            Layers = snapshot.Layers.Select(l => ToDto(l, Ref)).ToList(),
        };

        var blobs = new byte[tiles.Count][];
        Parallel.For(0, tiles.Count, i => blobs[i] = Compress(tiles[i]));

        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        using (var m = zip.CreateEntry(ManifestEntry, CompressionLevel.Optimal).Open())
            JsonSerializer.Serialize(m, manifest, Json);
        using (var t = zip.CreateEntry(TilesEntry, CompressionLevel.NoCompression).Open())
            WriteTiles(t, blobs);
        if (extras is not null)
            foreach (var (name, bytes) in extras)
            {
                if (name is ManifestEntry or TilesEntry) throw new ArgumentException($"'{name}' is reserved.", nameof(extras));
                using var e = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                e.Write(bytes);
            }
    }

    private static LayerDto ToDto(DocumentSnapshot.LayerSnap l, Func<Tile, int> tileRef) => new()
    {
        Id = l.Id,
        Kind = l.Kind,
        Name = l.Properties.Name,
        Visible = l.Properties.Visible,
        Opacity = l.Properties.Opacity,
        Blend = l.Properties.BlendMode.ToString(),
        AlphaLock = l.Properties.AlphaLock,
        Clip = l.Properties.ClipToBelow,
        Cels = l.Children is not null ? null : l.Cels.Select(c => new CelDto
        {
            Id = c.Id,
            Tiles = c.Tiles.OrderBy(t => t.Coord.Y).ThenBy(t => t.Coord.X)
                .Select(t => new[] { t.Coord.X, t.Coord.Y, tileRef(t.Tile) }).ToList(),
        }).ToList(),
        Keys = l.Children is not null ? null : l.Keys.Select(k => new KeyDto { Frame = k.Key, Cel = k.Value?.Value }).ToList(),
        Children = l.Children?.Select(c => ToDto(c, tileRef)).ToList(),
    };

    private static byte[] Compress(Tile tile)
    {
        using var ms = new MemoryStream(TileBytes / 4);
        using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(MemoryMarshal.AsBytes(tile.Pixels));
        return ms.ToArray();
    }

    private static void WriteTiles(Stream s, byte[][] blobs)
    {
        using var w = new BinaryWriter(s);
        w.Write(TilesMagic);
        w.Write(TilesVersion);
        w.Write(blobs.Length);
        long offset = 0;
        foreach (var b in blobs) { w.Write(offset); w.Write(b.Length); offset += b.Length; }
        foreach (var b in blobs) w.Write(b);
    }

    // ---------------------------------------------------------------- load

    public static Document LoadFromPath(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return Load(file);
    }

    /// <summary>Reads a document. Throws <see cref="GopaintFormatException"/> for anything it can't read.</summary>
    public static Document Load(Stream stream)
    {
        try
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            var manifestEntry = zip.GetEntry(ManifestEntry) ?? throw new GopaintFormatException("Not a Gopaint file (no manifest).");
            ManifestDto manifest;
            using (var m = manifestEntry.Open())
                manifest = JsonSerializer.Deserialize<ManifestDto>(m, Json) ?? throw new GopaintFormatException("Empty manifest.");
            if (manifest.Format != "gopaint") throw new GopaintFormatException("Not a Gopaint file.");
            if (manifest.Version > CoreInfo.FileFormatVersion)
                throw new GopaintFormatException($"This file was saved by a newer Gopaint (format {manifest.Version}); this version reads up to {CoreInfo.FileFormatVersion}.");
            if (manifest.Version < 1) throw new GopaintFormatException($"Unknown format version {manifest.Version}.");

            var tilesEntry = zip.GetEntry(TilesEntry) ?? throw new GopaintFormatException("The file has no tile data.");
            Tile[] tiles;
            using (var t = tilesEntry.Open()) tiles = ReadTiles(t);
            return Build(manifest, tiles);
        }
        catch (GopaintFormatException) { throw; }
        catch (AggregateException ae) // from the parallel tile decompression
        {
            var inner = ae.Flatten().InnerExceptions[0];
            throw inner as GopaintFormatException ?? new GopaintFormatException($"The file is damaged or incomplete ({inner.Message}).", inner);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or EndOfStreamException or IOException
                                   or ArgumentException or InvalidOperationException or KeyNotFoundException or NotSupportedException)
        {
            throw new GopaintFormatException($"The file is damaged or incomplete ({ex.Message}).", ex);
        }
    }

    private static Tile[] ReadTiles(Stream s)
    {
        byte[] bytes;
        using (var all = new MemoryStream())
        {
            s.CopyTo(all);
            bytes = all.ToArray();
        }
        using var r = new BinaryReader(new MemoryStream(bytes));
        if (!r.ReadBytes(4).AsSpan().SequenceEqual(TilesMagic)) throw new GopaintFormatException("Bad tile data header.");
        if (r.ReadInt32() > TilesVersion) throw new GopaintFormatException("Tile data from a newer version.");
        int count = r.ReadInt32();
        if (count < 0 || count > 10_000_000) throw new GopaintFormatException("Bad tile count.");
        var index = new (long Offset, int Length)[count];
        for (int i = 0; i < count; i++) index[i] = (r.ReadInt64(), r.ReadInt32());
        long blobStart = r.BaseStream.Position;
        foreach (var (offset, length) in index)
            if (offset < 0 || length < 0 || blobStart + offset + length > bytes.Length) throw new GopaintFormatException("Tile data is truncated.");

        var tiles = new Tile[count];
        Parallel.For(0, count, i =>
        {
            var (offset, length) = index[i];
            var pixels = new uint[Tile.PixelCount];
            using var inflate = new DeflateStream(new MemoryStream(bytes, (int)(blobStart + offset), length), CompressionMode.Decompress);
            inflate.ReadExactly(MemoryMarshal.AsBytes(pixels.AsSpan()));
            tiles[i] = Tile.FromPixels(pixels);
        });
        return tiles;
    }

    private static Document Build(ManifestDto m, Tile[] tiles)
    {
        if (m.Canvas.Width <= 0 || m.Canvas.Height <= 0 || m.Fps <= 0 || m.FrameCount <= 0)
            throw new GopaintFormatException("Bad canvas size, frame rate or length.");
        var doc = new Document(m.Canvas.Width, m.Canvas.Height, m.Fps, m.FrameCount);
        int maxLayer = 0, maxCel = 0;
        var layerIds = new HashSet<int>();
        var celIds = new HashSet<int>();
        foreach (var dto in m.Layers) AddLayer(doc, null, dto, tiles, layerIds, celIds, depth: 0);
        if (layerIds.Count > 0) maxLayer = layerIds.Max();
        if (celIds.Count > 0) maxCel = celIds.Max();
        doc.NextLayerIdValue = Math.Max(m.NextLayerId, maxLayer + 1);
        doc.NextCelIdValue = Math.Max(m.NextCelId, maxCel + 1);
        return doc;
    }

    private const int MaxGroupDepth = 64;

    private static void AddLayer(Document doc, GroupLayer? parent, LayerDto dto, Tile[] tiles, HashSet<int> layerIds, HashSet<int> celIds, int depth)
    {
        if (!layerIds.Add(dto.Id)) throw new GopaintFormatException($"Layer id {dto.Id} is used twice.");
        if (!Enum.TryParse<BlendMode>(dto.Blend, ignoreCase: true, out var blend) || !Enum.IsDefined(blend))
            throw new GopaintFormatException($"Layer '{dto.Name}' uses an unknown blend mode '{dto.Blend}'.");
        var properties = new LayerProperties(dto.Name, dto.Visible, dto.Opacity, blend, dto.AlphaLock, dto.Clip);
        switch (dto.Kind)
        {
            case "raster":
                var raster = BuildRaster(dto, tiles, celIds);
                raster.Apply(properties);
                doc.InsertLayer(parent, doc.ChildrenOf(parent).Count, raster);
                break;
            case "group":
                if (depth >= MaxGroupDepth) throw new GopaintFormatException("Groups are nested too deeply.");
                var group = new GroupLayer(new LayerId(dto.Id), dto.Name);
                group.Apply(properties);
                doc.InsertLayer(parent, doc.ChildrenOf(parent).Count, group);
                foreach (var child in dto.Children ?? new List<LayerDto>()) AddLayer(doc, group, child, tiles, layerIds, celIds, depth + 1);
                break;
            default:
                throw new GopaintFormatException($"Layer '{dto.Name}' is of a kind this version can't open ('{dto.Kind}').");
        }
    }

    private static RasterLayer BuildRaster(LayerDto dto, Tile[] tiles, HashSet<int> celIds)
    {
        var layer = new RasterLayer(new LayerId(dto.Id), dto.Name);
        foreach (var c in dto.Cels ?? new List<CelDto>())
        {
            if (!celIds.Add(c.Id)) throw new GopaintFormatException($"Cel id {c.Id} is used twice.");
            var grid = new SparseTileGrid();
            foreach (var t in c.Tiles)
            {
                if (t.Length != 3 || t[2] < 0 || t[2] >= tiles.Length) throw new GopaintFormatException("Bad tile reference.");
                grid.SetTile(new TileCoord(t[0], t[1]), tiles[t[2]]);
            }
            layer.Track.AddCel(new RasterCel(new CelId(c.Id), grid));
        }
        foreach (var k in dto.Keys ?? new List<KeyDto>())
        {
            if (k.Frame < 0) throw new GopaintFormatException("Negative key frame.");
            layer.Track.SetKey(k.Frame, k.Cel is { } id ? new CelId(id) : null); // throws if the cel isn't in the library
        }
        return layer;
    }
}
