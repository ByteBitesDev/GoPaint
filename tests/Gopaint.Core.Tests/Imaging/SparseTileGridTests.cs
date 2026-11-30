using Gopaint.Core.Imaging;

namespace Gopaint.Core.Tests.Imaging;

public class SparseTileGridTests
{
    private static readonly uint Red = Rgba.Pack(255, 0, 0, 255);
    private static readonly uint Blue = Rgba.Pack(0, 0, 255, 255);

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(255, 255, 0, 0)]
    [InlineData(256, 0, 1, 0)]
    [InlineData(-1, -1, -1, -1)]
    [InlineData(-256, -257, -1, -2)]
    public void TileCoord_FromPixel_FloorsCorrectly(int x, int y, int tx, int ty) =>
        Assert.Equal(new TileCoord(tx, ty), TileCoord.FromPixel(x, y));

    [Fact]
    public void CoveredTiles_SpansPartialTiles()
    {
        var tiles = new PixelRect(250, 0, 10, 300).CoveredTiles().ToList();
        Assert.Equal(new[] { new TileCoord(0, 0), new TileCoord(1, 0), new TileCoord(0, 1), new TileCoord(1, 1) }, tiles);
    }

    [Fact]
    public void GetTileForWrite_CreatesMissingTile()
    {
        var grid = new SparseTileGrid();
        var t = grid.GetTileForWrite(new TileCoord(2, 3));
        t.WritablePixels[0] = Red;
        Assert.Equal(Red, grid.GetPixel(512, 768));
        Assert.Equal(1, grid.TileCount);
    }

    [Fact]
    public void Clone_SharesTiles_AndWritesDoNotLeakBetweenCopies()
    {
        var original = new SparseTileGrid();
        original.GetTileForWrite(new TileCoord(0, 0)).WritablePixels[5] = Red;

        var copy = original.Clone();
        Assert.Same(original.GetTile(new TileCoord(0, 0)), copy.GetTile(new TileCoord(0, 0)));

        copy.GetTileForWrite(new TileCoord(0, 0)).WritablePixels[5] = Blue;
        original.GetTileForWrite(new TileCoord(0, 0)).WritablePixels[6] = Blue;

        Assert.Equal(Red, original.GetPixel(5, 0));
        Assert.Equal(Blue, copy.GetPixel(5, 0));
        Assert.Equal(0u, copy.GetPixel(6, 0));
    }

    [Fact]
    public void CaptureTile_KeepsSnapshotIntactAfterLaterWrites()
    {
        var grid = new SparseTileGrid();
        var c = new TileCoord(0, 0);
        grid.GetTileForWrite(c).WritablePixels[0] = Red;

        var snapshot = grid.CaptureTile(c)!;
        grid.GetTileForWrite(c).WritablePixels[0] = Blue;

        Assert.Equal(Red, snapshot[0, 0]);
        Assert.Equal(Blue, grid.GetPixel(0, 0));

        grid.SetTile(c, snapshot); // undo
        Assert.Equal(Red, grid.GetPixel(0, 0));
    }

    [Fact]
    public void FrozenTile_RejectsWrites()
    {
        var t = new Tile().Freeze();
        Assert.Throws<InvalidOperationException>(() => t.WritablePixels[0] = Red);
    }

    [Fact]
    public void WriteStraightPixels_PremultipliesAndSkipsTransparentTiles()
    {
        const int w = 600, h = 10;
        var px = new uint[w * h];
        px[0] = Rgba.Pack(200, 100, 50, 128); // only tile (0,0) gets content
        var grid = new SparseTileGrid();

        grid.WriteStraightPixels(0, 0, w, h, px);

        Assert.Equal(1, grid.TileCount);
        Assert.Equal(Rgba.Premultiply(px[0]), grid.GetPixel(0, 0));
    }

    [Fact]
    public void Prune_RemovesEmptyTiles()
    {
        var grid = new SparseTileGrid();
        grid.GetTileForWrite(new TileCoord(0, 0));
        grid.GetTileForWrite(new TileCoord(1, 0)).WritablePixels[0] = Red;
        grid.Prune();
        Assert.Equal(new[] { new TileCoord(1, 0) }, grid.Coords);
    }
}
