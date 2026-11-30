namespace Gopaint.Core.Imaging;

/// <summary>Integer pixel rectangle (half-open: [X, X+Width) × [Y, Y+Height)).</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static PixelRect FromEdges(int left, int top, int right, int bottom) =>
        new(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));

    public PixelRect Intersect(PixelRect o) =>
        FromEdges(Math.Max(X, o.X), Math.Max(Y, o.Y), Math.Min(Right, o.Right), Math.Min(Bottom, o.Bottom));

    public PixelRect Union(PixelRect o)
    {
        if (IsEmpty) return o;
        if (o.IsEmpty) return this;
        return FromEdges(Math.Min(X, o.X), Math.Min(Y, o.Y), Math.Max(Right, o.Right), Math.Max(Bottom, o.Bottom));
    }

    public bool Contains(int x, int y) => x >= X && y >= Y && x < Right && y < Bottom;

    /// <summary>Coordinates of every tile overlapping this rectangle, row-major.</summary>
    public IEnumerable<TileCoord> CoveredTiles()
    {
        if (IsEmpty) yield break;
        var min = TileCoord.FromPixel(X, Y);
        var max = TileCoord.FromPixel(Right - 1, Bottom - 1);
        for (int ty = min.Y; ty <= max.Y; ty++)
            for (int tx = min.X; tx <= max.X; tx++)
                yield return new TileCoord(tx, ty);
    }
}

/// <summary>Index of a <see cref="Tile"/> in tile units (pixel = coord × <see cref="Tile.Size"/>).</summary>
public readonly record struct TileCoord(int X, int Y)
{
    /// <summary>Tile containing the given pixel; floors correctly for negative coordinates.</summary>
    public static TileCoord FromPixel(int x, int y) =>
        new(FloorDiv(x, Tile.Size), FloorDiv(y, Tile.Size));

    public PixelRect PixelBounds => new(X * Tile.Size, Y * Tile.Size, Tile.Size, Tile.Size);

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);
}
