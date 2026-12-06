using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.IO;
using Gopaint.Core.Model;

namespace Gopaint.Core.Tests.Model;

public class FlattenGroupTests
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

    private static Layer L(Document doc, string name) => doc.AllLayers.Single(l => l.Name == name);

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

    private static int MaxChannelDiff(uint[] a, uint[] b)
    {
        int max = 0;
        for (int i = 0; i < a.Length; i++)
            for (int s = 0; s < 32; s += 8)
                max = Math.Max(max, Math.Abs((int)((a[i] >> s) & 0xFF) - (int)((b[i] >> s) & 0xFF)));
        return max;
    }

    /// <summary>Adds a key at <paramref name="frame"/> on <paramref name="layer"/> showing a new cel of <paramref name="pixels"/>.</summary>
    private static CelId Key(Document doc, RasterLayer layer, int frame, uint[] pixels)
    {
        var grid = new SparseTileGrid();
        grid.WriteStraightPixels(0, 0, W, H, pixels);
        var cel = new RasterCel(doc.NewCelId(), grid);
        layer.Track.AddCel(cel);
        layer.Track.SetKey(frame, cel.Id);
        return cel.Id;
    }

    [Theory]
    [InlineData(BlendMode.Normal)]
    [InlineData(BlendMode.Multiply)]
    [InlineData(BlendMode.Screen)]
    public void IsolatedGroup_PictureUnchanged_UndoPutsTheGroupBack(BlendMode groupMode)
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper)
            .BeginGroup("G", groupMode, 0.8f).AddRasterLayer("A", 0.7f, Pattern(1)).AddRasterLayer("B", 0.9f, Pattern(2)).EndGroup()
            .AddRasterLayer("Top", 1f, Pattern(3)).Build();
        L(doc, "A").BlendMode = BlendMode.Overlay;
        L(doc, "B").BlendMode = BlendMode.Multiply;
        L(doc, "Top").ClipToBelow = true; // clipped to the group: masked by its content, then by the flat layer's pixels
        var before = Composite(doc);
        var group = (GroupLayer)L(doc, "G");
        var history = new CommandHistory();

        var command = new FlattenGroupCommand(doc, group);
        history.Execute(command);

        Assert.Equal("Paper,G,Top", string.Join(",", doc.Layers.Select(l => l.Name)));
        var flat = Assert.IsType<RasterLayer>(doc.Layers[1]);
        Assert.Same(command.Flat, flat);
        Assert.Equal((groupMode, 0.8f), (flat.BlendMode, flat.Opacity));
        Assert.Equal(before, Composite(doc));

        history.Undo();
        Assert.Same(group, doc.Layers[1]);
        Assert.Equal(2, group.Children.Count);
        Assert.Equal(before, Composite(doc));
        history.Redo();
        Assert.Same(flat, doc.Layers[1]);
    }

    [Fact]
    public void PassThroughGroup_OfNormalMembers_LooksTheSame_AsNormal()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper)
            .BeginGroup("G", BlendMode.PassThrough, 0.5f).AddRasterLayer("A", 0.7f, Pattern(1)).AddRasterLayer("B", 1f, Pattern(2)).EndGroup()
            .Build();
        var before = Composite(doc);
        new CommandHistory().Execute(new FlattenGroupCommand(doc, (GroupLayer)L(doc, "G")));
        var flat = doc.Layers[1];
        Assert.Equal(BlendMode.Normal, flat.BlendMode);
        Assert.Equal(0.5f, flat.Opacity);
        Assert.True(MaxChannelDiff(before, Composite(doc)) <= 1); // fading the backdrop vs blending at 50%: rounding only
    }

    [Fact]
    public void HiddenMembersLeftOut_HiddenGroupStaysHidden()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper)
            .BeginGroup("G", BlendMode.Normal).AddRasterLayer("A", 1f, Pattern(1)).AddRasterLayer("Hidden", 1f, Pattern(2)).EndGroup()
            .Build();
        L(doc, "Hidden").Visible = false;
        var expected = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper).AddRasterLayer("A", 1f, Pattern(1)).Build();
        L(doc, "G").Visible = false;
        new CommandHistory().Execute(new FlattenGroupCommand(doc, (GroupLayer)L(doc, "G")));
        Assert.False(doc.Layers[1].Visible);
        doc.Layers[1].Visible = true;
        Assert.Equal(Composite(expected), Composite(doc));
    }

    [Fact]
    public void Timeline_OneCelPerDistinctExposure_HoldsAndCyclesKept()
    {
        var doc = new DocumentBuilder(W, H, frameCount: 8).AddRasterLayer("Paper", 1f, Paper)
            .BeginGroup("G").AddRasterLayer("A", 1f, Pattern(1)).AddRasterLayer("B").EndGroup().Build();
        var a = (RasterLayer)L(doc, "A");
        var b = (RasterLayer)L(doc, "B");
        b.Track.ClearKeys();                     // B: blank until frame 3
        var a1 = a.Track.CelAt(0)!.Id;
        Key(doc, a, 2, Pattern(2));              // A: 1 on 0–1, 2 on 2–3, back to 1 from 4 (a cycle)
        a.Track.SetKey(4, a1);
        Key(doc, b, 3, Pattern(3));              // B from 3 on
        a.Track.SetKey(6, a1);                   // a key that changes nothing: no new key
        var frames = Enumerable.Range(0, 8).Select(f => Composite(doc, f)).ToList();

        var command = new FlattenGroupCommand(doc, (GroupLayer)L(doc, "G"));
        new CommandHistory().Execute(command);
        var track = command.Flat.Track;

        Assert.Equal(new[] { 0, 2, 3, 4 }, track.KeyFrames);
        Assert.Equal(4, track.Library.Count); // A1, A2, A2+B, A1+B
        for (int f = 0; f < 8; f++) Assert.True(MaxChannelDiff(frames[f], Composite(doc, f)) <= 1); // pass-through: rounding only
    }

    [Fact]
    public void LeadingBlank_GetsNoKey_EmptyGroupFlattensToEmptyLayer()
    {
        var doc = new DocumentBuilder(W, H, frameCount: 4).AddRasterLayer("Paper", 1f, Paper)
            .BeginGroup("G").AddRasterLayer("A").EndGroup().BeginGroup("Empty").EndGroup().Build();
        var a = (RasterLayer)L(doc, "A");
        a.Track.ClearKeys();
        Key(doc, a, 2, Pattern(1));
        var history = new CommandHistory();
        var c1 = new FlattenGroupCommand(doc, (GroupLayer)L(doc, "G"));
        history.Execute(c1);
        Assert.Equal(new[] { 2 }, c1.Flat.Track.KeyFrames);
        var c2 = new FlattenGroupCommand(doc, (GroupLayer)L(doc, "Empty"));
        history.Execute(c2);
        Assert.Equal(0, c2.Flat.Track.KeyCount);
    }

    [Fact]
    public void NestedGroup_FlattensInPlace()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper)
            .BeginGroup("Outer").AddRasterLayer("A", 1f, Pattern(1)).BeginGroup("Inner", BlendMode.Normal).AddRasterLayer("B", 0.6f, Pattern(2)).EndGroup().EndGroup()
            .Build();
        var before = Composite(doc);
        new CommandHistory().Execute(new FlattenGroupCommand(doc, (GroupLayer)L(doc, "Inner")));
        var outer = (GroupLayer)L(doc, "Outer");
        Assert.Equal("A,Inner", string.Join(",", outer.Children.Select(l => l.Name)));
        Assert.IsType<RasterLayer>(outer.Children[1]);
        Assert.Same(outer, outer.Children[1].Parent);
        Assert.Equal(before, Composite(doc));
    }

    [Fact]
    public void GroupContent_IsTheMembersOverTransparent()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper)
            .BeginGroup("G", BlendMode.PassThrough, 0.3f).AddRasterLayer("A", 1f, Pattern(1)).EndGroup().Build();
        L(doc, "G").Visible = false; // the thumbnail still shows what's inside
        var content = FrameCompositor.GroupContent(doc, (GroupLayer)L(doc, "G"), 0);
        var a = ((RasterLayer)L(doc, "A")).Track.CelAt(0)!.Grid;
        Assert.Equal(a.Coords.OrderBy(c => (c.X, c.Y)), content.Coords.OrderBy(c => (c.X, c.Y)));
        foreach (var c in a.Coords) Assert.Equal(a.GetTile(c)!.Pixels.ToArray(), content.GetTile(c)!.Pixels.ToArray());
    }

    [Fact]
    public void FoldState_IsSaved_AndCopiedByDuplicate()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Paper)
            .BeginGroup("Folded").AddRasterLayer("A").EndGroup().BeginGroup("Open").EndGroup().Build();
        ((GroupLayer)L(doc, "Folded")).Collapsed = true;
        using var ms = new MemoryStream();
        GopaintFile.Save(ms, DocumentSnapshot.Capture(doc));
        ms.Position = 0;
        var loaded = GopaintFile.Load(ms);
        Assert.True(((GroupLayer)L(loaded, "Folded")).Collapsed);
        Assert.False(((GroupLayer)L(loaded, "Open")).Collapsed);
        Assert.True(((GroupLayer)L(DocumentSnapshot.Capture(doc).ToDocument(), "Folded")).Collapsed);

        var dup = AddLayerCommand.Duplicate(doc, L(doc, "Folded"));
        new CommandHistory().Execute(dup);
        Assert.True(((GroupLayer)dup.Layer).Collapsed);
    }
}
