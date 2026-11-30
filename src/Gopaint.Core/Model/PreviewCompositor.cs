using System.Runtime.CompilerServices;
using Gopaint.Core.Imaging;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Model;

/// <summary>
/// Fast compositor for the frame being painted on, valid for one stroke. Produces exactly the same pixels as
/// <see cref="FrameCompositor.CompositeTile"/> with the same preview, but:
/// <list type="bullet">
/// <item>the composite of all layers <b>below</b> the active one is computed once per tile and cached
/// (they can't change mid-stroke) — the Pencil2D/Krita "projection below" idea;</item>
/// <item>only the dirty rectangle reported by the <see cref="StrokeBuffer"/> is recomputed.</item>
/// </list>
/// Layers above are still blended one by one over the region so results stay bit-identical (pre-combining them
/// would differ by ±1 rounding and break with non-associative blend modes). Clipping masks come from the same
/// stack resolution as <see cref="FrameCompositor"/>; when the active layer is a base, the clipped layers above
/// use its live (stroke-merged) pixels as their mask.
/// </summary>
public sealed class PreviewCompositor
{
    private readonly Document _doc;
    private readonly StrokePreview _preview;
    private readonly StackEntry[] _stack;
    private readonly int _activeIndex;
    private readonly int _activeBase;
    private readonly int[] _aboveBase; // base index per entry above the active one (-1 = unclipped)
    private readonly Dictionary<TileCoord, uint[]> _belowCache = new();
    private readonly uint[] _merged = new uint[Tile.PixelCount];

    public PreviewCompositor(Document doc, int frame, StrokePreview preview)
    {
        _doc = doc;
        _preview = preview;
        _stack = FrameStack.Resolve(doc, frame);
        _activeIndex = Array.FindIndex(_stack, e => ReferenceEquals(e.Layer, preview.Layer));
        if (_activeIndex < 0) throw new ArgumentException("The stroke's layer is not in the document.", nameof(preview));
        _activeBase = FrameStack.BaseIndex(_stack, _activeIndex);
        _aboveBase = new int[_stack.Length - _activeIndex - 1];
        for (int i = 0; i < _aboveBase.Length; i++)
            _aboveBase[i] = FrameStack.BaseIndex(_stack, _activeIndex + 1 + i);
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
        if (local.IsEmpty) return;

        var below = GetBelow(coord);
        for (int y = local.Y; y < local.Bottom; y++)
        {
            int start = y * Tile.Size + local.X;
            below.AsSpan(start, local.Width).CopyTo(dst.Slice(start, local.Width));
        }

        // The active layer: its live pixels are needed even at opacity 0, as the mask of layers clipped to it.
        var active = _stack[_activeIndex];
        bool activeShown = active.Grid is not null;
        if (activeShown)
        {
            var cel = _preview.Cel.Grid.GetTile(coord);
            StrokeMerge.ApplyRegion(cel is null ? default : cel.Pixels, _preview.Buffer.GetMask(coord),
                _preview.StraightColor, _preview.Mode, active.Layer.AlphaLock, _merged, local);
            uint opacity = CompositeLayer.ToOpacity255(active.Opacity);
            if (opacity != 0 && TryGetMask(_activeBase, coord, activeShown, out var mask))
                Compositor.BlendRegion(_merged, dst, local, opacity, active.Mode, mask);
        }

        for (int i = 0; i < _aboveBase.Length; i++)
        {
            var entry = _stack[_activeIndex + 1 + i];
            if (entry.Grid?.GetTile(coord) is not { } tile) continue;
            uint o = CompositeLayer.ToOpacity255(entry.Opacity);
            if (o == 0 || !TryGetMask(_aboveBase[i], coord, activeShown, out var mask)) continue;
            Compositor.BlendRegion(tile.Pixels, dst, local, o, entry.Mode, mask);
        }
    }

    /// <summary>
    /// Clip mask for a layer whose base is <paramref name="baseIndex"/>: empty span = unclipped; false = clipped
    /// to nothing (skip the layer). Mirrors <see cref="Compositor.CompositeRegion"/>.
    /// </summary>
    private bool TryGetMask(int baseIndex, TileCoord coord, bool activeShown, out ReadOnlySpan<uint> mask)
    {
        mask = default;
        if (baseIndex < 0) return true;
        if (baseIndex == _activeIndex)
        {
            if (!activeShown) return false;
            mask = _merged;
            return true;
        }
        if (_stack[baseIndex].Grid?.GetTile(coord) is not { } baseTile) return false;
        mask = baseTile.Pixels;
        return true;
    }

    private uint[] GetBelow(TileCoord coord)
    {
        if (_belowCache.TryGetValue(coord, out var cached)) return cached;
        var inputs = new CompositeLayer[_activeIndex];
        for (int i = 0; i < inputs.Length; i++) inputs[i] = _stack[i].At(coord);
        var pixels = new uint[Tile.PixelCount];
        Compositor.CompositeTile(inputs, pixels);
        _belowCache[coord] = pixels;
        return pixels;
    }
}
