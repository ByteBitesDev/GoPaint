using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.IO;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;
using Xunit.Abstractions;

namespace Gopaint.Core.Tests.IO;

public class GopaintFileTests(ITestOutputHelper output)
{
    private const int W = 600, H = 300;
    private static readonly BrushSettings Brush = new() { Diameter = 30, Hardness = 0.7f, Color = Rgba.Pack(200, 40, 90, 255) };

    private static uint[] Fill(Func<int, int, uint> f)
    {
        var px = new uint[W * H];
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) px[y * W + x] = f(x, y);
        return px;
    }

    /// <summary>Three layers with settings, a blank key, a hold, a cycle and a duplicated (tile-sharing) drawing.</summary>
    private static (Document Doc, CommandHistory History) Rich()
    {
        var doc = new DocumentBuilder(W, H, fps: 12, frameCount: 10)
            .AddRasterLayer("Paper", 1f, Fill((_, _) => Rgba.Pack(250, 248, 240, 255)))
            .AddRasterLayer("Shapes", 0.6f, Fill((x, y) => (x / 40 + y / 30) % 3 == 0 ? Rgba.Pack(30, 120, 250, 200) : 0))
            .AddRasterLayer("Ink")
            .Build();
        var history = new CommandHistory();
        var shapes = (RasterLayer)doc.Layers[1];
        var ink = (RasterLayer)doc.Layers[2];
        history.Execute(new SetLayerPropertiesCommand(doc, shapes, shapes.Properties with { BlendMode = BlendMode.Multiply, AlphaLock = true }));
        history.Execute(new SetLayerPropertiesCommand(doc, ink, ink.Properties with { ClipToBelow = true, Name = "Ink ✎" }));

        void Stroke(int frame, float y)
        {
            var s = new StrokeSession(doc, ink, frame, Brush, StrokeMode.Paint);
            for (int i = 0; i <= 20; i++) s.Add(new StrokeSample(30 + i * 25, y + i % 3, 1f));
            history.Execute(s.End()!);
        }
        Stroke(0, 50);
        history.Execute(TrackEditCommand.NewDrawing(doc, ink, 0, duplicate: true)!); // frame 1: copy sharing tiles
        Stroke(1, 280); // tile row 1: the copy keeps sharing row 0 with drawing 1
        history.Execute(TrackEditCommand.InsertFrame(doc, ink, 0)!);                  // hold: drawing 1 shows on frames 0–1
        history.Execute(TrackEditCommand.NewDrawing(doc, ink, 4, duplicate: false)!);  // frame 4: empty drawing
        ink.Track.SetKey(6, ink.Track.CelAt(0)!.Id);                                  // cycle back to drawing 1
        ink.Track.SetKey(8, null);                                                     // blank
        return (doc, history);
    }

    private static Document RoundTrip(Document doc, IReadOnlyDictionary<string, byte[]>? extras = null)
    {
        using var ms = new MemoryStream();
        GopaintFile.Save(ms, DocumentSnapshot.Capture(doc), extras);
        ms.Position = 0;
        return GopaintFile.Load(ms);
    }

    private static uint[] Composite(Document doc, int frame)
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

    [Fact]
    public void RoundTrip_KeepsEverything()
    {
        var (doc, _) = Rich();
        var loaded = RoundTrip(doc);

        Assert.Equal((doc.Width, doc.Height, doc.Fps, doc.FrameCount), (loaded.Width, loaded.Height, loaded.Fps, loaded.FrameCount));
        Assert.Equal(doc.Layers.Count, loaded.Layers.Count);
        for (int i = 0; i < doc.Layers.Count; i++)
        {
            var a = (RasterLayer)doc.Layers[i];
            var b = (RasterLayer)loaded.Layers[i];
            Assert.Equal(a.Id, b.Id);
            Assert.Equal(a.Properties, b.Properties);
            Assert.Equal(a.Track.Keys, b.Track.Keys);
            Assert.Equal(a.Track.Library.Keys.OrderBy(k => k.Value), b.Track.Library.Keys.OrderBy(k => k.Value));
        }
        for (int f = 0; f < doc.FrameCount; f++) Assert.Equal(Composite(doc, f), Composite(loaded, f));
    }

    [Fact]
    public void RoundTrip_SharesTilesAgain_AndContinuesIds()
    {
        var (doc, _) = Rich();
        var loaded = RoundTrip(doc);
        var ink = (RasterLayer)loaded.Layers[2];
        var first = ink.Track.CelAt(0)!.Grid;
        var copy = ink.Track.CelAt(2)!.Grid; // the duplicate (frame 1 holds the first drawing)
        Assert.NotSame(first, copy);
        int shared = first.Coords.Count(c => copy.GetTile(c) is { } t && ReferenceEquals(t, first.GetTile(c)));
        Assert.True(shared > 0, "tiles the duplicate didn't paint over must stay shared after loading");

        var add = AddLayerCommand.NewRaster(loaded, 0, "New");
        Assert.DoesNotContain(loaded.Layers, l => l.Id == add.Layer.Id);
        var cel = ((RasterLayer)add.Layer).Track.Library.Keys.Single();
        Assert.DoesNotContain(loaded.Layers.OfType<RasterLayer>().SelectMany(l => l.Track.Library.Keys), id => id == cel);
    }

    [Fact]
    public void AllBlendModes_RoundTrip()
    {
        foreach (var mode in BlendModes.Pixel)
        {
            var doc = new DocumentBuilder(64, 64).AddRasterLayer("A").Build();
            new CommandHistory().Execute(new SetLayerPropertiesCommand(doc, doc.Layers[0], doc.Layers[0].Properties with { BlendMode = mode, Opacity = 0.37f }));
            var p = RoundTrip(doc).Layers[0].Properties;
            Assert.Equal(mode, p.BlendMode);
            Assert.Equal(0.37f, p.Opacity);
        }
    }

    [Fact]
    public void Groups_RoundTrip_NestedWithSettings()
    {
        var doc = new DocumentBuilder(W, H, frameCount: 3)
            .AddRasterLayer("Paper", 1f, Fill((_, _) => Rgba.Pack(250, 248, 240, 255)))
            .BeginGroup("Character", BlendMode.PassThrough, 0.8f)
            .AddRasterLayer("Colour", 1f, Fill((x, y) => (x / 40 + y / 30) % 3 == 0 ? Rgba.Pack(30, 120, 250, 200) : 0))
            .BeginGroup("Lines", BlendMode.Multiply, 0.6f)
            .AddRasterLayer("Ink", 1f, Fill((x, y) => (x + y) % 50 < 6 ? Rgba.Pack(20, 20, 20, 255) : 0))
            .EndGroup()
            .BeginGroup("Empty").EndGroup()
            .EndGroup()
            .AddRasterLayer("Shade", 0.5f, Fill((x, _) => x > W / 2 ? Rgba.Pack(0, 0, 80, 255) : 0))
            .Build();
        doc.AllLayers.Single(l => l.Name == "Shade").ClipToBelow = true; // clipped to the Character group
        doc.AllLayers.Single(l => l.Name == "Empty").Visible = false;

        var loaded = RoundTrip(doc);
        string Describe(Document d) => string.Join(" | ", d.AllLayers.Select(l =>
            $"{l.Id.Value}:{l.Name}@{l.Depth}:{l.GetType().Name}:{l.Properties}:{l.Parent?.Name}"));
        Assert.Equal(Describe(doc), Describe(loaded));
        for (int f = 0; f < doc.FrameCount; f++) Assert.Equal(Composite(doc, f), Composite(loaded, f));
        // Ids keep counting after the highest one in the file.
        Assert.True(loaded.NextLayerIdValue > doc.AllLayers.Max(l => l.Id.Value));
    }

    [Fact]
    public void UnknownLayerKind_IsRefusedWithItsName()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("A").Build();
        using var ms = new MemoryStream();
        GopaintFile.Save(ms, DocumentSnapshot.Capture(doc));
        var bytes = ms.ToArray();
        using var edited = new MemoryStream();
        edited.Write(bytes);
        using (var zip = new ZipArchive(edited, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.GetEntry("manifest.json")!;
            string json;
            using (var r = new StreamReader(entry.Open())) json = r.ReadToEnd();
            entry.Delete();
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            w.Write(json.Replace("\"kind\":\"raster\"", "\"kind\":\"vector\""));
        }
        edited.Position = 0;
        var ex = Assert.Throws<GopaintFormatException>(() => GopaintFile.Load(edited));
        Assert.Contains("vector", ex.Message);
    }

    [Fact]
    public void Extras_AreStored_AndIgnoredOnLoad()
    {
        var (doc, _) = Rich();
        using var ms = new MemoryStream();
        GopaintFile.Save(ms, DocumentSnapshot.Capture(doc), new Dictionary<string, byte[]> { ["thumbnail.png"] = new byte[] { 1, 2, 3 } });
        ms.Position = 0;
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: true))
            Assert.NotNull(zip.GetEntry("thumbnail.png"));
        ms.Position = 0;
        Assert.Equal(3, GopaintFile.Load(ms).Layers.Count);
    }

    [Fact]
    public void NewerVersion_IsRefused()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open(), Encoding.UTF8))
            w.Write($$"""{"format":"gopaint","version":{{CoreInfo.FileFormatVersion + 1}},"canvas":{"width":10,"height":10},"fps":24,"frameCount":1,"layers":[]}""");
        ms.Position = 0;
        var ex = Assert.Throws<GopaintFormatException>(() => GopaintFile.Load(ms));
        Assert.Contains("newer", ex.Message);
    }

    [Fact]
    public void CorruptOrTruncated_ThrowsFormatException()
    {
        var (doc, _) = Rich();
        using var ms = new MemoryStream();
        GopaintFile.Save(ms, DocumentSnapshot.Capture(doc));
        var bytes = ms.ToArray();

        Assert.Throws<GopaintFormatException>(() => GopaintFile.Load(new MemoryStream(bytes[..(bytes.Length / 2)])));
        Assert.Throws<GopaintFormatException>(() => GopaintFile.Load(new MemoryStream(Encoding.UTF8.GetBytes("not a zip"))));
        var flipped = (byte[])bytes.Clone();
        for (int i = 200; i < flipped.Length - 200; i += 97) flipped[i] ^= 0x5A;
        Assert.Throws<GopaintFormatException>(() => GopaintFile.Load(new MemoryStream(flipped)));
    }

    [Fact]
    public void SaveToPath_IsAtomic()
    {
        string dir = Path.Combine(Path.GetTempPath(), "gopaint-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "a.gopaint");
            var (doc, _) = Rich();
            GopaintFile.SaveToPath(path, DocumentSnapshot.Capture(doc));
            var before = File.ReadAllBytes(path);

            // A save that fails half-way (reserved extra name) must leave the old file and no temp file.
            Assert.ThrowsAny<Exception>(() => GopaintFile.SaveToPath(path, DocumentSnapshot.Capture(doc),
                new Dictionary<string, byte[]> { ["manifest.json"] = new byte[1] }));
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.False(File.Exists(path + ".tmp"));
            Assert.Equal(3, GopaintFile.LoadFromPath(path).Layers.Count);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Snapshot_IsUnaffectedByLaterEdits()
    {
        var (doc, history) = Rich();
        var snap = DocumentSnapshot.Capture(doc);
        var expected = Composite(doc, 0);
        var ink = (RasterLayer)doc.Layers[2];
        var s = new StrokeSession(doc, ink, 0, Brush with { Diameter = 120 }, StrokeMode.Paint);
        s.Add(new StrokeSample(300, 150, 1f));
        history.Execute(s.End()!); // edits after capture, as if the user kept painting during a background save
        using var ms = new MemoryStream();
        GopaintFile.Save(ms, snap);
        ms.Position = 0;
        Assert.Equal(expected, Composite(GopaintFile.Load(ms), 0));
    }

    // ---------------------------------------------------------------- dirty tracking

    [Fact]
    public void Dirty_FollowsUndoRedoMergeAndSave()
    {
        var doc = new DocumentBuilder(64, 64).AddRasterLayer("A").Build();
        var l = doc.Layers[0];
        var h = new CommandHistory();
        Assert.False(h.IsDirty);
        h.Execute(new SetLayerPropertiesCommand(doc, l, l.Properties with { Opacity = 0.5f }));
        Assert.True(h.IsDirty);
        h.Undo();
        Assert.False(h.IsDirty);
        h.Redo();
        h.MarkSaved();
        Assert.False(h.IsDirty);
        h.Execute(new SetLayerPropertiesCommand(doc, l, l.Properties with { Opacity = 0.4f }), mergeWithPrevious: true); // merges into the saved step
        Assert.True(h.IsDirty);
        h.Undo();
        Assert.True(h.IsDirty); // back to the very start, not the saved state
        h.Redo();
        h.MarkSaved();
        h.Undo();
        h.Execute(new SetLayerPropertiesCommand(doc, l, l.Properties with { Visible = false })); // the saved state is gone for good
        h.Undo();
        Assert.True(h.IsDirty);
    }

    [Fact]
    public void Dirty_BackgroundSave_EditsMeanwhileStayUnsaved()
    {
        var doc = new DocumentBuilder(64, 64).AddRasterLayer("A").Build();
        var l = doc.Layers[0];
        var h = new CommandHistory();
        h.Execute(new SetLayerPropertiesCommand(doc, l, l.Properties with { Opacity = 0.5f }));
        long token = h.StateToken;                    // snapshot taken here…
        h.Execute(new SetLayerPropertiesCommand(doc, l, l.Properties with { Visible = false })); // …user keeps working
        h.MarkSaved(token);                           // …save finishes
        Assert.True(h.IsDirty);
        h.Undo();
        Assert.False(h.IsDirty);
        h.MarkUnsaved();
        Assert.True(h.IsDirty);
    }

    [Fact]
    public void Dirty_AfterTrim_UndoingEverythingLeftIsNotClean()
    {
        var doc = new DocumentBuilder(64, 64).AddRasterLayer("A").Build();
        var l = doc.Layers[0];
        var h = new CommandHistory(maxSteps: 2);
        for (int i = 1; i <= 4; i++) h.Execute(new SetLayerPropertiesCommand(doc, l, l.Properties with { Opacity = i / 10f }));
        while (h.Undo()) { }
        Assert.True(h.IsDirty); // opacity 0.2 is still applied: the first edits were trimmed away
    }

    // ---------------------------------------------------------------- import / thumbnail

    [Fact]
    public void FromImage_CentresAndCrops_KeyedAtFrame()
    {
        var doc = new DocumentBuilder(100, 60, frameCount: 5).AddRasterLayer("Paper").Build();
        int w = 140, h = 20;
        var img = new uint[w * h];
        for (int i = 0; i < img.Length; i++) img[i] = Rgba.Pack((byte)(i % w), 0, 0, 255);
        var cmd = AddLayerCommand.FromImage(doc, 1, "img", img, w, h, frame: 2);
        var history = new CommandHistory();
        history.Execute(cmd);
        var layer = (RasterLayer)cmd.Layer;
        Assert.Null(layer.Track.CelAt(1));
        var grid = layer.Track.CelAt(2)!.Grid;
        // Centred: image x 20 lands on canvas x 0; rows 20..39.
        Assert.Equal(Rgba.Pack(20, 0, 0, 255), grid.GetPixel(0, 20));
        Assert.Equal(Rgba.Pack(119, 0, 0, 255), grid.GetPixel(99, 39));
        Assert.Equal(0u, grid.GetPixel(50, 19));
        Assert.All(grid.Coords, c => Assert.True(grid.GetTile(c)!.IsFrozen));
        history.Undo();
        Assert.Single(doc.Layers);
    }

    [Fact]
    public void ThumbnailFrame_FitsAndShowsThePicture()
    {
        var (doc, _) = Rich();
        var (px, w, h) = Thumbnail.RenderFrame(doc, 0, 64, 64);
        Assert.Equal((64, 32), (w, h));
        Assert.Equal(255, Rgba.A(px[w * h - 1])); // opaque paper in the corner
    }

    // ---------------------------------------------------------------- perf

    [Fact, Trait("Category", "Perf")]
    public void SaveLoad_1080p_24Frames_3Layers()
    {
        var rng = new Random(1);
        var doc = new DocumentBuilder(1920, 1080, frameCount: 24)
            .AddRasterLayer("Paper", 1f, Enumerable.Repeat(Rgba.Pack(250, 248, 240, 255), 1920 * 1080).ToArray())
            .AddRasterLayer("Colour").AddRasterLayer("Ink").Build();
        var history = new CommandHistory();
        foreach (var layer in doc.Layers.Skip(1).Cast<RasterLayer>())
            for (int f = 0; f < 24; f++)
            {
                if (f > 0) history.Execute(TrackEditCommand.NewDrawing(doc, layer, f - 1, duplicate: false)!);
                var s = new StrokeSession(doc, layer, f, Brush with { Diameter = 60 }, StrokeMode.Paint);
                for (int i = 0; i <= 40; i++) s.Add(new StrokeSample(100 + i * 40, 300 + rng.Next(400), 1f));
                history.Execute(s.End()!);
            }

        using var ms = new MemoryStream();
        var sw = Stopwatch.StartNew();
        var snap = DocumentSnapshot.Capture(doc);
        double captureMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        GopaintFile.Save(ms, snap);
        double saveMs = sw.Elapsed.TotalMilliseconds;
        ms.Position = 0;
        sw.Restart();
        var loaded = GopaintFile.Load(ms);
        double loadMs = sw.Elapsed.TotalMilliseconds;
        output.WriteLine($"capture {captureMs:0.0} ms · save {saveMs:0} ms · load {loadMs:0} ms · {ms.Length / 1024} KiB");
        Assert.Equal(24, loaded.FrameCount);
        Assert.True(saveMs < 5000 && loadMs < 5000);
    }
}
