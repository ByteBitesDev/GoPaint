using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>
/// One layer of a frame as the compositor sees it. <see cref="Grid"/> is null when the layer is hidden or has no
/// cel exposed at the frame. The entry is still kept so that a hidden <i>base</i> hides the layers clipped to it.
/// </summary>
internal readonly record struct StackEntry(Layer Layer, SparseTileGrid? Grid, float Opacity, BlendMode Mode, bool Clip)
{
    public CompositeLayer At(TileCoord coord) => CompositeLayer.FromGrid(Grid, coord, Opacity, Mode, Clip);
}

/// <summary>
/// Resolves which cel each layer shows at a frame. <see cref="FrameCompositor"/> and
/// <see cref="PreviewCompositor"/> both go through here so their notion of visibility and clipping can't drift.
/// </summary>
internal static class FrameStack
{
    /// <summary>Bottom-first entries for every layer of <paramref name="doc"/> at <paramref name="frame"/>.</summary>
    public static StackEntry[] Resolve(Document doc, int frame)
    {
        var entries = new StackEntry[doc.Layers.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            var layer = doc.Layers[i];
            SparseTileGrid? grid = layer.Visible && layer is RasterLayer raster ? raster.Track.CelAt(frame)?.Grid : null;
            entries[i] = new StackEntry(layer, grid, layer.Opacity, layer.BlendMode, layer.ClipToBelow);
        }
        return entries;
    }

    /// <summary>
    /// Index of the base that <paramref name="entries"/>[<paramref name="index"/>] is clipped to, or -1 when the
    /// entry isn't clipping or has no non-clipping entry below it (then it draws unclipped).
    /// </summary>
    public static int BaseIndex(ReadOnlySpan<StackEntry> entries, int index)
    {
        if (!entries[index].Clip) return -1;
        for (int i = index - 1; i >= 0; i--)
            if (!entries[i].Clip) return i;
        return -1;
    }
}
