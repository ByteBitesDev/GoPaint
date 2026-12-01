using System.Runtime.CompilerServices;
using Gopaint.Core.Imaging;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Model;

/// <summary>
/// Fast compositor for the frame being painted on, valid for one stroke. Produces exactly the same pixels as
/// <see cref="FrameCompositor.CompositeTile"/> with the same preview, but:
/// <list type="bullet">
/// <item>everything <b>below</b> the active layer is composited once per tile and cached (it can't change
/// mid-stroke) — the Pencil2D/Krita "projection below" idea. Inside groups there is one such cache per level of the
/// path from the top level down to the active layer: what that level draws over before reaching the path;</item>
/// <item>only the dirty rectangle reported by the <see cref="StrokeBuffer"/> is recomputed.</item>
/// </list>
/// Per region it draws the active layer's live pixels over its level's cache, then the layers above it in its group,
/// then closes each enclosing group into its parent's cache (pass-through: copy or fade; isolated: blend) and draws
/// the layers above that group, up to the top level. Layers above are blended one by one with the same kernels as
/// <see cref="StackCompositor"/>, so results stay bit-identical (pre-combining them would differ by ±1 rounding and
/// break with non-associative blend modes). Clipping masks come from the same stack resolution; when the active
/// layer is a base, the layers clipped to it use its live pixels as their mask.
/// <para>One setup is composited the slow, exact way (the whole stack per region): a group the active layer is in
/// being the clipping base of the layer above it, whose mask would be that group's live content.</para>
/// </summary>
public sealed class PreviewCompositor
{
    private readonly Document _doc;
    private readonly StrokePreview _preview;
    private readonly StackEntry[] _stack;
    private readonly (StackEntry[] Entries, int Index)[] _path; // [0] = top level … [^1] = the active layer
    private readonly bool _invisible; // the active layer or a group it is in is hidden: the stroke can't show
    private readonly bool _exact;
    private readonly uint[][] _levels; // working buffer per level below the top one ([0] unused: that is dst)
    private readonly Dictionary<(int Level, TileCoord Coord), uint[]> _below = new();
    private readonly Dictionary<(int Level, int Index, TileCoord Coord), uint[]?> _groupBases = new();
    private readonly uint[] _merged = new uint[Tile.PixelCount];

    public PreviewCompositor(Document doc, int frame, StrokePreview preview)
    {
        _doc = doc;
        _preview = preview;
        _stack = FrameStack.Resolve(doc, frame);
        _path = (FrameStack.PathTo(_stack, preview.Layer)
                 ?? throw new ArgumentException("The stroke's layer is not in the document.", nameof(preview))).ToArray();
        var (entries, index) = _path[^1];
        _invisible = !entries[index].Shown || entries[index].Grid is null;
        for (int i = 0; i < _path.Length - 1; i++)
        {
            var (e, p) = _path[i];
            if (!e[p].Clip && p + 1 < e.Length && e[p + 1].Clip) _exact = true;
        }
        _levels = new uint[_path.Length][];
        for (int i = 1; i < _levels.Length; i++) _levels[i] = new uint[Tile.PixelCount];
    }

    public StrokePreview Preview => _preview;

    /// <summary>
    /// Recomputes the tile-local rectangle <paramref name="local"/> of tile <paramref name="coord"/> into
    /// <paramref name="dst"/>, which must already hold this tile's composite outside that rectangle.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void CompositeRegion(TileCoord coord, PixelRect local, Span<uint> dst)
    {
        // Never touch pixels outside the canvas (they were cleared by the full composite).
        var canvasLocal = new PixelRect(_doc.Bounds.X - coord.X * Tile.Size, _doc.Bounds.Y - coord.Y * Tile.Size,
            _doc.Width, _doc.Height);
        local = local.Intersect(canvasLocal).Intersect(Compositor.FullTile);
        if (local.IsEmpty || _invisible) return; // a hidden layer's stroke changes nothing on screen

        var liveGrid = _preview.Cel.Grid;
        var cel = liveGrid.GetTile(coord);
        StrokeMerge.ApplyRegion(cel is null ? default : cel.Pixels, _preview.Buffer.GetMask(coord),
            _preview.StraightColor, _preview.Mode, _preview.Layer.AlphaLock, _merged, local);

        if (_exact)
        {
            StackCompositor.ClearRegion(dst, local);
            StackCompositor.DrawRun(_stack, 0, coord, dst, local, dstTransparent: true, liveGrid, _merged);
            return;
        }

        // The active layer's level: its live pixels, then the layers above it there. Its live pixels are needed
        // even at opacity 0, as the mask of layers clipped to it.
        int k = _path.Length - 1;
        var (entries, p) = _path[k];
        var active = entries[p];
        Span<uint> buffer = k == 0 ? dst : _levels[k]; // the top level draws straight into dst
        StackCompositor.CopyRegion(Below(k, coord), buffer, local);
        int activeBase = FrameStack.BaseIndex(entries, p);
        ReadOnlySpan<uint> baseMask = activeBase >= 0 ? BaseAt(k, activeBase, coord) : default;
        uint opacity = CompositeLayer.ToOpacity255(active.Opacity);
        if (opacity != 0 && !(activeBase >= 0 && baseMask.IsEmpty))
            Compositor.BlendRegion(_merged, buffer, local, opacity, active.Mode, baseMask);
        if (active.Clip) StackCompositor.DrawRun(entries, p + 1, coord, buffer, local, false, liveGrid, _merged, activeBase >= 0, baseMask);
        else StackCompositor.DrawRun(entries, p + 1, coord, buffer, local, false, liveGrid, _merged, true, _merged);

        // Close each enclosing group into its parent level, then draw what is above that group.
        for (int level = k - 1; level >= 0; level--)
        {
            var (siblings, gi) = _path[level];
            var group = siblings[gi];
            var inner = _levels[level + 1];
            Span<uint> outer = level == 0 ? dst : _levels[level];
            StackCompositor.CopyRegion(Below(level, coord), outer, local);
            int groupBase = FrameStack.BaseIndex(siblings, gi);
            ReadOnlySpan<uint> mask = groupBase >= 0 ? BaseAt(level, groupBase, coord) : default;
            uint o = CompositeLayer.ToOpacity255(group.Opacity);
            if (o != 0 && !(groupBase >= 0 && mask.IsEmpty))
            {
                if (group.Mode != BlendMode.PassThrough) Compositor.BlendRegion(inner, outer, local, o, group.Mode, mask);
                else if (o == 255 && mask.IsEmpty) StackCompositor.CopyRegion(inner, outer, local);
                else Compositor.LerpRegion(inner, outer, local, o, mask);
            }
            // Not exact ⇒ nothing directly above an unclipped group on the path clips to it.
            if (group.Clip) StackCompositor.DrawRun(siblings, gi + 1, coord, outer, local, false, liveGrid, _merged, groupBase >= 0, mask);
            else StackCompositor.DrawRun(siblings, gi + 1, coord, outer, local, false, liveGrid, _merged, true, default);
        }
    }

    /// <summary>
    /// What <paramref name="level"/> draws over before its path entry, for the whole tile: the composite of its
    /// entries below the path over transparent — or, inside a pass-through group, over the parent level's cache.
    /// </summary>
    private uint[] Below(int level, TileCoord coord)
    {
        if (_below.TryGetValue((level, coord), out var cached)) return cached;
        var pixels = new uint[Tile.PixelCount];
        bool transparent = true;
        if (level > 0)
        {
            var (parentEntries, parentIndex) = _path[level - 1];
            if (parentEntries[parentIndex].Mode == BlendMode.PassThrough)
            {
                Below(level - 1, coord).CopyTo(pixels, 0);
                transparent = false;
            }
        }
        var (entries, p) = _path[level];
        StackCompositor.DrawRun(entries.AsSpan(0, p), 0, coord, pixels, Compositor.FullTile, transparent, null, null);
        _below[(level, coord)] = pixels;
        return pixels;
    }

    /// <summary>Mask pixels of the clipping base <paramref name="index"/> at <paramref name="level"/> (never on the path, so static).</summary>
    private ReadOnlySpan<uint> BaseAt(int level, int index, TileCoord coord)
    {
        var e = _path[level].Entries[index];
        if (!e.IsGroup) return StackCompositor.PixelsOf(e, coord, null, null);
        if (!_groupBases.TryGetValue((level, index, coord), out var content))
        {
            if (e.Shown && StackCompositor.Touches(e, coord, null, null))
            {
                content = new uint[Tile.PixelCount];
                StackCompositor.DrawRun(e.Children, 0, coord, content, Compositor.FullTile, true, null, null);
            }
            _groupBases[(level, index, coord)] = content;
        }
        return content;
    }
}
