using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Tests.Model;

public class MergeDownTests
{
    private const int W = 700, H = 400;
    private static readonly uint Red = Rgba.Pack(255, 0, 0, 255), White = Rgba.Pack(255, 255, 255, 255);

    private static uint[] Fill(int w, int h, Func<int, int, uint> f)
    {
        var px = new uint[w * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) px[y * w + x] = f(x, y);
        return px;
    }

    // Partly overlapping, translucent patterns so some tiles exist in only one of the two layers.
    private static uint LowerPattern(int x, int y) =>
        x < 450 ? ((x / 29 + y / 17) % 3 == 0 ? Rgba.Pack(200, 60, 30, 255) : Rgba.Pack(40, 90, (byte)(y % 256), (byte)(80 + x % 170))) : 0;

    private static uint UpperPattern(int x, int y) =>
        x > 200 ? ((x + 2 * y) % 53 < 20 ? Rgba.Pack(20, 160, 230, (byte)(60 + y % 190)) : (y / 40 % 2 == 0 ? Rgba.Pack(250, 240, 10, 255) : 0)) : 0;

    /// <summary>Lower (bottom, Normal 100%), Upper (active), and a translucent layer above both.</summary>
    private static Document TwoLayerDoc(out RasterLayer lower, out RasterLayer upper)
    {
        var doc = new DocumentBuilder(W, H)
            .AddRasterLayer("Lower", 1f, Fill(W, H, LowerPattern))
            .AddRasterLayer("Upper", 1f, Fill(W, H, UpperPattern))
            .AddRasterLayer("Above", 0.5f, Fill(W, H, (x, y) => (x + y) % 61 < 9 ? Rgba.Pack(20, 90, 220, 200) : 0))
            .Build();
        lower = (RasterLayer)doc.Layers[0];
        upper = (RasterLayer)doc.Layers[1];
        return doc;
    }

    private static RasterCel AddCel(Document doc, RasterLayer layer, Func<int, int, uint> pattern)
    {
        var grid = new SparseTileGrid();
        grid.WriteStraightPixels(0, 0, W, H, Fill(W, H, pattern));
        var cel = new RasterCel(doc.NewCelId(), grid);
        layer.Track.AddCel(cel);
        return cel;
    }

    private static Dictionary<TileCoord, uint[]> Composite(Document doc, int frame)
    {
        var result = new Dictionary<TileCoord, uint[]>();
        foreach (var c in doc.CanvasTiles)
        {
            var dst = new uint[Tile.PixelCount];
            FrameCompositor.CompositeTile(doc, frame, c, dst);
            result[c] = dst;
        }
        return result;
    }

    private static void AssertSamePicture(Dictionary<TileCoord, uint[]> expected, Dictionary<TileCoord, uint[]> actual)
    {
        Assert.Equal(expected.Keys.OrderBy(c => (c.Y, c.X)), actual.Keys.OrderBy(c => (c.Y, c.X)));
        foreach (var (c, px) in expected) Assert.True(px.AsSpan().SequenceEqual(actual[c]), $"tile {c} differs");
    }

    private static uint[] Pixels(SparseTileGrid grid)
    {
        var px = new uint[W * H];
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) px[y * W + x] = grid.GetPixel(x, y);
        return px;
    }

    private static string Keys(RasterLayer layer) =>
        string.Join(",", layer.Track.Keys.Select(k => $"{k.Key}:{k.Value?.Value.ToString() ?? "-"}"));

    public static TheoryData<BlendMode, float, bool> ModesOpacitiesClip()
    {
        var data = new TheoryData<BlendMode, float, bool>();
        foreach (var mode in Enum.GetValues<BlendMode>())
            foreach (var opacity in new[] { 1f, 0.6f, 0.25f, 0f })
                foreach (var clip in new[] { false, true })
                    data.Add(mode, opacity, clip);
        return data;
    }

    [Theory]
    [MemberData(nameof(ModesOpacitiesClip))]
    public void Merge_IntoBottomNormalFullLayer_IsBitIdentical(BlendMode mode, float opacity, bool clip)
    {
        var doc = TwoLayerDoc(out _, out var upper);
        upper.BlendMode = mode;
        upper.Opacity = opacity;
        upper.ClipToBelow = clip;
        var before = Composite(doc, 0);

        new CommandHistory().Execute(new MergeDownCommand(doc, upper));

        Assert.Equal(2, doc.Layers.Count);
        AssertSamePicture(before, Composite(doc, 0));
    }

    /// <summary>
    /// Upper: 0:A 2:B 4:A 6:blank 8:B. Lower: 1:X 5:Y. Union of key frames, one cel per distinct pair.
    /// </summary>
    private static Document TimelineDoc(out RasterLayer lower, out RasterLayer upper,
        out RasterCel a, out RasterCel b, out RasterCel x, out RasterCel y)
    {
        var doc = TwoLayerDoc(out lower, out upper);
        a = upper.Track.CelAt(0)!;
        b = AddCel(doc, upper, (px, py) => px % 90 < 30 && py > 100 ? Rgba.Pack(10, 200, 90, 220) : 0);
        upper.Track.SetKey(2, b.Id);
        upper.Track.SetKey(4, a.Id);
        upper.Track.SetKey(6, null);
        upper.Track.SetKey(8, b.Id);

        x = lower.Track.CelAt(0)!;
        y = AddCel(doc, lower, (px, py) => py < 250 && px < 600 ? Rgba.Pack(90, 30, 160, (byte)(100 + px % 150)) : 0);
        lower.Track.RemoveKey(0);
        lower.Track.SetKey(1, x.Id);
        lower.Track.SetKey(5, y.Id);
        return doc;
    }

    [Fact]
    public void Timeline_OneCelPerPair_CyclesStayShared_PictureUnchanged()
    {
        var doc = TimelineDoc(out var lower, out var upper, out var a, out _, out var x, out var y);
        var before = Enumerable.Range(0, 10).Select(f => Composite(doc, f)).ToArray();

        var merge = new MergeDownCommand(doc, upper);
        new CommandHistory().Execute(merge);

        // (A,-) (A,X) (B,X) (A,Y) (B,Y): five pairs; frame 4 re-exposes (A,X) and 6 shows plain Y.
        Assert.Equal(5, merge.NewCels.Count);
        Assert.Equal(new[] { 0, 1, 2, 4, 5, 6, 8 }, lower.Track.Keys.Select(k => k.Key));
        Assert.Same(lower.Track.CelAt(1), lower.Track.CelAt(4));
        Assert.Same(y, lower.Track.CelAt(6));
        Assert.DoesNotContain(x.Id, lower.Track.Library.Keys);  // no longer exposed anywhere
        Assert.Contains(y.Id, lower.Track.Library.Keys);
        Assert.Equal(6, lower.Track.Library.Count);
        var coord = new TileCoord(1, 0);
        Assert.NotNull(a.Grid.GetTile(coord));
        Assert.Same(a.Grid.GetTile(coord), lower.Track.CelAt(0)!.Grid.GetTile(coord)); // upper over transparent

        for (int f = 0; f < 10; f++) AssertSamePicture(before[f], Composite(doc, f));
    }

    [Fact]
    public void Timeline_RedundantUpperKeys_AreNotAdded()
    {
        var doc = TwoLayerDoc(out var lower, out var upper);
        var a = upper.Track.CelAt(0)!;
        var x = lower.Track.CelAt(0)!;
        upper.Track.SetKey(3, a.Id);  // same pair as frame 0
        upper.Track.SetKey(5, null);  // upper goes blank: lower's cel shows again
        upper.Track.SetKey(7, null);  // still blank
        new CommandHistory().Execute(new MergeDownCommand(doc, upper));
        Assert.Equal(new[] { 0, 5 }, lower.Track.Keys.Select(k => k.Key));
        Assert.Same(x, lower.Track.CelAt(5));
    }

    [Fact]
    public void UndoRedo_RestoresExactPixelsKeysAndLayers()
    {
        var doc = TimelineDoc(out var lower, out var upper, out _, out _, out var x, out var y);
        lower.BlendMode = BlendMode.Multiply;
        lower.Opacity = 0.7f;
        upper.BlendMode = BlendMode.Overlay;
        upper.Opacity = 0.45f;
        var history = new CommandHistory();
        var layersBefore = doc.Layers.ToArray();
        var propsBefore = lower.Properties;
        string keysBefore = Keys(lower);
        var libraryBefore = lower.Track.Library.Keys.OrderBy(c => c.Value).ToArray();
        var xPixels = Pixels(x.Grid);
        var picturesBefore = Enumerable.Range(0, 10).Select(f => Composite(doc, f)).ToArray();

        var merge = new MergeDownCommand(doc, upper);
        history.Execute(merge);
        Assert.Same(lower, doc.Layers[0]);
        Assert.Equal(propsBefore, lower.Properties);         // lower's settings win
        Assert.True(Pixels(x.Grid).AsSpan().SequenceEqual(xPixels)); // old cel untouched
        string keysAfter = Keys(lower);
        var picturesAfter = Enumerable.Range(0, 10).Select(f => Composite(doc, f)).ToArray();

        history.Undo();
        Assert.Equal(layersBefore, doc.Layers);
        Assert.Equal(keysBefore, Keys(lower));
        Assert.Equal(libraryBefore, lower.Track.Library.Keys.OrderBy(c => c.Value));
        Assert.Same(x, lower.Track.CelAt(1));
        for (int f = 0; f < 10; f++) AssertSamePicture(picturesBefore[f], Composite(doc, f));

        history.Redo();
        Assert.Equal(keysAfter, Keys(lower));
        Assert.All(merge.NewCels, c => Assert.Same(c, lower.Track.Library[c.Id]));
        for (int f = 0; f < 10; f++) AssertSamePicture(picturesAfter[f], Composite(doc, f));
    }

    [Fact]
    public void OlderStrokes_StayUndoable_AcrossMerge()
    {
        var doc = TwoLayerDoc(out var lower, out var upper);
        var history = new CommandHistory();
        var cel = lower.Track.CelAt(0)!;
        var original = Pixels(cel.Grid);
        var s = new StrokeSession(doc, lower, 0, new BrushSettings { Diameter = 60, Color = Red }, StrokeMode.Paint);
        s.Add(new StrokeSample(300, 200, 1f));
        history.Execute(s.End()!);

        history.Execute(new MergeDownCommand(doc, upper));
        history.Undo(); // merge
        history.Undo(); // stroke
        Assert.Same(cel, lower.Track.CelAt(0));
        Assert.True(Pixels(cel.Grid).AsSpan().SequenceEqual(original));
    }

    [Fact]
    public void MergedGrid_SharesUntouchedTiles_AndCountsOnlyNewTiles()
    {
        var doc = TwoLayerDoc(out var lower, out var upper);
        var lowerGrid = lower.Track.CelAt(0)!.Grid;
        var upperGrid = upper.Track.CelAt(0)!.Grid;
        var merge = new MergeDownCommand(doc, upper);
        new CommandHistory().Execute(merge);
        var merged = lower.Track.CelAt(0)!.Grid;

        int blended = 0;
        foreach (var c in merged.Coords)
        {
            var lt = lowerGrid.GetTile(c);
            var ut = upperGrid.GetTile(c);
            if (ut is null) Assert.Same(lt, merged.GetTile(c));      // only lower: shared
            else if (lt is null) Assert.Same(ut, merged.GetTile(c)); // only upper at 100%: shared
            else blended++;
        }
        Assert.True(blended > 0);
        Assert.Equal(blended * (long)Tile.PixelCount * sizeof(uint), merge.MemoryBytes);
    }

    [Fact]
    public void ClippedToLower_IsMaskedByLowerAlpha()
    {
        var doc = new DocumentBuilder(256, 256)
            .AddRasterLayer("Lower", 1f, Fill(256, 256, (px, _) => px < 128 ? White : 0))
            .AddRasterLayer("Upper", 1f, Fill(256, 256, (_, _) => Red))
            .Build();
        var lower = (RasterLayer)doc.Layers[0];
        var upper = (RasterLayer)doc.Layers[1];
        upper.ClipToBelow = true;

        new CommandHistory().Execute(new MergeDownCommand(doc, upper));
        var grid = lower.Track.CelAt(0)!.Grid;
        Assert.Equal(Red, grid.GetPixel(10, 10));
        Assert.Equal(0u, grid.GetPixel(200, 10));
        Assert.False(lower.ClipToBelow);
    }

    [Fact]
    public void BothClipped_MergesUnmasked_AndStaysClipped()
    {
        var doc = new DocumentBuilder(256, 256)
            .AddRasterLayer("Base", 1f, Fill(256, 256, (_, py) => py < 128 ? White : 0))
            .AddRasterLayer("Lower", 1f, Fill(256, 256, (px, _) => px < 128 ? White : 0))
            .AddRasterLayer("Upper", 1f, Fill(256, 256, (_, _) => Red))
            .Build();
        var lower = (RasterLayer)doc.Layers[1];
        var upper = (RasterLayer)doc.Layers[2];
        lower.ClipToBelow = true;
        upper.ClipToBelow = true;

        new CommandHistory().Execute(new MergeDownCommand(doc, upper));
        Assert.Equal(Red, lower.Track.CelAt(0)!.Grid.GetPixel(200, 10)); // not masked by lower
        Assert.True(lower.ClipToBelow);
        var dst = new uint[Tile.PixelCount];
        FrameCompositor.CompositeTile(doc, 0, new TileCoord(0, 0), dst);
        Assert.Equal(Red, dst[10 * Tile.Size + 200]);  // inside the base
        Assert.Equal(0u, dst[200 * Tile.Size + 200]);  // outside the base: still clipped
    }

    [Fact]
    public void LayersClippedToUpper_RebaseOntoMergedLayer()
    {
        var doc = TwoLayerDoc(out var lower, out var upper);
        doc.Layers[2].ClipToBelow = true;
        new CommandHistory().Execute(new MergeDownCommand(doc, upper));
        Assert.Equal(0, FrameStack.BaseIndex(FrameStack.Resolve(doc, 0), 1));
        Assert.Same(lower, doc.Layers[0]);
    }

    [Fact]
    public void Unavailable_Cases()
    {
        var doc = TwoLayerDoc(out var lower, out var upper);
        Assert.Equal(MergeDownBlocker.BottomLayer, MergeDownCommand.Check(doc, lower));
        Assert.True(MergeDownCommand.CanMerge(doc, upper));

        upper.Visible = false;
        Assert.Equal(MergeDownBlocker.Hidden, MergeDownCommand.Check(doc, upper));
        upper.Visible = true;
        lower.Visible = false;
        Assert.Equal(MergeDownBlocker.Hidden, MergeDownCommand.Check(doc, upper));
        lower.Visible = true;

        lower.ClipToBelow = true; // clipped lower, unclipped upper: would lose pixels
        Assert.Equal(MergeDownBlocker.LowerClipped, MergeDownCommand.Check(doc, upper));
        Assert.Throws<InvalidOperationException>(() => new MergeDownCommand(doc, upper));
        upper.ClipToBelow = true;
        Assert.True(MergeDownCommand.CanMerge(doc, upper));

        var other = new DocumentBuilder(10, 10).AddRasterLayer("A").AddRasterLayer("B").Build();
        Assert.Equal(MergeDownBlocker.NotInDocument, MergeDownCommand.Check(other, upper));
    }

    [Fact]
    public void RaisesStructureChange_OnDoAndUndo()
    {
        var doc = TwoLayerDoc(out _, out var upper);
        var kinds = new List<LayerChangeKind>();
        doc.LayersChanged += e => kinds.Add(e.Kind);
        var history = new CommandHistory();
        history.Execute(new MergeDownCommand(doc, upper));
        Assert.Equal("Merge down", history.NextUndoName);
        history.Undo();
        Assert.Equal(new[] { LayerChangeKind.Structure, LayerChangeKind.Structure }, kinds);
    }
}
