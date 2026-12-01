using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>
/// Which grid every layer shows at one frame (null = hidden or blank), so a view can tell which tiles a frame
/// change or a key edit actually affects. A layer's pixels (blend mode, clipping of the layers above it) only
/// reach its own tiles, so the tiles to re-composite are the union of the old and new grids' tiles of every layer
/// whose exposure changed — none at all across a hold.
/// <para>Grids are compared by reference: pixel edits inside a grid are reported by <see cref="Document.TilesChanged"/>.</para>
/// </summary>
public sealed class ExposureSnapshot
{
    private readonly Layer[] _layers;
    private readonly SparseTileGrid?[] _grids;

    private ExposureSnapshot(Layer[] layers, SparseTileGrid?[] grids)
    {
        _layers = layers;
        _grids = grids;
    }

    public static ExposureSnapshot Capture(Document doc, int frame)
    {
        var stack = FrameStack.Resolve(doc, frame);
        var layers = new Layer[stack.Length];
        var grids = new SparseTileGrid?[stack.Length];
        for (int i = 0; i < stack.Length; i++)
        {
            layers[i] = stack[i].Layer;
            grids[i] = stack[i].Grid;
        }
        return new ExposureSnapshot(layers, grids);
    }

    /// <summary>
    /// Tiles that may look different in <paramref name="next"/> than in this snapshot, or null when the layer
    /// stacks differ (then anything may have changed).
    /// </summary>
    public HashSet<TileCoord>? ChangedTiles(ExposureSnapshot next)
    {
        if (next._layers.Length != _layers.Length) return null;
        var tiles = new HashSet<TileCoord>();
        for (int i = 0; i < _layers.Length; i++)
        {
            if (!ReferenceEquals(_layers[i], next._layers[i])) return null;
            var a = _grids[i];
            var b = next._grids[i];
            if (ReferenceEquals(a, b)) continue;
            if (a is not null) tiles.UnionWith(a.Coords);
            if (b is not null) tiles.UnionWith(b.Coords);
        }
        return tiles;
    }
}
