using Gopaint.Core.Imaging;

namespace Gopaint.Core.Painting;

/// <summary>
/// Per-stroke coverage mask (0..255 per pixel) stored in sparse tiles. Dabs combine by <b>maximum</b>
/// ("wash" mode), so overlapping dabs within one stroke never build up beyond the brush opacity.
/// Pixels outside <see cref="Clip"/> are never written. Tracks a dirty rectangle per tile so the display only
/// re-composites what changed since the last frame.
/// </summary>
public sealed class StrokeBuffer
{
    private readonly Dictionary<TileCoord, byte[]> _masks = new();
    private readonly Dictionary<TileCoord, PixelRect> _dirty = new();

    public StrokeBuffer(PixelRect clip) => Clip = clip;

    public PixelRect Clip { get; }

    public IEnumerable<TileCoord> Tiles => _masks.Keys;

    public bool IsEmpty => _masks.Count == 0;

    public ReadOnlySpan<byte> GetMask(TileCoord coord) =>
        _masks.TryGetValue(coord, out var m) ? m : ReadOnlySpan<byte>.Empty;

    /// <summary>Returns the tile's mask for writing and marks <paramref name="localRect"/> (tile-local) dirty.</summary>
    internal byte[] GetMaskForWrite(TileCoord coord, PixelRect localRect)
    {
        if (!_masks.TryGetValue(coord, out var m))
        {
            m = new byte[Tile.PixelCount];
            _masks[coord] = m;
        }
        _dirty[coord] = _dirty.TryGetValue(coord, out var r) ? r.Union(localRect) : localRect;
        return m;
    }

    /// <summary>Tiles (with tile-local dirty rectangles) changed since the last call.</summary>
    public List<(TileCoord Coord, PixelRect LocalRect)> TakeDirtyTiles()
    {
        var list = new List<(TileCoord, PixelRect)>(_dirty.Count);
        foreach (var (c, r) in _dirty) list.Add((c, r));
        _dirty.Clear();
        return list;
    }
}
