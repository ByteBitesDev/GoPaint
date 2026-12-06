using Gopaint.Core.Imaging;

namespace Gopaint.Core.Tests.Imaging;

public class ProjectiveTests
{
    [Fact]
    public void Inverse_UndoesTheMap()
    {
        var m = Projective.Translate(13, -7) * Projective.Rotate(0.4) * Projective.Scale(1.7, 0.6) * Projective.Skew(0.2, 0);
        var (x, y) = m.Inverse().Apply(m.Apply(31.5, 77.25).X, m.Apply(31.5, 77.25).Y);
        Assert.Equal(31.5, x, 6);
        Assert.Equal(77.25, y, 6);
    }

    [Fact]
    public void FromQuad_MapsTheCorners_ForParallelogramsAndPerspective()
    {
        (double, double)[] quad = { (10, 5), (120, 20), (100, 90), (-5, 70) };
        var m = Projective.FromQuad(0, 0, 50, 40, quad[0], quad[1], quad[2], quad[3]);
        Assert.False(m.IsAffine);
        var src = new (double, double)[] { (0, 0), (50, 0), (50, 40), (0, 40) };
        for (int i = 0; i < 4; i++)
        {
            var (x, y) = m.Apply(src[i].Item1, src[i].Item2);
            Assert.Equal(quad[i].Item1, x, 6);
            Assert.Equal(quad[i].Item2, y, 6);
        }
        var affine = Projective.FromQuad(0, 0, 10, 10, (0, 0), (20, 0), (25, 10), (5, 10));
        Assert.True(affine.IsAffine);
    }

    [Theory]
    [InlineData(true, 1, 0, 0, 1, 5, -3)]      // integer move
    [InlineData(true, -1, 0, 0, 1, 100, 0)]    // mirror
    [InlineData(true, 0, -1, 1, 0, 40, 0)]     // quarter turn
    [InlineData(false, 1, 0, 0, 1, 0.5, 0)]    // half-pixel move
    [InlineData(false, 2, 0, 0, 2, 0, 0)]      // scale
    public void IsPixelExact(bool expected, double a, double b, double d, double e, double tx, double ty) =>
        Assert.Equal(expected, new Projective(a, b, tx, d, e, ty, 0, 0, 1).IsPixelExact);

    [Fact]
    public void QuarterTurnAboutAPoint_IsPixelExact() =>
        Assert.True(Projective.Rotate(Math.PI / 2, 50, 30).IsPixelExact);
}

public class GridTransformTests
{
    private static readonly PixelRect Limit = new(-2000, -2000, 5000, 5000);

    private static SparseTileGrid Pattern(int x0, int y0, int w, int h)
    {
        var px = new uint[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                px[y * w + x] = (x * 7 + y * 3) % 11 == 0 ? 0 : Rgba.Pack((byte)(x * 5), (byte)(y * 3), (byte)(x ^ y), (byte)(64 + (x + y) % 192));
        var g = new SparseTileGrid();
        g.WriteStraightPixels(x0, y0, w, h, px);
        return g;
    }

    private static void AssertSame(SparseTileGrid expected, SparseTileGrid actual)
    {
        var area = expected.TileBounds.Union(actual.TileBounds);
        for (int y = area.Y; y < area.Bottom; y++)
            for (int x = area.X; x < area.Right; x++)
                Assert.True(expected.GetPixel(x, y) == actual.GetPixel(x, y), $"pixel ({x},{y})");
    }

    [Fact]
    public void IntegerMove_IsLossless_AndMovingBackRestores()
    {
        var src = Pattern(30, 40, 300, 200);
        var moved = GridTransform.Apply(src, Projective.Translate(37, -55), TransformFilter.Bilinear, Limit, out _);
        Assert.Equal(src.GetPixel(100, 100), moved.GetPixel(137, 45));
        var back = GridTransform.Apply(moved, Projective.Translate(-37, 55), TransformFilter.Bilinear, Limit, out _);
        AssertSame(src, back);
    }

    [Fact]
    public void WholeTileMove_SharesTiles()
    {
        var src = Pattern(0, 0, 300, 300);
        var moved = GridTransform.Apply(src, Projective.Translate(256, -512), TransformFilter.Bilinear, Limit, out long bytes);
        Assert.Equal(0, bytes);
        Assert.Same(src.GetTile(new TileCoord(0, 0)), moved.GetTile(new TileCoord(1, -2)));
    }

    [Fact]
    public void Mirror_IsExact_AndTwiceRestores()
    {
        var src = Pattern(10, 20, 150, 90);
        var mirror = Projective.MirrorX(100);
        var once = GridTransform.Apply(src, mirror, TransformFilter.Bilinear, Limit, out _);
        Assert.Equal(src.GetPixel(10, 20), once.GetPixel(189, 20));
        AssertSame(src, GridTransform.Apply(once, mirror, TransformFilter.Bilinear, Limit, out _));
    }

    [Fact]
    public void FourQuarterTurns_Restore()
    {
        var src = Pattern(5, 7, 120, 60);
        var turn = Projective.Rotate(Math.PI / 2, 64, 37); // pivot on a pixel corner: exact
        var g = src;
        for (int i = 0; i < 4; i++) g = GridTransform.Apply(g, turn, TransformFilter.Bilinear, Limit, out _);
        AssertSame(src, g);
    }

    [Fact]
    public void Bilinear_KeepsAUniformColour_Inside()
    {
        var px = Enumerable.Repeat(Rgba.Pack(200, 100, 50, 128), 200 * 200).ToArray();
        var src = new SparseTileGrid();
        src.WriteStraightPixels(0, 0, 200, 200, px);
        var m = Projective.Rotate(0.3, 100, 100) * Projective.Scale(1.3, 0.8, 100, 100);
        var g = GridTransform.Apply(src, m, TransformFilter.Bilinear, Limit, out _);
        Assert.Equal(src.GetPixel(100, 100), g.GetPixel(100, 100));
        Assert.Equal(src.GetPixel(100, 100), g.GetPixel(110, 95));
        // Edges fade out: never brighter than the source colour (premultiplied stays valid).
        foreach (var c in g.Coords)
            foreach (var p in g.GetTile(c)!.Pixels)
                Assert.True(Rgba.A(p) <= 128 && Rgba.R(p) <= Rgba.A(p));
    }

    [Fact]
    public void Shrinking_Supersamples_AndNearestKeepsHardPixels()
    {
        var src = Pattern(0, 0, 400, 400);
        var half = GridTransform.Apply(src, Projective.Scale(0.25, 0.25), TransformFilter.Bilinear, Limit, out _);
        Assert.Equal(new PixelRect(0, 0, 100, 100), half.ContentBounds());
        var nearest = GridTransform.Apply(src, Projective.Scale(2, 2), TransformFilter.Nearest, Limit, out _);
        Assert.Equal(src.GetPixel(13, 9), nearest.GetPixel(26, 18));
        Assert.Equal(src.GetPixel(13, 9), nearest.GetPixel(27, 19));
    }

    [Fact]
    public void Limit_CutsTheResult()
    {
        var src = Pattern(0, 0, 100, 100);
        var g = GridTransform.Apply(src, Projective.Scale(10, 10), TransformFilter.Bilinear, new PixelRect(0, 0, 300, 300), out _);
        Assert.Equal(new PixelRect(0, 0, 300, 300), g.ContentBounds().Intersect(new PixelRect(0, 0, 1000, 1000)).Union(default));
    }

    [Fact]
    public void ContentBounds_IsTight()
    {
        var g = new SparseTileGrid();
        g.WriteStraightPixels(-3, 260, 2, 1, new[] { Rgba.Pack(1, 2, 3, 255), Rgba.Pack(1, 2, 3, 255) });
        g.WriteStraightPixels(500, 600, 1, 1, new[] { Rgba.Pack(1, 2, 3, 255) });
        Assert.Equal(PixelRect.FromEdges(-3, 260, 501, 601), g.ContentBounds());
    }
}
