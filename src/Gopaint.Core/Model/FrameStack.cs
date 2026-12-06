using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>
/// One layer of a frame as the compositor sees it.
/// <list type="bullet">
/// <item>Raster / video: <see cref="Grid"/> is the exposed cel's (or video frame's) grid, or null when the layer (or a group it is in) is
/// hidden or shows nothing at the frame. <see cref="Children"/> is null.</item>
/// <item>Group: <see cref="Children"/> holds its members (always resolved, so the stack's shape doesn't depend on
/// visibility); <see cref="Shown"/> is false when it or a group it is in is hidden.</item>
/// </list>
/// Hidden entries are kept so that a hidden <i>base</i> hides the layers clipped to it.
/// </summary>
internal readonly record struct StackEntry(Layer Layer, SparseTileGrid? Grid, float Opacity, BlendMode Mode, bool Clip,
    bool Shown, StackEntry[]? Children)
{
    public bool IsGroup => Children is not null;
}

/// <summary>
/// Resolves which cel each layer shows at a frame. <see cref="FrameCompositor"/> and
/// <see cref="PreviewCompositor"/> both go through here so their notion of visibility and clipping can't drift.
/// </summary>
internal static class FrameStack
{
    /// <summary>
    /// Bottom-first entries for the top-level layers of <paramref name="doc"/> at <paramref name="frame"/>, groups
    /// resolved recursively. <paramref name="skipVideo"/> treats video layers as hidden (the fill reference).
    /// <paramref name="overrides"/> shows another grid in place of a cel's own (a transform being previewed).
    /// </summary>
    public static StackEntry[] Resolve(Document doc, int frame, bool skipVideo = false, CelOverrides? overrides = null) =>
        Resolve(doc.Layers, frame, parentShown: true, skipVideo, overrides);

    /// <summary>
    /// <paramref name="group"/> on its own at <paramref name="frame"/>, as if it and the groups it is in were shown
    /// (its hidden members stay hidden): what the group contributes, for its thumbnail or flattening it.
    /// </summary>
    public static StackEntry ResolveGroup(GroupLayer group, int frame) =>
        new(group, null, group.Opacity, group.BlendMode, group.ClipToBelow, true, Resolve(group.Children, frame, parentShown: true, skipVideo: false, null));

    private static StackEntry[] Resolve(IReadOnlyList<Layer> layers, int frame, bool parentShown, bool skipVideo, CelOverrides? overrides)
    {
        var entries = new StackEntry[layers.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            var layer = layers[i];
            bool shown = parentShown && layer.Visible;
            entries[i] = layer switch
            {
                GroupLayer g => new StackEntry(g, null, g.Opacity, g.BlendMode, g.ClipToBelow, shown, Resolve(g.Children, frame, shown, skipVideo, overrides)),
                VideoLayer v => new StackEntry(v, shown && !skipVideo && v.ClipFrameAt(frame) is { } clipFrame ? v.Clip.GridAt(clipFrame) : null,
                    v.Opacity, v.BlendMode, v.ClipToBelow, shown && !skipVideo, null),
                RasterLayer r => new StackEntry(r, shown ? GridOf(r.Track.CelAt(frame), overrides) : null, r.Opacity, r.BlendMode, r.ClipToBelow, shown, null),
                _ => new StackEntry(layer, null, layer.Opacity, layer.BlendMode, layer.ClipToBelow, false, null),
            };
        }
        return entries;
    }

    private static SparseTileGrid? GridOf(RasterCel? cel, CelOverrides? overrides) =>
        cel is null ? null : overrides is not null && overrides.TryGetValue(cel, out var grid) ? grid : cel.Grid;

    /// <summary>
    /// Index of the base that <paramref name="entries"/>[<paramref name="index"/>] is clipped to, or -1 when the
    /// entry isn't clipping or has no non-clipping sibling below it (then it draws unclipped).
    /// </summary>
    public static int BaseIndex(ReadOnlySpan<StackEntry> entries, int index)
    {
        if (!entries[index].Clip) return -1;
        for (int i = index - 1; i >= 0; i--)
            if (!entries[i].Clip) return i;
        return -1;
    }

    /// <summary>Every entry at any depth (a group before its members), for comparing exposures.</summary>
    public static IEnumerable<StackEntry> Flatten(StackEntry[] entries)
    {
        foreach (var e in entries)
        {
            yield return e;
            if (e.Children is { } children)
                foreach (var c in Flatten(children)) yield return c;
        }
    }

    /// <summary>
    /// Path from the top level down to <paramref name="layer"/>: per level the entries and the index of the entry on
    /// the path. Null when the layer isn't in the stack.
    /// </summary>
    public static List<(StackEntry[] Entries, int Index)>? PathTo(StackEntry[] entries, Layer layer)
    {
        for (int i = 0; i < entries.Length; i++)
        {
            if (ReferenceEquals(entries[i].Layer, layer)) return new() { (entries, i) };
            if (entries[i].Children is { } children && PathTo(children, layer) is { } inner)
            {
                inner.Insert(0, (entries, i));
                return inner;
            }
        }
        return null;
    }
}

/// <summary>
/// Composites a resolved layer tree (<see cref="StackEntry"/>) for one tile region, with the blend kernels of
/// <see cref="Compositor"/>. A raster cel being painted on can be replaced by its live (stroke-merged) pixels:
/// <c>liveGrid</c> is that cel's grid and <c>livePixels</c> its merged tile (null = use the grid's own tile).
/// <para>Groups: pass-through at full opacity and unclipped draws its members straight into the destination; with
/// lower opacity or clipped, the members are drawn over a copy of the backdrop and the backdrop is faded towards
/// that (<see cref="Compositor.LerpRegion"/>). Any other mode composites the members over transparent (the group's
/// <i>content</i>) and blends that like one layer. A group used as a clipping base masks with its content's alpha.</para>
/// Only the pixels inside the region are read or written, so a region gives the same pixels as the full tile.
/// </summary>
internal static class StackCompositor
{
    /// <summary>
    /// Draws <paramref name="entries"/>[<paramref name="from"/>..] over what <paramref name="dst"/> holds in
    /// <paramref name="local"/>. <paramref name="haveBase"/> / <paramref name="basePixels"/> is the clipping base in
    /// effect before <paramref name="from"/> (empty pixels = a base with nothing: clipped entries are skipped).
    /// <paramref name="dstTransparent"/> says the region is fully transparent (allows a copy instead of a blend).
    /// </summary>
    public static void DrawRun(ReadOnlySpan<StackEntry> entries, int from, TileCoord coord, Span<uint> dst, PixelRect local,
        bool dstTransparent, SparseTileGrid? liveGrid, uint[]? livePixels, bool haveBase = false, ReadOnlySpan<uint> basePixels = default)
    {
        uint[]? baseBuffer = null; // content of a group that is the current base
        try
        {
            for (int i = from; i < entries.Length; i++)
            {
                ref readonly var e = ref entries[i];
                uint[]? content = null;
                if (!e.Clip)
                {
                    haveBase = true;
                    if (baseBuffer is not null) { Return(baseBuffer); baseBuffer = null; }
                    if (!e.IsGroup) basePixels = PixelsOf(e, coord, liveGrid, livePixels);
                    else if (i + 1 < entries.Length && entries[i + 1].Clip && e.Shown && Touches(e, coord, liveGrid, livePixels))
                        basePixels = content = baseBuffer = Content(e, coord, local, liveGrid, livePixels);
                    else basePixels = default;
                }
                ReadOnlySpan<uint> mask = default;
                if (e.Clip && haveBase)
                {
                    if (basePixels.IsEmpty) continue; // clipped to nothing
                    mask = basePixels;
                }
                if (DrawEntry(e, coord, mask, dst, local, dstTransparent, liveGrid, livePixels, content)) dstTransparent = false;
            }
        }
        finally
        {
            if (baseBuffer is not null) Return(baseBuffer);
        }
    }

    /// <summary>
    /// Draws one entry over <paramref name="dst"/> with an optional clip mask. <paramref name="content"/> may pass a
    /// group's already computed content. Returns false when it drew nothing.
    /// </summary>
    public static bool DrawEntry(in StackEntry e, TileCoord coord, ReadOnlySpan<uint> mask, Span<uint> dst, PixelRect local,
        bool dstTransparent, SparseTileGrid? liveGrid, uint[]? livePixels, uint[]? content = null)
    {
        uint opacity = CompositeLayer.ToOpacity255(e.Opacity);
        if (opacity == 0) return false;
        if (!e.IsGroup)
        {
            var px = PixelsOf(e, coord, liveGrid, livePixels);
            if (px.IsEmpty) return false;
            Compositor.BlendRegion(px, dst, local, opacity, e.Mode, mask, dstTransparent);
            return true;
        }
        if (!e.Shown || !Touches(e, coord, liveGrid, livePixels)) return false;
        if (e.Mode == BlendMode.PassThrough)
        {
            if (opacity == 255 && mask.IsEmpty)
            {
                DrawRun(e.Children, 0, coord, dst, local, dstTransparent, liveGrid, livePixels);
                return true;
            }
            var result = Rent();
            CopyRegion(dst, result, local);
            DrawRun(e.Children, 0, coord, result, local, dstTransparent, liveGrid, livePixels);
            Compositor.LerpRegion(result, dst, local, opacity, mask);
            Return(result);
            return true;
        }
        bool own = content is null;
        var c = content ?? Content(e, coord, local, liveGrid, livePixels);
        Compositor.BlendRegion(c, dst, local, opacity, e.Mode, mask, dstTransparent);
        if (own) Return(c);
        return true;
    }

    /// <summary>A group's members composited on their own (over transparent), in a rented buffer — give it back with <see cref="Return"/>.</summary>
    public static uint[] Content(in StackEntry group, TileCoord coord, PixelRect local, SparseTileGrid? liveGrid, uint[]? livePixels)
    {
        var buffer = Rent();
        ClearRegion(buffer, local);
        DrawRun(group.Children, 0, coord, buffer, local, dstTransparent: true, liveGrid, livePixels);
        return buffer;
    }

    /// <summary>The pixels a raster entry contributes to the tile (empty = none).</summary>
    public static ReadOnlySpan<uint> PixelsOf(StackEntry e, TileCoord coord, SparseTileGrid? liveGrid, uint[]? livePixels)
    {
        if (e.Grid is null) return default;
        if (livePixels is not null && ReferenceEquals(e.Grid, liveGrid)) return livePixels;
        return e.Grid.GetTile(coord) is { } tile ? tile.Pixels : default;
    }

    /// <summary>Whether a shown entry has any pixels in the tile (a group: any shown member does).</summary>
    public static bool Touches(in StackEntry e, TileCoord coord, SparseTileGrid? liveGrid, uint[]? livePixels)
    {
        if (!e.IsGroup) return !PixelsOf(e, coord, liveGrid, livePixels).IsEmpty;
        if (!e.Shown) return false;
        foreach (var child in e.Children!)
            if (Touches(child, coord, liveGrid, livePixels)) return true;
        return false;
    }

    public static void CopyRegion(ReadOnlySpan<uint> src, Span<uint> dst, PixelRect local)
    {
        for (int y = local.Y; y < local.Bottom; y++)
        {
            int start = y * Tile.Size + local.X;
            src.Slice(start, local.Width).CopyTo(dst.Slice(start, local.Width));
        }
    }

    public static void ClearRegion(Span<uint> dst, PixelRect local)
    {
        for (int y = local.Y; y < local.Bottom; y++) dst.Slice(y * Tile.Size + local.X, local.Width).Clear();
    }

    // Per thread so tiles can be composited in parallel. Buffers come back dirty: callers clear or copy the region.
    [ThreadStatic] private static Stack<uint[]>? t_pool;

    public static uint[] Rent() => (t_pool ??= new Stack<uint[]>()).TryPop(out var b) ? b : new uint[Tile.PixelCount];

    public static void Return(uint[] buffer) => (t_pool ??= new Stack<uint[]>()).Push(buffer);
}
