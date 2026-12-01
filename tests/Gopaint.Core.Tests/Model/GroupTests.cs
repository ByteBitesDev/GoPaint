using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Tests.Model;

public class GroupTests
{
    private const int W = 300, H = 200;

    private static uint[] Fill(Func<int, int, uint> f)
    {
        var px = new uint[W * H];
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) px[y * W + x] = f(x, y);
        return px;
    }

    private static readonly uint[] Paper = Fill((_, _) => Rgba.Pack(250, 248, 240, 255));
    private static uint[] Pattern(int seed) => Fill((x, y) =>
        (x * (seed + 3) + y * (seed + 5)) % 7 < 3 ? Rgba.Pack((byte)(40 * seed), (byte)(200 - 30 * seed), (byte)(x % 256), (byte)(90 + 30 * seed)) : 0u);
    /// <summary>Opaque in the left half only.</summary>
    private static readonly uint[] LeftHalf = Fill((x, _) => x < W / 2 ? Rgba.Pack(20, 160, 40, 255) : 0u);
    private static uint[] Solid(uint c) => Fill((_, _) => c);

    private static Layer L(Document doc, string name) => doc.AllLayers.Single(l => l.Name == name);
    private static string Tree(Document doc) => Tree(doc.Layers);
    private static string Tree(IReadOnlyList<Layer> layers) =>
        string.Join(",", layers.Select(l => l is GroupLayer g ? $"{g.Name}[{Tree(g.Children)}]" : l.Name));

    private static uint[] Composite(Document doc, int frame = 0)
    {
        var result = new List<uint>();
        var dst = new uint[Tile.PixelCount];
        foreach (var c in doc.CanvasTiles)
        {
            FrameCompositor.CompositeTile(doc, frame, c, dst);
            result.AddRange(dst);
        }
        return result.ToArray();
    }

    private static uint Pixel(Document doc, int x, int y) => FrameCompositor.SamplePixel(doc, 0, x, y);

    // ---------------------------------------------------------------- tree basics

    [Fact]
    public void Tree_OrderIndexAndContainment()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper")
            .BeginGroup("G").AddRasterLayer("A").BeginGroup("Inner").AddRasterLayer("B").EndGroup().EndGroup()
            .AddRasterLayer("Top").Build();
        Assert.Equal("Paper,G[A,Inner[B]],Top", Tree(doc));
        Assert.Equal("Paper,A,B,Inner,G,Top", string.Join(",", doc.AllLayers.Select(l => l.Name))); // a group sits above its members
        var b = L(doc, "B");
        Assert.Equal(0, doc.IndexOf(b));
        Assert.Equal(2, b.Depth);
        Assert.True(b.IsInside((GroupLayer)L(doc, "G")));
        Assert.Same(b, doc.FindLayer(b.Id));
        Assert.Equal(2, doc.StackIndexOf(b));
        Assert.False(doc.CanContain((GroupLayer)L(doc, "Inner"), L(doc, "G"))); // not into its own member
        Assert.Equal(BlendMode.PassThrough, L(doc, "G").BlendMode);
    }

    [Fact]
    public void Sanitize_PassThroughIsForGroups_AlphaLockIsForRaster()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("A").BeginGroup("G").EndGroup().Build();
        var history = new CommandHistory();
        var a = L(doc, "A");
        var g = L(doc, "G");
        history.Execute(new SetLayerPropertiesCommand(doc, a, a.Properties with { BlendMode = BlendMode.PassThrough }));
        history.Execute(new SetLayerPropertiesCommand(doc, g, g.Properties with { AlphaLock = true, BlendMode = BlendMode.Multiply }));
        Assert.Equal(BlendMode.Normal, a.BlendMode);
        Assert.False(g.AlphaLock);
        Assert.Equal(BlendMode.Multiply, g.BlendMode);
    }

    // ---------------------------------------------------------------- compositing

    [Fact]
    public void PassThrough_AtFullOpacity_LooksLikeTheFlatStack()
    {
        Document Build(bool grouped)
        {
            var b = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper);
            if (grouped) b.BeginGroup("G");
            b.AddRasterLayer("A", 0.7f, Pattern(1)).AddRasterLayer("B", 0.9f, Pattern(2));
            if (grouped) b.EndGroup();
            var doc = b.Build();
            L(doc, "A").BlendMode = BlendMode.Multiply;
            L(doc, "B").BlendMode = BlendMode.Screen;
            return doc;
        }
        Assert.Equal(Composite(Build(false)), Composite(Build(true)));
    }

    [Fact]
    public void Isolated_MembersBlendOnlyWithEachOther()
    {
        // A Multiply layer in an isolated group multiplies over transparent, i.e. shows as Normal.
        var grouped = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper)
            .BeginGroup("G", BlendMode.Normal).AddRasterLayer("A", 1f, Pattern(1)).EndGroup().Build();
        L(grouped, "A").BlendMode = BlendMode.Multiply;
        var flatNormal = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper).AddRasterLayer("A", 1f, Pattern(1)).Build();
        Assert.Equal(Composite(flatNormal), Composite(grouped));

        L(grouped, "G").BlendMode = BlendMode.PassThrough; // now it multiplies with the paper
        Assert.NotEqual(Composite(flatNormal), Composite(grouped));
    }

    [Fact]
    public void PassThroughOpacity_FadesTheWholeResult()
    {
        uint red = Rgba.Pack(255, 0, 0, 255), blue = Rgba.Pack(0, 0, 255, 255);
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Solid(Rgba.Pack(255, 255, 255, 255)))
            .BeginGroup("G", BlendMode.PassThrough, 0.5f).AddRasterLayer("Red", 1f, Solid(red)).AddRasterLayer("Blue", 1f, LeftHalf.Select(p => p == 0 ? 0 : blue).ToArray()).EndGroup()
            .Build();
        // Halfway between the paper and the group's result (blue left, red right) — not blue over half-red.
        Assert.Equal(Rgba.Pack(127, 127, 255, 255), Pixel(doc, 10, 10));
        Assert.Equal(Rgba.Pack(255, 127, 127, 255), Pixel(doc, W - 10, 10));
    }

    [Fact]
    public void Clipping_LooksForItsBaseInsideTheGroupOnly()
    {
        uint red = Rgba.Pack(255, 0, 0, 255);
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Shape", 1f, LeftHalf)
            .BeginGroup("G").AddRasterLayer("Clip", 1f, Solid(red)).EndGroup().Build();
        L(doc, "Clip").ClipToBelow = true;
        Assert.Equal(red, Pixel(doc, W - 10, 10)); // no base in the group: drawn unclipped

        var flat = new DocumentBuilder(W, H).AddRasterLayer("Shape", 1f, LeftHalf).AddRasterLayer("Clip", 1f, Solid(red)).Build();
        L(flat, "Clip").ClipToBelow = true;
        Assert.Equal(0u, Pixel(flat, W - 10, 10));
    }

    [Fact]
    public void LayerClippedToAGroup_IsMaskedByTheGroupsContent()
    {
        uint red = Rgba.Pack(255, 0, 0, 255);
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper)
            .BeginGroup("G").AddRasterLayer("Shape", 1f, LeftHalf).EndGroup()
            .AddRasterLayer("Clip", 1f, Solid(red)).Build();
        var clip = L(doc, "Clip");
        clip.ClipToBelow = true;
        Assert.Equal(red, Pixel(doc, 10, 10));
        Assert.Equal(Rgba.Pack(250, 248, 240, 255), Pixel(doc, W - 10, 10));

        L(doc, "G").Opacity = 0f; // an invisible base still masks
        Assert.Equal(red, Pixel(doc, 10, 10));
        L(doc, "G").Visible = false; // a hidden base hides what is clipped to it
        Assert.Equal(Rgba.Pack(250, 248, 240, 255), Pixel(doc, 10, 10));
    }

    [Fact]
    public void ClippedGroup_IsMaskedByItsBase()
    {
        uint red = Rgba.Pack(255, 0, 0, 255);
        foreach (var mode in new[] { BlendMode.PassThrough, BlendMode.Normal })
            foreach (float opacity in new[] { 1f, 0.5f })
            {
                var doc = new DocumentBuilder(W, H).AddRasterLayer("Shape", 1f, LeftHalf)
                    .BeginGroup("G", mode, opacity).AddRasterLayer("Red", 1f, Solid(red)).EndGroup().Build();
                L(doc, "G").ClipToBelow = true;
                Assert.NotEqual(Rgba.Pack(20, 160, 40, 255), Pixel(doc, 10, 10));
                Assert.Equal(0u, Pixel(doc, W - 10, 10));
            }
    }

    [Fact]
    public void HiddenGroup_HidesItsMembers()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper)
            .BeginGroup("G").AddRasterLayer("A", 1f, Pattern(1)).EndGroup().Build();
        var paperOnly = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper).Build();
        L(doc, "G").Visible = false;
        Assert.Equal(Composite(paperOnly), Composite(doc));
        Assert.False(L(doc, "A").IsVisibleInTree);
    }

    [Fact]
    public void TilesOf_AGroup_IsItsMembersTiles()
    {
        var doc = new DocumentBuilder(1000, 600).BeginGroup("G").AddRasterLayer("A").AddRasterLayer("B").EndGroup().Build();
        var history = new CommandHistory();
        foreach (var (name, x) in new[] { ("A", 50f), ("B", 900f) })
        {
            var s = new StrokeSession(doc, (RasterLayer)L(doc, name), 0, new BrushSettings { Diameter = 20 }, StrokeMode.Paint);
            s.Add(new StrokeSample(x, 50, 1f));
            history.Execute(s.End()!);
        }
        Assert.Equal(new[] { new TileCoord(0, 0), new TileCoord(3, 0) }, FrameCompositor.TilesOf(L(doc, "G"), 0).OrderBy(c => c.X));
    }

    [Fact]
    public void ExposureSnapshot_SeesKeyChangesInsideGroups()
    {
        var doc = new DocumentBuilder(W, H, frameCount: 4).BeginGroup("G").AddRasterLayer("A", 1f, Pattern(1)).EndGroup().Build();
        var a = (RasterLayer)L(doc, "A");
        new CommandHistory().Execute(TrackEditCommand.NewDrawing(doc, a, 0, duplicate: false)!); // frame 1: empty drawing
        var frame0 = ExposureSnapshot.Capture(doc, 0);
        var changed = frame0.ChangedTiles(ExposureSnapshot.Capture(doc, 1));
        Assert.NotNull(changed);
        Assert.Equal(a.Track.CelAt(0)!.Grid.Coords.ToHashSet(), changed);
        Assert.Empty(ExposureSnapshot.Capture(doc, 1).ChangedTiles(ExposureSnapshot.Capture(doc, 2))!);
    }

    // ---------------------------------------------------------------- commands

    private static Document Five() => new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper)
        .AddRasterLayer("A", 0.8f, Pattern(1)).AddRasterLayer("B", 1f, Pattern(2)).AddRasterLayer("C", 0.5f, Pattern(3))
        .AddRasterLayer("D").Build();

    [Fact]
    public void Group_ThenUngroup_KeepsOrderAndPicture()
    {
        var doc = Five();
        var history = new CommandHistory();
        var before = Composite(doc);
        var events = 0;
        doc.LayersChanged += _ => events++;

        history.Execute(MultiLayerEdits.Group(doc, new[] { L(doc, "C"), L(doc, "A") }, "Group 1", out var group)!);
        Assert.Equal("Paper,B,Group 1[A,C],D", Tree(doc));
        Assert.True(events > 0);
        Assert.Equal(before.Length, Composite(doc).Length);

        history.Execute(MultiLayerEdits.Ungroup(doc, group!)!);
        Assert.Equal("Paper,B,A,C,D", Tree(doc));
        history.Undo();
        Assert.Equal("Paper,B,Group 1[A,C],D", Tree(doc));
        history.Undo();
        Assert.Equal("Paper,A,B,C,D", Tree(doc));
        Assert.Equal(before, Composite(doc));
        history.Redo();
        Assert.Equal("Paper,B,Group 1[A,C],D", Tree(doc));
        Assert.Same(group, L(doc, "Group 1"));
    }

    [Fact]
    public void GroupingContiguousLayers_DoesNotChangeThePicture()
    {
        var doc = Five();
        L(doc, "B").BlendMode = BlendMode.Overlay;
        var before = Composite(doc);
        new CommandHistory().Execute(MultiLayerEdits.Group(doc, new[] { L(doc, "A"), L(doc, "B") }, "G", out _)!);
        Assert.Equal("Paper,G[A,B],C,D", Tree(doc));
        Assert.Equal(before, Composite(doc));
    }

    [Fact]
    public void MoveBlock_IntoAndOutOfGroups()
    {
        var doc = Five();
        var history = new CommandHistory();
        history.Execute(MultiLayerEdits.Group(doc, new[] { L(doc, "B") }, "G", out var g)!);
        Assert.Equal("Paper,A,G[B],C,D", Tree(doc));

        history.Execute(MultiLayerEdits.MoveBlockTo(doc, new[] { L(doc, "D"), L(doc, "Paper") }, g, g!.Children.Count)!);
        Assert.Equal("A,G[B,Paper,D],C", Tree(doc));
        history.Execute(MultiLayerEdits.MoveBlock(doc, new[] { L(doc, "B") }, L(doc, "C"), above: true)!);
        Assert.Equal("A,G[Paper,D],C,B", Tree(doc));
        Assert.Null(MultiLayerEdits.MoveBlock(doc, new[] { g }, L(doc, "D"), above: true)); // not into itself
        history.Undo();
        history.Undo();
        Assert.Equal("Paper,A,G[B],C,D", Tree(doc));
    }

    [Fact]
    public void MoveBlockTo_NoOp_ReturnsNull()
    {
        var doc = Five();
        Assert.Null(MultiLayerEdits.MoveBlockTo(doc, new[] { L(doc, "D") }, null, doc.Layers.Count));
        Assert.Null(MultiLayerEdits.MoveBlock(doc, new[] { L(doc, "B"), L(doc, "C") }, L(doc, "A"), above: true));
    }

    [Fact]
    public void DuplicateGroup_CopiesEverythingInside_SharingTiles()
    {
        var doc = new DocumentBuilder(W, H).BeginGroup("G", BlendMode.Screen, 0.5f)
            .AddRasterLayer("A", 1f, Pattern(1)).BeginGroup("Inner").AddRasterLayer("B", 1f, Pattern(2)).EndGroup().EndGroup().Build();
        var history = new CommandHistory();
        history.Execute(MultiLayerEdits.Duplicate(doc, new[] { L(doc, "G"), L(doc, "A") }, out var copies)!); // A is inside G: copied once
        var copy = Assert.IsType<GroupLayer>(Assert.Single(copies));
        Assert.Equal("G[A,Inner[B]],G copy[A,Inner[B]]", Tree(doc));
        Assert.Equal(BlendMode.Screen, copy.BlendMode);
        Assert.Equal(0.5f, copy.Opacity);
        Assert.Equal(doc.AllLayers.Count(), doc.AllLayers.Select(l => l.Id).Distinct().Count());
        var a = (RasterLayer)((GroupLayer)L(doc, "G")).Children[0];
        var aCopy = (RasterLayer)copy.Children[0];
        Assert.NotEqual(a.Track.CelAt(0)!.Id, aCopy.Track.CelAt(0)!.Id);
        var c = a.Track.CelAt(0)!.Grid.Coords.First();
        Assert.Same(a.Track.CelAt(0)!.Grid.GetTile(c), aCopy.Track.CelAt(0)!.Grid.GetTile(c));
        Assert.Same(copy, aCopy.Parent);
        history.Undo();
        Assert.Equal("G[A,Inner[B]]", Tree(doc));
    }

    [Fact]
    public void DeleteGroup_RemovesItsMembers_UndoPutsThemBack()
    {
        var doc = Five();
        var history = new CommandHistory();
        history.Execute(MultiLayerEdits.Group(doc, new[] { L(doc, "A"), L(doc, "B") }, "G", out var g)!);
        var a = L(doc, "A");
        history.Execute(MultiLayerEdits.Delete(doc, new[] { g!, a })!); // A is inside G: deleted with it
        Assert.Equal("Paper,C,D", Tree(doc));
        Assert.Null(doc.FindLayer(a.Id));
        Assert.False(doc.Contains(a));
        history.Undo();
        Assert.Equal("Paper,G[A,B],C,D", Tree(doc));
        Assert.True(doc.Contains(g!.Children[0]));
        Assert.Null(MultiLayerEdits.Delete(doc, doc.Layers.ToList())); // never every layer
    }

    [Fact]
    public void MergeDown_StaysInsideAGroup()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper)
            .BeginGroup("G").AddRasterLayer("A", 1f, Pattern(1)).AddRasterLayer("B", 1f, Pattern(2)).EndGroup()
            .AddRasterLayer("Top", 1f, Pattern(3)).Build();
        Assert.Equal(MergeDownBlocker.BottomLayer, MergeDownCommand.Check(doc, L(doc, "A")));
        Assert.Equal(MergeDownBlocker.NotRaster, MergeDownCommand.Check(doc, L(doc, "Top"))); // the group is below
        Assert.Equal(MergeDownBlocker.NotRaster, MergeDownCommand.Check(doc, L(doc, "G")));
        var history = new CommandHistory();
        history.Execute(new MergeDownCommand(doc, (RasterLayer)L(doc, "B")));
        Assert.Equal("Paper,G[A],Top", Tree(doc));
        history.Undo();
        Assert.Equal("Paper,G[A,B],Top", Tree(doc));

        Assert.Null(MultiLayerEdits.Merge(doc, new[] { (RasterLayer)L(doc, "B"), (RasterLayer)L(doc, "Top") }, out var blocker));
        Assert.Equal(MergeDownBlocker.DifferentGroups, blocker);
    }
}
