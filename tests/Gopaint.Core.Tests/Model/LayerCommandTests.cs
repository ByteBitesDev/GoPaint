using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Tests.Model;

public class LayerCommandTests
{
    private static Document ThreeLayers() => new DocumentBuilder(300, 300)
        .AddRasterLayer("A").AddRasterLayer("B").AddRasterLayer("C").Build();

    private static string Names(Document doc) => string.Join(",", doc.Layers.Select(l => l.Name));

    private static void Paint(Document doc, CommandHistory history, RasterLayer layer, float x, float y, uint color)
    {
        var s = new StrokeSession(doc, layer, 0, new BrushSettings { Diameter = 30, Color = color }, StrokeMode.Paint);
        s.Add(new StrokeSample(x, y, 1f));
        history.Execute(s.End()!);
    }

    [Fact]
    public void AddLayer_InsertsAtIndex_UndoRedoKeepsSameObject()
    {
        var doc = ThreeLayers();
        var history = new CommandHistory();
        var events = new List<LayersChangedEventArgs>();
        doc.LayersChanged += events.Add;

        var add = AddLayerCommand.NewRaster(doc, 1, "New");
        history.Execute(add);
        Assert.Equal("A,New,B,C", Names(doc));
        Assert.NotNull(((RasterLayer)add.Layer).Track.CelAt(0));
        Assert.Equal(LayerChangeKind.Structure, Assert.Single(events).Kind);

        history.Undo();
        Assert.Equal("A,B,C", Names(doc));
        history.Redo();
        Assert.Same(add.Layer, doc.Layers[1]);
        Assert.Equal(3, events.Count);
    }

    [Fact]
    public void RemoveAndMove_UndoRestoresOrder()
    {
        var doc = ThreeLayers();
        var history = new CommandHistory();
        var b = doc.Layers[1];

        history.Execute(new RemoveLayerCommand(doc, b));
        Assert.Equal("A,C", Names(doc));
        history.Undo();
        Assert.Equal("A,B,C", Names(doc));
        Assert.Same(b, doc.Layers[1]);

        history.Execute(new MoveLayerCommand(doc, doc.Layers[0], 2));
        Assert.Equal("B,C,A", Names(doc));
        history.Execute(new MoveLayerCommand(doc, doc.Layers[2], 1));
        Assert.Equal("B,A,C", Names(doc));
        history.Undo();
        history.Undo();
        Assert.Equal("A,B,C", Names(doc));
    }

    [Fact]
    public void StrokeOnRemovedLayer_UndoesCleanlyAfterRestore()
    {
        var doc = ThreeLayers();
        var history = new CommandHistory();
        var b = (RasterLayer)doc.Layers[1];
        Paint(doc, history, b, 100, 100, Rgba.Pack(255, 0, 0, 255));
        history.Execute(new RemoveLayerCommand(doc, b));
        history.Undo(); // restore layer
        history.Undo(); // undo stroke on it
        Assert.Equal(0, b.Track.CelAt(0)!.Grid.TileCount);
        Assert.Same(b, doc.Layers[1]);
    }

    [Fact]
    public void Duplicate_SharesTilesCopyOnWrite_AndIsIndependent()
    {
        var doc = ThreeLayers();
        var history = new CommandHistory();
        var a = (RasterLayer)doc.Layers[0];
        a.BlendMode = BlendMode.Multiply;
        a.Opacity = 0.5f;
        Paint(doc, history, a, 100, 100, Rgba.Pack(255, 0, 0, 255));

        var dup = AddLayerCommand.Duplicate(doc, a);
        history.Execute(dup);
        var copy = (RasterLayer)dup.Layer;
        Assert.Equal("A,A copy,B,C", Names(doc));
        Assert.Equal(BlendMode.Multiply, copy.BlendMode);
        Assert.Equal(0.5f, copy.Opacity);
        Assert.NotEqual(a.Id, copy.Id);

        var srcCel = a.Track.CelAt(0)!;
        var copyCel = copy.Track.CelAt(0)!;
        Assert.NotEqual(srcCel.Id, copyCel.Id);
        var coord = TileCoord.FromPixel(100, 100);
        Assert.Same(srcCel.Grid.GetTile(coord), copyCel.Grid.GetTile(coord)); // shared, no pixel copy

        // Painting on the copy must not change the source.
        uint before = srcCel.Grid.GetPixel(100, 100);
        Paint(doc, history, copy, 100, 100, Rgba.Pack(0, 0, 255, 255));
        Assert.Equal(before, srcCel.Grid.GetPixel(100, 100));
        Assert.NotEqual(before, copyCel.Grid.GetPixel(100, 100));
    }

    [Fact]
    public void Duplicate_KeepsKeysAndCycles()
    {
        var doc = ThreeLayers();
        var a = (RasterLayer)doc.Layers[0];
        var cel0 = a.Track.CelAt(0)!;
        var cel1 = new RasterCel(doc.NewCelId(), new SparseTileGrid());
        a.Track.AddCel(cel1);
        a.Track.SetKey(2, cel1.Id);
        a.Track.SetKey(4, null);
        a.Track.SetKey(6, cel0.Id); // cycle back

        var copy = (RasterLayer)AddLayerCommand.Duplicate(doc, a).Layer;
        Assert.Equal(new[] { 0, 2, 4, 6 }, copy.Track.Keys.Select(k => k.Key));
        Assert.Null(copy.Track.CelAt(5));
        Assert.Same(copy.Track.CelAt(0), copy.Track.CelAt(7));
        Assert.Equal(2, copy.Track.Library.Count);
    }

    [Fact]
    public void SetProperties_ReportsKind_AndMergesSliderDrag()
    {
        var doc = ThreeLayers();
        var history = new CommandHistory();
        var layer = doc.Layers[2];
        var kinds = new List<LayerChangeKind>();
        doc.LayersChanged += e => kinds.Add(e.Kind);

        history.Execute(new SetLayerPropertiesCommand(doc, layer, layer.Properties with { Opacity = 0.9f }));
        history.Execute(new SetLayerPropertiesCommand(doc, layer, layer.Properties with { Opacity = 0.7f }), mergeWithPrevious: true);
        history.Execute(new SetLayerPropertiesCommand(doc, layer, layer.Properties with { Opacity = 0.4f }), mergeWithPrevious: true);
        Assert.Equal(1, history.UndoCount);
        Assert.Equal("Layer opacity", history.NextUndoName);
        Assert.Equal(0.4f, layer.Opacity);
        history.Undo();
        Assert.Equal(1f, layer.Opacity);
        Assert.All(kinds, k => Assert.Equal(LayerChangeKind.Appearance, k));

        kinds.Clear();
        history.Execute(new SetLayerPropertiesCommand(doc, layer, layer.Properties with { Name = "Ink" }));
        history.Execute(new SetLayerPropertiesCommand(doc, layer, layer.Properties with { ClipToBelow = true }));
        Assert.Equal(new[] { LayerChangeKind.Metadata, LayerChangeKind.Structure }, kinds);
        Assert.Equal(2, history.UndoCount); // not merged without the flag
    }

    [Fact]
    public void Merge_DoesNotCrossLayers_OrUndoneSteps()
    {
        var doc = ThreeLayers();
        var history = new CommandHistory();
        Layer a = doc.Layers[0], b = doc.Layers[1];
        history.Execute(new SetLayerPropertiesCommand(doc, a, a.Properties with { Opacity = 0.5f }));
        history.Execute(new SetLayerPropertiesCommand(doc, b, b.Properties with { Opacity = 0.5f }), mergeWithPrevious: true);
        Assert.Equal(2, history.UndoCount);

        history.Undo();
        history.Execute(new SetLayerPropertiesCommand(doc, a, a.Properties with { Opacity = 0.2f }), mergeWithPrevious: true);
        Assert.Equal(2, history.UndoCount);
        Assert.Equal(0, history.RedoCount);
    }

    [Fact]
    public void HiddenBase_HidesClippedLayer_InFrameComposite()
    {
        uint white = Rgba.Pack(255, 255, 255, 255), red = Rgba.Pack(255, 0, 0, 255), paper = Rgba.Pack(10, 10, 10, 255);
        var doc = new DocumentBuilder(256, 256)
            .AddRasterLayer("Paper", 1f, Enumerable.Repeat(paper, 256 * 256).ToArray())
            .AddRasterLayer("Base", 1f, Enumerable.Repeat(white, 256 * 256).ToArray())
            .AddRasterLayer("Clipped", 1f, Enumerable.Repeat(red, 256 * 256).ToArray())
            .Build();
        doc.Layers[2].ClipToBelow = true;
        var dst = new uint[Tile.PixelCount];

        FrameCompositor.CompositeTile(doc, 0, new TileCoord(0, 0), dst);
        Assert.Equal(red, dst[0]);

        doc.Layers[1].Visible = false;
        FrameCompositor.CompositeTile(doc, 0, new TileCoord(0, 0), dst);
        Assert.Equal(paper, dst[0]);
    }
}
