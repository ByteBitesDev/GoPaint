using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.App.Canvas;

/// <summary>
/// Shows a document frame as one RenderingServer canvas item + texture per composite tile, parented to a
/// caller-owned canvas item (which carries the view transform). No nodes per tile.
/// <para>
/// Each tile keeps its last composite on the CPU so a live stroke only re-composites its dirty rectangle
/// (<see cref="RefreshRegion"/>). Bulk refreshes composite tiles in parallel and upload on the main thread.
/// Godot 4 can't update part of a texture, so every refresh uploads the whole 256² tile (≈0.1 ms).
/// </para>
/// </summary>
public sealed class TileDisplay : IDisposable
{
    private sealed class Entry
    {
        public Entry(Rid texture, Rid item) { Texture = texture; Item = item; }
        public Rid Texture { get; }
        public Rid Item { get; }
        public uint[] Pixels { get; } = new uint[Tile.PixelCount];
    }

    private readonly Rid _parent;
    private readonly Dictionary<TileCoord, Entry> _entries = new();
    private readonly CanvasItemMaterial _premulMaterial = new() { BlendMode = CanvasItemMaterial.BlendModeEnum.PremultAlpha };
    private readonly byte[] _bytes = new byte[Tile.PixelCount * 4];
    private RenderingServer.CanvasItemTextureFilter _filter = RenderingServer.CanvasItemTextureFilter.Linear;

    public TileDisplay(Rid parentCanvasItem) => _parent = parentCanvasItem;

    public RenderingServer.CanvasItemTextureFilter Filter
    {
        get => _filter;
        set
        {
            if (_filter == value) return;
            _filter = value;
            foreach (var e in _entries.Values) RenderingServer.CanvasItemSetDefaultTextureFilter(e.Item, value);
        }
    }

    /// <summary>
    /// Grids shown in place of some cels' own (a transform being previewed); every refresh composites with them.
    /// Replace the whole object to change it — it is read from worker threads.
    /// </summary>
    public CelOverrides? Overrides { get; set; }

    /// <summary>Drops all tiles and re-composites every canvas tile of <paramref name="frame"/>.</summary>
    public void Rebuild(Document doc, int frame)
    {
        Clear();
        RefreshMany(doc, frame, doc.CanvasTiles);
    }

    /// <summary>Fully re-composites the given tiles (in parallel) and uploads them. Tiles off-canvas are skipped.</summary>
    public void RefreshMany(Document doc, int frame, IEnumerable<TileCoord> coords)
    {
        var targets = new List<(TileCoord Coord, Entry Entry)>();
        foreach (var coord in coords)
            if (GetOrCreateEntry(doc, coord) is { } e) targets.Add((coord, e));

        long t0 = Dev.DevStats.Start();
        if (targets.Count > 1)
        {
            var overrides = Overrides;
            Parallel.For(0, targets.Count, i => FrameCompositor.CompositeTile(doc, frame, targets[i].Coord, targets[i].Entry.Pixels, overrides: overrides));
        }
        else if (targets.Count == 1)
            FrameCompositor.CompositeTile(doc, frame, targets[0].Coord, targets[0].Entry.Pixels, overrides: Overrides);
        Dev.DevStats.Stop("tiles.compositeMany", t0);

        foreach (var (_, e) in targets) Upload(e);
    }

    /// <summary>Re-composites only <paramref name="localRect"/> of one tile for a live stroke, then uploads it.</summary>
    public void RefreshRegion(Document doc, TileCoord coord, PixelRect localRect, PreviewCompositor preview)
    {
        if (localRect.IsEmpty || !_entries.TryGetValue(coord, out var e)) return;
        long t0 = Dev.DevStats.Start();
        preview.CompositeRegion(coord, localRect, e.Pixels);
        Dev.DevStats.Stop("tile.compositeRegion", t0);
        Upload(e);
    }

    private Entry? GetOrCreateEntry(Document doc, TileCoord coord)
    {
        if (_entries.TryGetValue(coord, out var existing)) return existing;
        var visible = coord.PixelBounds.Intersect(doc.Bounds);
        if (visible.IsEmpty) return null;

        var texture = RenderingServer.Texture2DCreate(
            Image.CreateEmpty(Tile.Size, Tile.Size, false, Image.Format.Rgba8));
        var item = RenderingServer.CanvasItemCreate();
        RenderingServer.CanvasItemSetParent(item, _parent);
        RenderingServer.CanvasItemSetMaterial(item, _premulMaterial.GetRid());
        RenderingServer.CanvasItemSetDefaultTextureFilter(item, _filter);

        // Draw only the part of the tile inside the canvas so edge tiles don't overhang.
        var dest = new Rect2(visible.X, visible.Y, visible.Width, visible.Height);
        var src = new Rect2(visible.X - coord.X * Tile.Size, visible.Y - coord.Y * Tile.Size, visible.Width, visible.Height);
        RenderingServer.CanvasItemAddTextureRectRegion(item, dest, texture, src);

        var entry = new Entry(texture, item);
        _entries[coord] = entry;
        return entry;
    }

    private void Upload(Entry e)
    {
        long t0 = Dev.DevStats.Start();
        Buffer.BlockCopy(e.Pixels, 0, _bytes, 0, _bytes.Length);
        // A fresh Image per upload: RenderingServer may queue the call for the render thread holding a
        // reference to the Image, so reusing one Image could overwrite pixels before they're uploaded.
        var image = Image.CreateFromData(Tile.Size, Tile.Size, false, Image.Format.Rgba8, _bytes);
        RenderingServer.Texture2DUpdate(e.Texture, image, 0);
        Dev.DevStats.Stop("tile.upload", t0);
    }

    public void Clear()
    {
        foreach (var e in _entries.Values)
        {
            RenderingServer.FreeRid(e.Item);
            RenderingServer.FreeRid(e.Texture);
        }
        _entries.Clear();
    }

    public void Dispose()
    {
        Clear();
        _premulMaterial.Dispose();
    }
}
