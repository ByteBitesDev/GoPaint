using Gopaint.Core.History;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>
/// Changes the canvas to <c>rect</c> (in current canvas pixels: inside it to crop, reaching outside to grow) for every
/// layer and frame — Crop, Image → Canvas size, Trim to content. Content is re-tiled so the new canvas starts at (0, 0);
/// pixels outside it are dropped (shifts by whole tiles share the tiles). Video footage keeps its place on screen
/// (its placement moves with the content). Grids and layers keep their identity; undo swaps the tile sets back.
/// </summary>
public sealed class ResizeCanvasCommand : ICommand
{
    private sealed record GridSwap(SparseTileGrid Grid, Dictionary<TileCoord, Tile> Before, Dictionary<TileCoord, Tile> After);
    private sealed record VideoSwap(VideoLayer Layer, Media.VideoClip Before, Media.VideoClip After);

    private readonly Document _doc;
    private readonly int _oldWidth, _oldHeight, _newWidth, _newHeight, _dx, _dy;
    private readonly GridSwap[] _grids;
    private readonly VideoSwap[] _videos;

    private ResizeCanvasCommand(Document doc, PixelRect rect, string name, GridSwap[] grids, VideoSwap[] videos, long bytes)
    {
        _doc = doc;
        _oldWidth = doc.Width;
        _oldHeight = doc.Height;
        _newWidth = rect.Width;
        _newHeight = rect.Height;
        _dx = -rect.X;
        _dy = -rect.Y;
        _grids = grids;
        _videos = videos;
        Name = name;
        MemoryBytes = bytes;
    }

    public string Name { get; }
    public long MemoryBytes { get; }

    /// <summary>Largest canvas side allowed (export and GPU textures get unhappy beyond).</summary>
    public const int MaxSide = 16384;

    /// <summary>
    /// Builds the command without touching the document; null when <paramref name="rect"/> is the current canvas.
    /// Throws for an empty or oversized rectangle.
    /// </summary>
    public static ResizeCanvasCommand? Create(Document doc, PixelRect rect, string name = "Canvas size")
    {
        if (rect.IsEmpty) throw new ArgumentException("The canvas can't be empty.", nameof(rect));
        if (rect.Width > MaxSide || rect.Height > MaxSide) throw new ArgumentException($"The canvas can be at most {MaxSide} px a side.", nameof(rect));
        if (rect == doc.Bounds) return null;

        var clip = new PixelRect(0, 0, rect.Width, rect.Height);
        var grids = doc.AllLayers.OfType<RasterLayer>().SelectMany(l => l.Track.Library.Values).Select(c => c.Grid)
            .Distinct(ReferenceEqualityComparer.Instance).Cast<SparseTileGrid>().ToArray();
        var swaps = new GridSwap[grids.Length];
        var bytes = new long[grids.Length];
        Parallel.For(0, grids.Length, i =>
        {
            var g = grids[i];
            swaps[i] = new GridSwap(g, g.CaptureAll(), g.Shifted(-rect.X, -rect.Y, clip, out bytes[i]));
        });

        var videos = doc.AllLayers.OfType<VideoLayer>().Select(v =>
        {
            var p = v.Clip.Placement;
            return new VideoSwap(v, v.Clip, v.Clip.WithCanvas(rect.Width, rect.Height, new PixelRect(p.X - rect.X, p.Y - rect.Y, p.Width, p.Height)));
        }).ToArray();
        return new ResizeCanvasCommand(doc, rect, name, swaps, videos, bytes.Sum());
    }

    /// <summary>
    /// Bounds of everything on the canvas over all frames: every raster drawing (hidden layers too, so trimming never
    /// cuts something that's merely switched off) and video footage, cut to the canvas. Empty when there's nothing.
    /// </summary>
    public static PixelRect ContentBounds(Document doc)
    {
        var cels = doc.AllLayers.OfType<RasterLayer>().SelectMany(l => l.Track.Library.Values).ToArray();
        var rects = new PixelRect[cels.Length];
        Parallel.For(0, cels.Length, i => rects[i] = cels[i].Grid.ContentBounds());
        var r = default(PixelRect);
        foreach (var c in rects) r = r.Union(c);
        foreach (var v in doc.AllLayers.OfType<VideoLayer>()) r = r.Union(v.Clip.Placement);
        return r.Intersect(doc.Bounds);
    }

    public void Do()
    {
        foreach (var s in _grids) s.Grid.ReplaceAll(s.After);
        foreach (var v in _videos) v.Layer.Clip = v.After;
        _doc.Width = _newWidth;
        _doc.Height = _newHeight;
        _doc.RaiseCanvasResized(new CanvasResizedEventArgs(_newWidth, _newHeight, _dx, _dy));
    }

    public void Undo()
    {
        foreach (var s in _grids) s.Grid.ReplaceAll(s.Before);
        foreach (var v in _videos) v.Layer.Clip = v.Before;
        _doc.Width = _oldWidth;
        _doc.Height = _oldHeight;
        _doc.RaiseCanvasResized(new CanvasResizedEventArgs(_oldWidth, _oldHeight, -_dx, -_dy));
    }
}
