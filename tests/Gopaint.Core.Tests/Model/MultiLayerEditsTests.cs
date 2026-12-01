using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.Core.Tests.Model;

public class MultiLayerEditsTests
{
    private const int W = 300, H = 200;

    private static uint[] Pattern(int seed) =>
        Enumerable.Range(0, W * H).Select(i =>
        {
            int x = i % W, y = i / W;
            return (x * (seed + 3) + y * (seed + 5)) % 7 < 3 ? Rgba.Pack((byte)(40 * seed), (byte)(200 - 30 * seed), (byte)(x % 256), (byte)(90 + 30 * seed)) : 0u;
        }).ToArray();

    private static Document Doc(int layers)
    {
        var b = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Enumerable.Repeat(Rgba.Pack(250, 250, 250, 255), W * H).ToArray());
        for (int i = 1; i < layers; i++) b.AddRasterLayer($"L{i}", 0.6f + 0.1f * i, Pattern(i));
        return b.Build();
    }

    private static string Names(Document doc) => string.Join(",", doc.Layers.Select(l => l.Name));

    private static uint[] Pixels(RasterLayer l)
    {
        var px = new uint[W * H];
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) px[y * W + x] = l.Track.CelAt(0)!.Grid.GetPixel(x, y);
        return px;
    }

    [Fact]
    public void Macro_IsOneUndoStep_AndRedoes()
    {
        var doc = Doc(4);
        var history = new CommandHistory();
        var macro = MultiLayerEdits.Reorder(doc, doc.Layers.Reverse().ToList())!;
        Assert.Equal("L3,L2,L1,Paper", Names(doc)); // applied while built
        history.Execute(macro);                       // first Do is a no-op
        Assert.Equal("L3,L2,L1,Paper", Names(doc));
        history.Undo();
        Assert.Equal("Paper,L1,L2,L3", Names(doc));
        history.Redo();
        Assert.Equal("L3,L2,L1,Paper", Names(doc));
        Assert.Equal(1, history.UndoCount);
    }

    [Fact]
    public void MoveBlock_KeepsOrder_AboveAndBelow()
    {
        var doc = Doc(5); // Paper,L1,L2,L3,L4
        var l = doc.Layers;
        var history = new CommandHistory();
        history.Execute(MultiLayerEdits.MoveBlock(doc, new[] { l[1], l[3] }, l[4], above: true)!);
        Assert.Equal("Paper,L2,L4,L1,L3", Names(doc));
        history.Execute(MultiLayerEdits.MoveBlock(doc, new[] { doc.Layers[3], doc.Layers[4] }, doc.Layers[0], above: false)!);
        Assert.Equal("L1,L3,Paper,L2,L4", Names(doc));
        Assert.Null(MultiLayerEdits.MoveBlock(doc, new[] { doc.Layers[0] }, doc.Layers[1], above: false)); // already there
    }

    [Fact]
    public void Merge_EqualsSuccessiveMergeDowns()
    {
        var a = Doc(4);
        var b = Doc(4);
        var history = new CommandHistory();
        history.Execute(MultiLayerEdits.Merge(a, new[] { (RasterLayer)a.Layers[3], (RasterLayer)a.Layers[1], (RasterLayer)a.Layers[2] }, out var blocker)!);
        Assert.Equal(MergeDownBlocker.None, blocker);

        history.Execute(new MergeDownCommand(b, (RasterLayer)b.Layers[2]));
        history.Execute(new MergeDownCommand(b, (RasterLayer)b.Layers[2]));

        Assert.Equal("Paper,L1", Names(a));
        Assert.Equal(Pixels((RasterLayer)b.Layers[1]), Pixels((RasterLayer)a.Layers[1]));
    }

    [Fact]
    public void Merge_NonContiguous_MovesBetweenLayersAbove()
    {
        var doc = Doc(4); // Paper,L1,L2,L3
        new CommandHistory().Execute(MultiLayerEdits.Merge(doc, new[] { (RasterLayer)doc.Layers[1], (RasterLayer)doc.Layers[3] }, out _)!);
        Assert.Equal("Paper,L1,L2", Names(doc));
    }

    [Fact]
    public void Merge_Blocked_LeavesDocumentUntouched()
    {
        var doc = Doc(4);
        var history = new CommandHistory();
        history.Execute(new SetLayerPropertiesCommand(doc, doc.Layers[3], doc.Layers[3].Properties with { Visible = false }));
        var before = Names(doc);
        var px = Pixels((RasterLayer)doc.Layers[1]);
        Assert.Null(MultiLayerEdits.Merge(doc, new[] { (RasterLayer)doc.Layers[1], (RasterLayer)doc.Layers[3] }, out var blocker));
        Assert.Equal(MergeDownBlocker.Hidden, blocker);
        Assert.Equal(before, Names(doc));
        Assert.Equal(px, Pixels((RasterLayer)doc.Layers[1]));
    }

    [Fact]
    public void Delete_RefusesToDeleteEverything()
    {
        var doc = Doc(3);
        Assert.Null(MultiLayerEdits.Delete(doc, doc.Layers.ToList()));
        var history = new CommandHistory();
        history.Execute(MultiLayerEdits.Delete(doc, new[] { doc.Layers[0], doc.Layers[2] })!);
        Assert.Equal("L1", Names(doc));
        history.Undo();
        Assert.Equal("Paper,L1,L2", Names(doc));
    }

    [Fact]
    public void Duplicate_PutsEachCopyAboveItsSource()
    {
        var doc = Doc(3);
        new CommandHistory().Execute(MultiLayerEdits.Duplicate(doc, new[] { (RasterLayer)doc.Layers[2], (RasterLayer)doc.Layers[0] }, out var copies)!);
        Assert.Equal("Paper,Paper copy,L1,L2,L2 copy", Names(doc));
        Assert.Equal(new[] { "Paper copy", "L2 copy" }, copies.Select(c => c.Name));
    }

    [Fact]
    public void SetProperties_SkipsUnchanged()
    {
        var doc = Doc(3);
        Assert.Null(MultiLayerEdits.SetProperties(doc, doc.Layers.ToList(), p => p with { Visible = true }, "Show"));
        var m = MultiLayerEdits.SetProperties(doc, doc.Layers.ToList(), p => p with { Visible = false }, "Hide")!;
        Assert.Equal(3, m.StepCount);
        Assert.All(doc.Layers, l => Assert.False(l.Visible));
    }

    [Fact]
    public void Thumbnail_AveragesCoveredPixels()
    {
        var grid = new SparseTileGrid();
        var px = new uint[W * H];
        for (int y = 0; y < H; y++) for (int x = 0; x < W / 2; x++) px[y * W + x] = Rgba.Pack(255, 0, 0, 255);
        grid.WriteStraightPixels(0, 0, W, H, px);
        var (tw, th) = Thumbnail.FitSize(W, H, 30, 30);
        Assert.Equal((30, 20), (tw, th));
        var t = Thumbnail.Render(grid, W, H, tw, th);
        Assert.Equal(Rgba.Pack(255, 0, 0, 255), t[0]);
        Assert.Equal(0u, t[tw - 1]);
        Assert.All(Thumbnail.Render(null, W, H, tw, th), p => Assert.Equal(0u, p));
    }
}
