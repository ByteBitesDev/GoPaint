using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Tests.Painting;

public class FloodFillTests
{
    private const int W = 300, H = 200;
    private static readonly uint Ink = Rgba.Pack(20, 20, 30, 255), Red = Rgba.Pack(255, 0, 0, 255);

    /// <summary>Straight-alpha image with a square outline (x 50..149, y 50..149) of the given thickness, and an optional gap in its top edge.</summary>
    private static uint[] Square(int thickness = 3, int gap = 0)
    {
        var px = new uint[W * H];
        for (int y = 50; y < 150; y++)
            for (int x = 50; x < 150; x++)
            {
                bool edge = x < 50 + thickness || x >= 150 - thickness || y < 50 + thickness || y >= 150 - thickness;
                bool inGap = y < 50 + thickness && x >= 100 && x < 100 + gap;
                if (edge && !inGap) px[y * W + x] = Ink;
            }
        return px;
    }

    private static uint[] Premultiplied(uint[] straight) => Array.ConvertAll(straight, Rgba.Premultiply);

    private static byte[] Mask(uint[] straight, int x, int y, int tolerance = 25, int gaps = 0, int expand = 0) =>
        FloodFill.ComputeMask(Premultiplied(straight), W, H, x, y, tolerance, gaps, expand);

    private static bool At(byte[] mask, int x, int y) => mask[y * W + x] != 0;

    [Fact]
    public void FillsInsideClosedShape_Only()
    {
        var m = Mask(Square(), 100, 100);
        Assert.True(At(m, 100, 100));
        Assert.True(At(m, 53, 53));   // right against the border
        Assert.False(At(m, 51, 100)); // the border itself
        Assert.False(At(m, 10, 10));  // outside
    }

    [Fact]
    public void Tolerance_DecidesWhatCountsAsTheSameColour()
    {
        var px = new uint[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                px[y * W + x] = Rgba.Pack((byte)(x < 150 ? 200 : 230), 200, 200, 255); // two flat halves 30 apart
        Assert.False(At(Mask(px, 10, 10, tolerance: 25), 200, 10));
        Assert.True(At(Mask(px, 10, 10, tolerance: 30), 200, 10));
    }

    [Fact]
    public void Gap_LeaksWithoutClosing_AndHoldsWithIt()
    {
        var shape = Square(gap: 4);
        Assert.True(At(Mask(shape, 100, 100), 10, 10)); // leaks through the gap

        var closed = Mask(shape, 100, 100, gaps: 3);
        Assert.False(At(closed, 10, 10));
        Assert.False(At(closed, 100, 30));  // not far out of the gap either
        Assert.True(At(closed, 100, 100));
        Assert.True(At(closed, 53, 100));   // grown back to the border along the edges
        Assert.True(At(closed, 146, 120));

        // Growing back can't reach into sharp inner corners; expand covers them (and leaks past a gap by ≤ expand).
        Assert.False(At(closed, 53, 53));
        var expanded = Mask(shape, 100, 100, gaps: 3, expand: 1);
        Assert.True(At(expanded, 53, 53));
        Assert.True(At(expanded, 146, 146));
        Assert.False(At(expanded, 100, 40));
        Assert.False(At(expanded, 10, 10));
    }

    [Fact]
    public void Gap_ClickNearBorder_FallsBackToPlainFill()
    {
        var m = Mask(Square(), 54, 100, gaps: 5); // 1 px from the inner edge: inside the gap radius
        Assert.True(At(m, 100, 100));
        Assert.False(At(m, 10, 10));
    }

    [Fact]
    public void Expand_GrowsUnderBorder_ButNotIntoTheNextArea()
    {
        var thin = Square(thickness: 1);
        Assert.False(At(Mask(thin, 100, 100), 50, 100));
        var m = Mask(thin, 100, 100, expand: 4);
        Assert.True(At(m, 50, 100));   // the 1 px line is covered
        Assert.False(At(m, 49, 100));  // the outside area is fillable, so growth stops at the line
        var thick = Mask(Square(thickness: 6), 100, 100, expand: 2);
        Assert.True(At(thick, 54, 100));
        Assert.False(At(thick, 53, 100));
    }

    // ---------------------------------------------------------------- integration

    private static (Document Doc, RasterLayer Lines, RasterLayer Colour) Doc(uint[] lines) =>
        Doc(new DocumentBuilder(W, H).AddRasterLayer("Lines", 1f, lines).AddRasterLayer("Colour").Build());

    private static (Document, RasterLayer, RasterLayer) Doc(Document d) => (d, (RasterLayer)d.Layers[0], (RasterLayer)d.Layers[1]);

    [Fact]
    public void PictureSource_StopsAtOtherLayersLines_ActiveLayerSourceDoesNot()
    {
        var (doc, _, colour) = Doc(Square());
        var history = new CommandHistory();
        var fill = FloodFill.Create(doc, colour, 0, 100, 100, Red, new FillSettings { Expand = 0 })!;
        Assert.Equal("Fill", fill.Name);
        history.Execute(fill);
        var grid = colour.Track.CelAt(0)!.Grid;
        Assert.Equal(Red, grid.GetPixel(100, 100));
        Assert.Equal(0u, grid.GetPixel(10, 10));

        history.Undo();
        Assert.Equal(0u, grid.GetPixel(100, 100));
        history.Execute(FloodFill.Create(doc, colour, 0, 100, 100, Red, new FillSettings { Source = FillSource.ActiveLayer })!);
        Assert.Equal(Red, grid.GetPixel(10, 10)); // the colour layer is empty: everything is one region
    }

    [Fact]
    public void Fill_NoChange_OrOffCanvas_ReturnsNull()
    {
        var (doc, _, colour) = Doc(Square());
        Assert.Null(FloodFill.Create(doc, colour, 0, -1, 5, Red, new FillSettings()));
        // Expand 0: with expand, each click on a colour layer above the lines would grow another pixel under them.
        var exact = new FillSettings { Expand = 0 };
        new CommandHistory().Execute(FloodFill.Create(doc, colour, 0, 100, 100, Red, exact)!);
        Assert.Null(FloodFill.Create(doc, colour, 0, 100, 100, Red, exact));
    }

    [Fact]
    public void Fill_RespectsAlphaLock()
    {
        var (doc, lines, _) = Doc(Square());
        new CommandHistory().Execute(new SetLayerPropertiesCommand(doc, lines, lines.Properties with { AlphaLock = true }));
        var fill = FloodFill.Create(doc, lines, 0, 10, 10, Red, new FillSettings { Source = FillSource.ActiveLayer, Expand = 0 });
        Assert.Null(fill); // the outside region is transparent on Lines: alpha lock leaves it alone
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(4, 2)]
    [InlineData(5, 3)]
    [InlineData(20, 10)]
    [InlineData(99, 10)]
    public void CloseGaps_IsAGapWidth(int gaps, int radius) =>
        Assert.Equal(radius, new FillSettings { CloseGaps = gaps }.CloseGapRadius);

    [Fact]
    public void FillOnBlankFrame_MergesIntoTheNewDrawing()
    {
        var (doc, _, colour) = Doc(Square());
        var history = new CommandHistory();
        history.Execute(TrackEditCommand.RemoveKey(doc, colour, 0)!);
        history.Execute(TrackEditCommand.DrawingForStroke(doc, colour, 0)!);
        history.Execute(FloodFill.Create(doc, colour, 0, 100, 100, Red, new FillSettings())!, mergeWithPrevious: true);
        Assert.Equal(2, history.UndoCount);
        Assert.Equal("Fill", history.NextUndoName);
        history.Undo();
        Assert.Null(colour.Track.CelAt(0));
    }

    [Fact]
    public void SamplePixel_ReturnsTheVisibleComposite()
    {
        var (doc, lines, _) = Doc(Square());
        Assert.Equal(Rgba.Premultiply(Ink), FrameCompositor.SamplePixel(doc, 0, 51, 100));
        Assert.Equal(0u, FrameCompositor.SamplePixel(doc, 0, 100, 100));
        Assert.Equal(0u, FrameCompositor.SamplePixel(doc, 0, W, 0));
        new CommandHistory().Execute(new SetLayerPropertiesCommand(doc, lines, lines.Properties with { Opacity = 0.5f }));
        Assert.InRange(Rgba.A(FrameCompositor.SamplePixel(doc, 0, 51, 100)), 127, 129);
    }
}
