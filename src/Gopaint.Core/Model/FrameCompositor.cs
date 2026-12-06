using Gopaint.Core.Imaging;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Model;

/// <summary>Resolves which cels are exposed at a frame and composites them. Shared by the view and export.</summary>
public static class FrameCompositor
{
    /// <summary>
    /// Composites every visible layer's exposed cel at <paramref name="frame"/> for one tile into
    /// <paramref name="dst"/> (premultiplied, overwritten), honouring opacity, blend modes, clipping and groups.
    /// Pixels outside the canvas are left transparent.
    /// When <paramref name="preview"/> is given, its stroke is merged into its cel exactly as committing would.
    /// <paramref name="skipVideo"/> leaves video layers out (the fill reference: borders come from drawings only).
    /// <paramref name="overrides"/> shows other grids in place of some cels' own (a transform being previewed) —
    /// exactly what committing them would show.
    /// </summary>
    public static void CompositeTile(Document doc, int frame, TileCoord coord, Span<uint> dst, StrokePreview? preview = null,
        bool skipVideo = false, CelOverrides? overrides = null)
    {
        if (dst.Length < Tile.PixelCount) throw new ArgumentException("Destination too small.", nameof(dst));
        var scratch = t_scratch ??= new Scratch();
        var stack = FrameStack.Resolve(doc, frame, skipVideo, overrides);
        SparseTileGrid? liveGrid = null;
        uint[]? livePixels = null;
        if (preview is not null)
        {
            var mask = preview.Buffer.GetMask(coord);
            if (!mask.IsEmpty)
            {
                var tile = preview.Cel.Grid.GetTile(coord);
                StrokeMerge.Apply(tile is null ? default : tile.Pixels, mask, preview.StraightColor,
                    preview.Mode, preview.Layer.AlphaLock, scratch.Merged);
                liveGrid = preview.Cel.Grid;
                livePixels = scratch.Merged;
            }
        }

        dst[..Tile.PixelCount].Clear();
        StackCompositor.DrawRun(stack, 0, coord, dst, Compositor.FullTile, dstTransparent: true, liveGrid, livePixels);
        ClearOutsideCanvas(doc, coord, dst);
    }

    /// <summary>
    /// Tiles whose pixels <paramref name="layer"/> contributes to at <paramref name="frame"/> — its exposed cel's
    /// tiles, or for a group every member's. Changing the layer's visibility, opacity or blend mode can only change
    /// the picture there (layers clipped to it are confined to them too).
    /// </summary>
    public static HashSet<TileCoord> TilesOf(Layer layer, int frame)
    {
        var tiles = new HashSet<TileCoord>();
        void Add(Layer l)
        {
            if (l is RasterLayer r && r.Track.CelAt(frame) is { } cel) tiles.UnionWith(cel.Grid.Coords);
            else if (l is VideoLayer v && v.ClipFrameAt(frame) is not null) tiles.UnionWith(v.Clip.Placement.CoveredTiles());
            else if (l is GroupLayer g) foreach (var c in g.Children) Add(c);
        }
        Add(layer);
        return tiles;
    }

    /// <summary>
    /// The members of <paramref name="group"/> at <paramref name="frame"/> composited on their own over transparent
    /// (its <i>content</i>; the group's own visibility, opacity and blend mode are not applied), as a grid of frozen
    /// tiles cropped to the canvas. Empty tiles are left out.
    /// </summary>
    public static SparseTileGrid GroupContent(Document doc, GroupLayer group, int frame)
    {
        var entry = FrameStack.ResolveGroup(group, frame);
        var coords = TilesOf(group, frame).Where(c => !c.PixelBounds.Intersect(doc.Bounds).IsEmpty).ToArray();
        var tiles = new Tile?[coords.Length];
        Parallel.For(0, coords.Length, i =>
        {
            var content = StackCompositor.Content(entry, coords[i], Compositor.FullTile, null, null);
            try
            {
                var tile = new Tile();
                content.AsSpan(0, Tile.PixelCount).CopyTo(tile.WritablePixels);
                ClearOutsideCanvas(doc, coords[i], tile.WritablePixels);
                if (!tile.IsFullyTransparent()) tiles[i] = tile;
            }
            finally { StackCompositor.Return(content); }
        });
        var grid = new SparseTileGrid();
        for (int i = 0; i < coords.Length; i++) if (tiles[i] is { } t) grid.SetTile(coords[i], t);
        return grid;
    }

    /// <summary>
    /// The visible (composited, premultiplied) pixel at (<paramref name="x"/>, <paramref name="y"/>) of
    /// <paramref name="frame"/> — what the eyedropper picks. 0 outside the canvas.
    /// </summary>
    public static uint SamplePixel(Document doc, int frame, int x, int y)
    {
        if (!doc.Bounds.Contains(x, y)) return 0;
        var scratch = t_scratch ??= new Scratch();
        var coord = TileCoord.FromPixel(x, y);
        CompositeTile(doc, frame, coord, scratch.Sample);
        return scratch.Sample[(y - coord.Y * Tile.Size) * Tile.Size + (x - coord.X * Tile.Size)];
    }

    private sealed class Scratch
    {
        public readonly uint[] Sample = new uint[Tile.PixelCount];
        public readonly uint[] Merged = new uint[Tile.PixelCount];
    }

    // Per thread so tiles can be composited in parallel.
    [ThreadStatic] private static Scratch? t_scratch;

    private static void ClearOutsideCanvas(Document doc, TileCoord coord, Span<uint> dst)
    {
        var tileRect = coord.PixelBounds;
        var inside = tileRect.Intersect(doc.Bounds);
        if (inside == tileRect) return;
        for (int y = 0; y < Tile.Size; y++)
        {
            int py = tileRect.Y + y;
            var row = dst.Slice(y * Tile.Size, Tile.Size);
            if (py < inside.Y || py >= inside.Bottom || inside.IsEmpty) { row.Clear(); continue; }
            int left = inside.X - tileRect.X, right = inside.Right - tileRect.X;
            row[..left].Clear();
            row[right..].Clear();
        }
    }
}
