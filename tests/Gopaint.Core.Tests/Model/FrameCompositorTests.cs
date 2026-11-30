using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.Core.Tests.Model;

public class FrameCompositorTests
{
    private static uint[] SolidImage(int w, int h, uint straight) => Enumerable.Repeat(straight, w * h).ToArray();

    [Fact]
    public void Builder_CreatesLayerWithKeyAtFrameZero()
    {
        var doc = new DocumentBuilder(100, 50).AddRasterLayer("Ink").Build();
        var layer = Assert.IsType<RasterLayer>(Assert.Single(doc.Layers));
        Assert.Equal("Ink", layer.Name);
        Assert.NotNull(layer.Track.CelAt(0));
        Assert.Equal(0, layer.Track.CelAt(0)!.Grid.TileCount); // empty canvas allocates nothing
    }

    [Fact]
    public void Composite_TopLayerWins_AndHiddenLayersAreSkipped()
    {
        uint red = Rgba.Pack(255, 0, 0, 255), blue = Rgba.Pack(0, 0, 255, 255);
        var doc = new DocumentBuilder(300, 300)
            .AddRasterLayer("Bottom", 1f, SolidImage(300, 300, red))
            .AddRasterLayer("Top", 1f, SolidImage(300, 300, blue))
            .Build();
        var dst = new uint[Tile.PixelCount];

        FrameCompositor.CompositeTile(doc, 0, new TileCoord(0, 0), dst);
        Assert.Equal(blue, dst[0]);

        doc.Layers[1].Visible = false;
        FrameCompositor.CompositeTile(doc, 0, new TileCoord(0, 0), dst);
        Assert.Equal(red, dst[0]);
    }

    [Fact]
    public void Composite_ClearsPixelsOutsideCanvas()
    {
        uint red = Rgba.Pack(255, 0, 0, 255);
        var doc = new DocumentBuilder(300, 260).AddRasterLayer("L", 1f, SolidImage(300, 260, red)).Build();
        var dst = new uint[Tile.PixelCount];
        Array.Fill(dst, 0xDEADBEEF); // garbage must be overwritten

        FrameCompositor.CompositeTile(doc, 0, new TileCoord(1, 1), dst); // covers x 256..511, y 256..511

        Assert.Equal(red, dst[0]);                        // (256,256) inside
        Assert.Equal(red, dst[3 * Tile.Size + 43]);       // (299,259) inside
        Assert.Equal(0u, dst[0 * Tile.Size + 44]);        // (300,256) outside
        Assert.Equal(0u, dst[4 * Tile.Size + 0]);         // (256,260) outside
    }

    [Fact]
    public void Composite_EveryCanvasTileOfOpaqueLayerIsOpaque()
    {
        uint red = Rgba.Pack(255, 0, 0, 255);
        var doc = new DocumentBuilder(1920, 1080).AddRasterLayer("L", 1f, SolidImage(1920, 1080, red)).Build();
        var dst = new uint[Tile.PixelCount];
        foreach (var coord in doc.CanvasTiles)
        {
            FrameCompositor.CompositeTile(doc, 0, coord, dst);
            Assert.Equal(red, dst[0]);
        }
    }

    [Fact]
    public void CanvasTiles_CoverPartialEdgeTiles()
    {
        var doc = new DocumentBuilder(1920, 1080).Build();
        Assert.Equal(8 * 5, doc.CanvasTiles.Count());
    }
}
