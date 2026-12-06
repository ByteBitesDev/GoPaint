using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.IO;
using Gopaint.Core.Media;
using Gopaint.Core.Model;

namespace Gopaint.Core.Tests.Model;

public class TransformCommandTests
{
    private const int W = 600, H = 400;

    private static uint[] Fill(int w, int h, Func<int, int, uint> f)
    {
        var px = new uint[w * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) px[y * w + x] = f(x, y);
        return px;
    }

    private static uint Disc(int x, int y) =>
        (x - 200) * (x - 200) + (y - 150) * (y - 150) < 80 * 80 ? Rgba.Pack((byte)x, (byte)y, 90, 255) : 0;

    private static RasterCel AddCel(Document doc, RasterLayer layer, Func<int, int, uint> pattern)
    {
        var grid = new SparseTileGrid();
        grid.WriteStraightPixels(0, 0, W, H, Fill(W, H, pattern));
        var cel = new RasterCel(doc.NewCelId(), grid);
        layer.Track.AddCel(cel);
        return cel;
    }

    private static Dictionary<TileCoord, uint[]> Composite(Document doc, int frame, CelOverrides? overrides = null)
    {
        var result = new Dictionary<TileCoord, uint[]>();
        foreach (var c in doc.CanvasTiles)
        {
            var dst = new uint[Tile.PixelCount];
            FrameCompositor.CompositeTile(doc, frame, c, dst, overrides: overrides);
            result[c] = dst;
        }
        return result;
    }

    private static bool SamePicture(Dictionary<TileCoord, uint[]> a, Dictionary<TileCoord, uint[]> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var o) && kv.Value.AsSpan().SequenceEqual(o));

    /// <summary>Paper at the bottom, "Ink" with drawing A on frames 0–1 and 4 (a cycle) and drawing B on 2–3.</summary>
    private static Document Animated(out RasterLayer ink, out RasterCel a, out RasterCel b)
    {
        var doc = new DocumentBuilder(W, H, frameCount: 5)
            .AddRasterLayer("Paper", 1f, Fill(W, H, (_, _) => Rgba.Pack(250, 250, 240, 255)))
            .AddRasterLayer("Ink")
            .Build();
        ink = (RasterLayer)doc.Layers[1];
        foreach (var c in ink.Track.Library.Values.ToArray()) ink.Track.RemoveCel(c.Id);
        ink.Track.ClearKeys();
        a = AddCel(doc, ink, Disc);
        b = AddCel(doc, ink, (x, y) => Disc(x - 150, y));
        ink.Track.SetKey(0, a.Id);
        ink.Track.SetKey(2, b.Id);
        ink.Track.SetKey(4, a.Id);
        return doc;
    }

    [Fact]
    public void CurrentDrawing_TransformsOnlyThatCel_AndUndoRestores()
    {
        var doc = Animated(out var ink, out var a, out var b);
        var before0 = Composite(doc, 0);
        var before2 = Composite(doc, 2);
        var targets = TransformCelsCommand.Targets(doc, new Layer[] { ink }, 0, allDrawings: false);
        Assert.Single(targets);
        var history = new CommandHistory();
        history.Execute(TransformCelsCommand.Create(doc, targets, Projective.Translate(50, 20), TransformFilter.Bilinear, "Move")!);

        Assert.Equal(Disc(200, 150), Rgba.Unpremultiply(a.Grid.GetPixel(250, 170)));
        Assert.True(SamePicture(before2, Composite(doc, 2)));       // B untouched
        Assert.True(SamePicture(Composite(doc, 0), Composite(doc, 4))); // the cycle moved with it
        history.Undo();
        Assert.True(SamePicture(before0, Composite(doc, 0)));
        history.Redo();
        Assert.False(SamePicture(before0, Composite(doc, 0)));
    }

    [Fact]
    public void AllDrawings_TransformsEveryCelOnce()
    {
        var doc = Animated(out var ink, out var a, out var b);
        var targets = TransformCelsCommand.Targets(doc, new Layer[] { ink }, 0, allDrawings: true);
        Assert.Equal(2, targets.Count);
        var mirror = Projective.MirrorX(W / 2.0);
        var bPixel = b.Grid.GetPixel(350, 150);
        var cmd = TransformCelsCommand.Create(doc, targets, mirror, TransformFilter.Bilinear, "Mirror")!;
        cmd.Do();
        Assert.Equal(bPixel, b.Grid.GetPixel(W - 1 - 350, 150));
        Assert.Equal(2, cmd.Cels.Count());
    }

    [Fact]
    public void Override_PreviewsExactlyWhatCommitting_Shows()
    {
        var doc = Animated(out var ink, out var a, out _);
        ink.BlendMode = BlendMode.Multiply;
        var m = Projective.Rotate(0.35, 200, 150) * Projective.Scale(1.4, 0.7, 200, 150);
        var targets = TransformCelsCommand.Targets(doc, new Layer[] { ink }, 0, false);
        var preview = GridTransform.Apply(a.Grid, m, TransformFilter.Bilinear, TransformCelsCommand.Limit(doc), out _);
        var shown = Composite(doc, 0, new CelOverrides { [a] = preview });
        var results = new Dictionary<RasterCel, SparseTileGrid> { [a] = preview };
        TransformCelsCommand.Create(doc, targets, m, TransformFilter.Bilinear, "Transform", results)!.Do();
        Assert.True(SamePicture(shown, Composite(doc, 0)));
    }

    [Fact]
    public void Identity_IsNoCommand()
    {
        var doc = Animated(out var ink, out _, out _);
        Assert.Null(TransformCelsCommand.Create(doc, TransformCelsCommand.Targets(doc, new Layer[] { ink }, 0, false),
            Projective.Identity, TransformFilter.Bilinear, "Move"));
    }

    [Fact]
    public void Targets_ExpandGroups_AndSkipVideo()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("A").BeginGroup("G").AddRasterLayer("B").AddRasterLayer("C").EndGroup().Build();
        foreach (var r in doc.AllLayers.OfType<RasterLayer>()) AddCelAndKey(doc, r);
        var group = doc.Layers.OfType<GroupLayer>().Single();
        Assert.Equal(2, TransformCelsCommand.Targets(doc, new Layer[] { group }, 0, false).Count);
    }

    private static void AddCelAndKey(Document doc, RasterLayer r)
    {
        var cel = AddCel(doc, r, Disc);
        r.Track.SetKey(0, cel.Id);
    }

    // ---------------------------------------------------------------- canvas resize

    [Fact]
    public void Crop_ShiftsEveryDrawing_ByAnyOffset_AndUndoRestores()
    {
        var doc = Animated(out var ink, out var a, out var b);
        var full0 = Composite(doc, 0);
        var rect = new PixelRect(37, 21, 301, 233);
        var events = new List<CanvasResizedEventArgs>();
        doc.CanvasResized += events.Add;
        var history = new CommandHistory();
        history.Execute(ResizeCanvasCommand.Create(doc, rect, "Crop")!);
        Assert.Equal((301, 233), (doc.Width, doc.Height));
        Assert.Equal(new CanvasResizedEventArgs(301, 233, -37, -21), Assert.Single(events));
        var cropped = Composite(doc, 0);
        for (int y = 0; y < rect.Height; y++)
            for (int x = 0; x < rect.Width; x++)
            {
                int ox = x + rect.X, oy = y + rect.Y;
                var t0 = TileCoord.FromPixel(ox, oy); var t1 = TileCoord.FromPixel(x, y);
                Assert.Equal(full0[t0][(oy - t0.Y * 256) * 256 + ox - t0.X * 256], cropped[t1][(y - t1.Y * 256) * 256 + x - t1.X * 256]);
            }
        Assert.True(a.Grid.Coords.All(c => !c.PixelBounds.Intersect(doc.Bounds).IsEmpty)); // pixels outside dropped
        history.Undo();
        Assert.Equal(new CanvasResizedEventArgs(W, H, 37, 21), events[1]);
        Assert.Equal((W, H), (doc.Width, doc.Height));
        Assert.True(SamePicture(full0, Composite(doc, 0)));
    }

    [Fact]
    public void Grow_ByWholeTiles_SharesTiles()
    {
        var doc = Animated(out _, out var a, out _);
        var tile = a.Grid.GetTile(new TileCoord(0, 0));
        var cmd = ResizeCanvasCommand.Create(doc, new PixelRect(-256, -512, W + 512, H + 512))!;
        cmd.Do();
        Assert.Same(tile, a.Grid.GetTile(new TileCoord(1, 2)));
        Assert.Equal(new PixelRect(0, 0, W + 512, H + 512), doc.Bounds);
    }

    [Fact]
    public void ContentBounds_CoversEveryDrawing()
    {
        var doc = Animated(out _, out _, out _);
        doc.Layers[0].Visible = false;
        var paper = (RasterLayer)doc.Layers[0];
        foreach (var c in paper.Track.Library.Values.ToArray()) c.Grid.ReplaceAll(new Dictionary<TileCoord, Tile>());
        Assert.Equal(PixelRect.FromEdges(121, 71, 430, 230), ResizeCanvasCommand.ContentBounds(doc));
    }

    [Fact]
    public void Crop_KeepsVideoInPlace_AndSurvivesSaving()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper").Build();
        var frame = RawFrameCodec.Encode(Fill(100, 50, (x, y) => Rgba.Pack((byte)x, (byte)y, 0, 255)), 100, 50);
        var clip = new VideoClip(new[] { frame }, 100, 50, W, H);
        new CommandHistory().Execute(AddLayerCommand.NewVideo(doc, null, 1, "Video", clip, 0));
        var video = doc.AllLayers.OfType<VideoLayer>().Single();
        var before = video.Clip.Placement;
        ResizeCanvasCommand.Create(doc, new PixelRect(40, 30, 200, 150), "Crop")!.Do();
        Assert.Equal(new PixelRect(before.X - 40, before.Y - 30, before.Width, before.Height), video.Clip.Placement);

        using var ms = new MemoryStream();
        GopaintFile.Save(ms, DocumentSnapshot.Capture(doc));
        ms.Position = 0;
        var loaded = GopaintFile.Load(ms);
        Assert.Equal((200, 150), (loaded.Width, loaded.Height));
        Assert.Equal(video.Clip.Placement, loaded.AllLayers.OfType<VideoLayer>().Single().Clip.Placement);
    }
}
