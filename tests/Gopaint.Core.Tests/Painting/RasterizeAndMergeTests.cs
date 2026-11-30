using Gopaint.Core.Imaging;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Tests.Painting;

public class RasterizeAndMergeTests
{
    private static readonly PixelRect BigClip = new(-1000, -1000, 4000, 4000);

    private static byte MaskAt(StrokeBuffer buf, int x, int y)
    {
        var c = TileCoord.FromPixel(x, y);
        var m = buf.GetMask(c);
        return m.IsEmpty ? (byte)0 : m[(y - c.Y * Tile.Size) * Tile.Size + (x - c.X * Tile.Size)];
    }

    [Fact]
    public void HardDab_FullInside_ZeroOutside()
    {
        var buf = new StrokeBuffer(BigClip);
        new RoundDabRasterizer(1f).Rasterize(new Dab(50, 50, 10, 1f), buf);
        Assert.Equal(255, MaskAt(buf, 50, 50));
        Assert.Equal(255, MaskAt(buf, 55, 50));
        Assert.Equal(0, MaskAt(buf, 62, 50));
        Assert.InRange(MaskAt(buf, 59, 50), 1, 254); // antialiased rim (pixel centre 59.5 is 9.5 from centre)
    }

    [Theory]
    [InlineData(10.25f, 191)] // pixel centre 0.25 inside the radius → 75% coverage
    [InlineData(9.75f, 64)]   // pixel centre 0.25 outside the radius → 25% (was clipped to 0 before the fix)
    public void HardDab_AntialiasBandIsSymmetricAroundRadius(float radius, int expected)
    {
        // Dab centred on pixel (0,50)'s centre; pixel (10,50)'s centre is exactly 10px away.
        var buf = new StrokeBuffer(BigClip);
        new RoundDabRasterizer(1f).Rasterize(new Dab(0.5f, 50.5f, radius, 1f), buf);
        Assert.InRange(MaskAt(buf, 10, 50), expected - 1, expected + 1);
    }

    [Fact]
    public void SoftDab_FallsOffTowardsEdge()
    {
        var buf = new StrokeBuffer(BigClip);
        new RoundDabRasterizer(0f).Rasterize(new Dab(50, 50, 20, 1f), buf);
        Assert.True(MaskAt(buf, 50, 50) > MaskAt(buf, 58, 50));
        Assert.True(MaskAt(buf, 58, 50) > MaskAt(buf, 66, 50));
    }

    [Fact]
    public void OverlappingDabs_UseMaximum_NotBuildUp()
    {
        var buf = new StrokeBuffer(BigClip);
        var r = new RoundDabRasterizer(1f);
        r.Rasterize(new Dab(50, 50, 10, 0.5f), buf);
        r.Rasterize(new Dab(51, 50, 10, 0.5f), buf);
        Assert.Equal(128, MaskAt(buf, 50, 50));
    }

    [Fact]
    public void Dab_StraddlesTiles_AndRespectsClip()
    {
        var buf = new StrokeBuffer(new PixelRect(0, 0, 300, 300));
        new RoundDabRasterizer(1f).Rasterize(new Dab(256, 2, 10, 1f), buf);
        Assert.Equal(new[] { new TileCoord(0, 0), new TileCoord(1, 0) }, buf.Tiles.OrderBy(t => t.X));
        Assert.Equal(255, MaskAt(buf, 255, 0));
        Assert.Equal(255, MaskAt(buf, 256, 0));
        Assert.Equal(0, MaskAt(buf, 256, -1)); // clipped: no tile row -1
    }

    private static uint[] Merge(uint before, byte mask, uint color, StrokeMode mode, bool alphaLock)
    {
        var src = new uint[Tile.PixelCount]; Array.Fill(src, before);
        var m = new byte[Tile.PixelCount]; Array.Fill(m, mask);
        var outp = new uint[Tile.PixelCount];
        StrokeMerge.Apply(src, m, color, mode, alphaLock, outp);
        return outp;
    }

    [Fact]
    public void Paint_OverTransparent_GivesPremultipliedColour()
    {
        uint red = Rgba.Pack(255, 0, 0, 255);
        Assert.Equal(Rgba.Pack(128, 0, 0, 128), Merge(0, 128, red, StrokeMode.Paint, false)[0]);
    }

    [Fact]
    public void Erase_RemovesProportionally()
    {
        uint blue = Rgba.Pack(0, 0, 255, 255);
        Assert.Equal(Rgba.Pack(0, 0, 127, 127), Merge(blue, 128, 0, StrokeMode.Erase, false)[0]);
        Assert.Equal(0u, Merge(blue, 255, 0, StrokeMode.Erase, false)[0]);
    }

    [Fact]
    public void AlphaLock_KeepsAlpha_AndSkipsTransparent()
    {
        uint red = Rgba.Pack(255, 0, 0, 255);
        uint halfBlue = Rgba.Premultiply(Rgba.Pack(0, 0, 255, 128));
        var result = Merge(halfBlue, 255, red, StrokeMode.Paint, alphaLock: true)[0];
        Assert.Equal(Rgba.A(halfBlue), Rgba.A(result));
        Assert.Equal(Rgba.A(halfBlue), Rgba.R(result)); // fully recoloured red at the same alpha
        Assert.Equal(0u, Merge(0, 255, red, StrokeMode.Paint, alphaLock: true)[0]);
        Assert.Equal(halfBlue, Merge(halfBlue, 255, red, StrokeMode.Erase, alphaLock: true)[0]);
    }

    [Fact]
    public void Merge_EmptyMask_CopiesBefore()
    {
        var src = new uint[Tile.PixelCount]; Array.Fill(src, 0xFF00FF00u);
        var outp = new uint[Tile.PixelCount];
        StrokeMerge.Apply(src, default, 0, StrokeMode.Paint, false, outp);
        Assert.Equal(src, outp);
    }
}
