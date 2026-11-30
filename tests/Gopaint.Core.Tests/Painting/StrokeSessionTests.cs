using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Tests.Painting;

public class StrokeSessionTests
{
    private static readonly uint Red = Rgba.Pack(255, 0, 0, 255);
    private static readonly BrushSettings Brush = new() { Diameter = 20, Hardness = 1, Color = Rgba.Pack(255, 0, 0, 255) };

    private static (Document Doc, RasterLayer Layer, CommandHistory History) NewDoc()
    {
        var doc = new DocumentBuilder(600, 300).AddRasterLayer("Ink").Build();
        return (doc, (RasterLayer)doc.Layers[0], new CommandHistory());
    }

    private static StrokeCommand? Draw(Document doc, RasterLayer layer, StrokeMode mode, BrushSettings brush,
        params (float X, float Y)[] points)
    {
        var s = new StrokeSession(doc, layer, 0, brush, mode);
        foreach (var (x, y) in points) s.Add(new StrokeSample(x, y, 1f));
        return s.End();
    }

    private static uint[] Composite(Document doc, TileCoord c, StrokePreview? preview = null)
    {
        var dst = new uint[Tile.PixelCount];
        FrameCompositor.CompositeTile(doc, 0, c, dst, preview);
        return dst;
    }

    [Fact]
    public void Stroke_DoesNotTouchDocumentUntilExecuted()
    {
        var (doc, layer, history) = NewDoc();
        var cmd = Draw(doc, layer, StrokeMode.Paint, Brush, (20, 20), (400, 20));
        Assert.NotNull(cmd);
        Assert.Equal(0, layer.Track.CelAt(0)!.Grid.TileCount);

        history.Execute(cmd!);
        var grid = layer.Track.CelAt(0)!.Grid;
        Assert.Equal(Red, grid.GetPixel(100, 20));
        Assert.Equal(Red, grid.GetPixel(300, 20)); // crossed into tile (1,0)
        Assert.Equal(0u, grid.GetPixel(100, 60));
    }

    [Fact]
    public void Preview_MatchesCommittedResult()
    {
        var (doc, layer, history) = NewDoc();
        var session = new StrokeSession(doc, layer, 0, Brush with { Hardness = 0.3f }, StrokeMode.Paint);
        foreach (var (x, y) in new[] { (10f, 10f), (200f, 150f), (500f, 40f) }) session.Add(new StrokeSample(x, y, 0.7f));

        var previewTile = Composite(doc, new TileCoord(0, 0), session.Preview);
        history.Execute(session.End()!);
        Assert.Equal(previewTile, Composite(doc, new TileCoord(0, 0)));
    }

    [Fact]
    public void UndoRedo_RestoreExactPixels_AndRaiseEvents()
    {
        var (doc, layer, history) = NewDoc();
        var changed = new List<TilesChangedEventArgs>();
        doc.TilesChanged += changed.Add;

        history.Execute(Draw(doc, layer, StrokeMode.Paint, Brush, (20, 20), (100, 20))!);
        var afterFirst = Composite(doc, new TileCoord(0, 0));
        history.Execute(Draw(doc, layer, StrokeMode.Paint, Brush with { Color = Rgba.Pack(0, 0, 255, 255) }, (20, 20), (20, 200))!);

        Assert.True(history.Undo());
        Assert.Equal(afterFirst, Composite(doc, new TileCoord(0, 0)));
        Assert.True(history.Undo());
        Assert.Equal(0, layer.Track.CelAt(0)!.Grid.TileCount);
        Assert.False(history.CanUndo);

        Assert.True(history.Redo());
        Assert.Equal(afterFirst, Composite(doc, new TileCoord(0, 0)));
        Assert.Equal(5, changed.Count); // 2 executes + 2 undos + 1 redo
    }

    [Fact]
    public void Erase_ToNothing_DropsTiles()
    {
        var (doc, layer, history) = NewDoc();
        history.Execute(Draw(doc, layer, StrokeMode.Paint, Brush with { Diameter = 4 }, (10, 10), (12, 10))!);
        history.Execute(Draw(doc, layer, StrokeMode.Erase, Brush with { Diameter = 60 }, (11, 10))!);
        Assert.Equal(0, layer.Track.CelAt(0)!.Grid.TileCount);
    }

    [Fact]
    public void ErasingEmptyCanvas_ProducesNoCommand()
    {
        var (doc, layer, _) = NewDoc();
        Assert.Null(Draw(doc, layer, StrokeMode.Erase, Brush, (10, 10), (100, 100)));
    }

    [Fact]
    public void StrokeOutsideCanvas_IsClipped()
    {
        var (doc, layer, _) = NewDoc();
        Assert.Null(Draw(doc, layer, StrokeMode.Paint, Brush, (-100, -100), (-50, -80)));
    }

    [Fact]
    public void History_RedoClearedByNewCommand_AndStepLimitEnforced()
    {
        var (doc, layer, _) = NewDoc();
        var history = new CommandHistory(maxSteps: 3);
        for (int i = 0; i < 5; i++)
            history.Execute(Draw(doc, layer, StrokeMode.Paint, Brush, (10 + i * 30, 10), (10 + i * 30, 50))!);
        Assert.Equal(3, history.UndoCount);

        history.Undo();
        Assert.True(history.CanRedo);
        history.Execute(Draw(doc, layer, StrokeMode.Paint, Brush, (10, 100), (50, 100))!);
        Assert.False(history.CanRedo);
    }

    [Fact]
    public void History_MemoryBudgetDropsOldest()
    {
        var (doc, layer, _) = NewDoc();
        long oneTile = Tile.PixelCount * 4;
        var history = new CommandHistory(maxSteps: 100, maxBytes: oneTile * 2);
        for (int i = 0; i < 4; i++) // each stroke touches one tile
            history.Execute(Draw(doc, layer, StrokeMode.Paint, Brush, (20 + i * 40, 20), (20 + i * 40, 40))!);
        Assert.Equal(2, history.UndoCount);
    }
}
