namespace Gopaint.Core.Imaging;

/// <summary>
/// A square block of premultiplied RGBA8 pixels (see <see cref="Rgba"/> for packing).
/// <para>
/// Copy-on-write: once <see cref="Freeze"/> is called the tile is immutable forever and may be shared by
/// several grids, undo snapshots, or cels. Writers obtain a mutable tile through
/// <see cref="SparseTileGrid.GetTileForWrite"/>, which clones frozen tiles. Freezing is one-way.
/// </para>
/// </summary>
public sealed class Tile
{
    public const int Size = CoreInfo.TileSize;
    public const int PixelCount = Size * Size;

    private readonly uint[] _data;

    public Tile() => _data = new uint[PixelCount];

    private Tile(uint[] data) => _data = data;

    /// <summary>A frozen tile that takes ownership of <paramref name="pixels"/> (exactly <see cref="PixelCount"/> long).</summary>
    internal static Tile FromPixels(uint[] pixels)
    {
        if (pixels.Length != PixelCount) throw new ArgumentException("Wrong tile size.", nameof(pixels));
        return new Tile(pixels).Freeze();
    }

    /// <summary>True once shared; mutating a frozen tile is a bug.</summary>
    public bool IsFrozen { get; private set; }

    public ReadOnlySpan<uint> Pixels => _data;

    public ReadOnlyMemory<uint> Memory => _data;

    /// <summary>The backing array, for hot read loops. Never write through it.</summary>
    internal uint[] RawPixels => _data;

    /// <summary>Mutable pixel access. Only valid on unfrozen tiles.</summary>
    internal Span<uint> WritablePixels
    {
        get
        {
            if (IsFrozen) throw new InvalidOperationException("Cannot write to a frozen (shared) tile.");
            return _data;
        }
    }

    public uint this[int x, int y] => _data[y * Size + x];

    /// <summary>Marks the tile immutable so it can be shared safely.</summary>
    public Tile Freeze()
    {
        IsFrozen = true;
        return this;
    }

    /// <summary>Returns an unfrozen copy.</summary>
    public Tile Clone() => new((uint[])_data.Clone());

    public bool IsFullyTransparent()
    {
        // Premultiplied: alpha 0 implies the whole pixel is 0.
        foreach (var p in _data)
            if (p != 0) return false;
        return true;
    }
}
