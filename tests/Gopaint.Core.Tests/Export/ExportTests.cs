using Gopaint.Core.Export;
using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.IO;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Tests.Export;

public class ExportTests
{
    private const int W = 300, H = 200;

    private static uint[] Fill(int w, int h, Func<int, int, uint> f)
    {
        var px = new uint[w * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) px[y * w + x] = f(x, y);
        return px;
    }

    private static readonly uint Paper = Rgba.Pack(250, 248, 240, 255);

    /// <summary>Paper + a 4-frame "ball" on Ink (drawings on frames 0, 1, 3; frame 2 holds drawing 2) + a group.</summary>
    private static Document Animation(bool paper = true)
    {
        var b = new DocumentBuilder(W, H, fps: 12, frameCount: 4);
        if (paper) b.AddRasterLayer("Paper", 1f, Fill(W, H, (_, _) => Paper));
        var doc = b.BeginGroup("G", BlendMode.PassThrough, 0.8f)
            .AddRasterLayer("Shape", 0.7f, Fill(W, H, (x, y) => (x / 30 + y / 20) % 3 == 0 ? Rgba.Pack(30, 120, 250, 200) : 0))
            .AddRasterLayer("Ink").EndGroup().Build();
        var ink = (RasterLayer)doc.AllLayers.Single(l => l.Name == "Ink");
        var history = new CommandHistory();
        void Ball(int frame, float x)
        {
            var s = new StrokeSession(doc, ink, frame, new BrushSettings { Diameter = 40, Hardness = 0.9f, Color = Rgba.Pack(200, 30, 40, 255) }, StrokeMode.Paint);
            s.Add(new StrokeSample(x, 100, 1f));
            history.Execute(s.End()!);
        }
        Ball(0, 40);
        history.Execute(TrackEditCommand.NewDrawing(doc, ink, 0, duplicate: false)!); // frame 1
        Ball(1, 120);
        history.Execute(TrackEditCommand.NewDrawing(doc, ink, 3, duplicate: false)!); // frame 3 (frame 2 holds drawing 2)
        Ball(3, 260);
        return doc;
    }

    /// <summary>The visible picture straight from the compositor (premultiplied, canvas-sized).</summary>
    private static uint[] Composite(Document doc, int frame)
    {
        var px = new uint[doc.Width * doc.Height];
        var tile = new uint[Tile.PixelCount];
        foreach (var c in doc.CanvasTiles)
        {
            FrameCompositor.CompositeTile(doc, frame, c, tile);
            var r = c.PixelBounds.Intersect(doc.Bounds);
            for (int y = r.Y; y < r.Bottom; y++)
                tile.AsSpan((y - c.Y * Tile.Size) * Tile.Size + r.X - c.X * Tile.Size, r.Width).CopyTo(px.AsSpan(y * doc.Width + r.X));
        }
        return px;
    }

    private static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "gopaint-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---------------------------------------------------------------- snapshot copy

    [Fact]
    public void SnapshotCopy_LooksTheSame_AndIgnoresLaterEdits()
    {
        var doc = Animation();
        var snapshot = DocumentSnapshot.Capture(doc);
        var copy = snapshot.ToDocument();
        for (int f = 0; f < doc.FrameCount; f++) Assert.Equal(Composite(doc, f), Composite(copy, f));
        Assert.Equal(doc.AllLayers.Select(l => (l.Id, l.Name, l.Parent?.Name)), copy.AllLayers.Select(l => (l.Id, l.Name, l.Parent?.Name)));

        var before = Composite(copy, 0);
        var ink = (RasterLayer)doc.AllLayers.Single(l => l.Name == "Ink");
        var s = new StrokeSession(doc, ink, 0, new BrushSettings { Diameter = 80 }, StrokeMode.Paint);
        s.Add(new StrokeSample(150, 100, 1f));
        new CommandHistory().Execute(s.End()!);
        Assert.NotEqual(before, Composite(doc, 0));
        Assert.Equal(before, Composite(copy, 0));
    }

    // ---------------------------------------------------------------- rendering

    [Fact]
    public void Renderer_AtFullSize_IsTheDisplayedPicture()
    {
        var doc = Animation(paper: false);
        var transparent = new FrameRenderer(doc, new ExportOptions(ExportFormat.Png, 0, 0, Transparent: true)).Render(1, out _);
        Assert.Equal(Composite(doc, 1).Select(Rgba.Unpremultiply), transparent);

        var flat = new FrameRenderer(doc, new ExportOptions(ExportFormat.Png, 0, 0, Background: Rgba.Pack(10, 20, 30, 255))).Render(1, out _);
        Assert.All(flat, p => Assert.Equal(255, Rgba.A(p)));
        Assert.Equal(Rgba.Pack(10, 20, 30, 255), flat[10 * W + 45]); // an empty spot = background
    }

    [Fact]
    public void Renderer_ReportsHolds_AndScales()
    {
        var doc = Animation();
        var r = new FrameRenderer(doc, new ExportOptions(ExportFormat.Gif, 0, 3));
        var f1 = r.Render(1, out bool h1);
        var f2 = r.Render(2, out bool h2);
        r.Render(3, out bool h3);
        Assert.False(h1);
        Assert.True(h2);
        Assert.Same(f1, f2);
        Assert.False(h3);

        var half = new FrameRenderer(doc, new ExportOptions(ExportFormat.Png, 0, 0, Scale: 0.5f));
        Assert.Equal((W / 2, H / 2), (half.Width, half.Height));
        var full = new FrameRenderer(doc, new ExportOptions(ExportFormat.Png, 0, 0)).Render(0, out _);
        var small = half.Render(0, out _);
        // Box average of the 2×2 block (all opaque here).
        int x = 20, y = 50;
        uint[] block = { full[2 * y * W + 2 * x], full[2 * y * W + 2 * x + 1], full[(2 * y + 1) * W + 2 * x], full[(2 * y + 1) * W + 2 * x + 1] };
        byte Avg(Func<uint, byte> ch) => (byte)((block.Sum(p => ch(p)) + 2) / 4);
        Assert.Equal(Rgba.Pack(Avg(Rgba.R), Avg(Rgba.G), Avg(Rgba.B), 255), small[y * (W / 2) + x]);

        var dbl = new FrameRenderer(doc, new ExportOptions(ExportFormat.Png, 0, 0, Scale: 2f)).Render(0, out _);
        Assert.Equal(full[y * W + x], dbl[(2 * y + 1) * (2 * W) + 2 * x + 1]); // whole-pixel blocks
    }

    // ---------------------------------------------------------------- PNG

    [Theory]
    [InlineData(true, 6)]
    [InlineData(false, 2)]
    public void Png_RoundTrips_RgbaOrRgb(bool transparent, int colorType)
    {
        const int w = 37, h = 23; // odd sizes
        var px = Fill(w, h, (x, y) => Rgba.Pack((byte)(x * 7), (byte)(y * 11), (byte)(x * y), transparent ? (byte)((x + y) * 5) : (byte)255));
        if (transparent) px = px.Select(p => Rgba.A(p) == 0 ? 0 : p).ToArray();
        using var ms = new MemoryStream();
        PngWriter.Write(ms, px, w, h);
        var (decoded, dw, dh, type) = Decoders.Png(ms.ToArray());
        Assert.Equal((w, h, colorType), (dw, dh, type));
        Assert.Equal(px, decoded);
    }

    [Fact]
    public void PngSequence_NumbersFromOne_CopiesHolds_AndCurrentFramePng()
    {
        var doc = Animation();
        string dir = TempDir();
        try
        {
            var files = Exporter.Export(doc, new ExportOptions(ExportFormat.PngSequence, 1, 3), Path.Combine(dir, "shot.png"));
            Assert.Equal(new[] { "shot_0002.png", "shot_0003.png", "shot_0004.png" }, files.Select(Path.GetFileName));
            Assert.Equal(3, Directory.GetFiles(dir).Length); // no .tmp left behind
            var r = new FrameRenderer(doc, new ExportOptions(ExportFormat.PngSequence, 0, 3));
            for (int f = 1; f <= 3; f++)
            {
                var expected = r.Render(f, out _);
                Assert.Equal(expected, Decoders.Png(File.ReadAllBytes(Path.Combine(dir, $"shot_{f + 1:D4}.png"))).Pixels);
            }

            string single = Path.Combine(dir, "still.png");
            Exporter.Export(doc, new ExportOptions(ExportFormat.Png, 3, 3, Scale: 0.5f), single);
            var (_, sw, sh, _) = Decoders.Png(File.ReadAllBytes(single));
            Assert.Equal((W / 2, H / 2), (sw, sh));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Export_Cancelled_LeavesNothingBehind()
    {
        var doc = Animation();
        string dir = TempDir();
        try
        {
            using var cts = new CancellationTokenSource();
            var progress = new Progress<double>(); // reported but cancellation comes first
            cts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() =>
                Exporter.Export(doc, new ExportOptions(ExportFormat.PngSequence, 0, 3), Path.Combine(dir, "x.png"), progress, cts.Token));
            Assert.ThrowsAny<OperationCanceledException>(() =>
                Exporter.Export(doc, new ExportOptions(ExportFormat.Gif, 0, 3), Path.Combine(dir, "x.gif"), null, cts.Token));
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------------------------------------------------------------- GIF

    [Fact]
    public void Gif_FewColours_IsExact_HoldsMerged_DelaysSumToDuration()
    {
        // Flat colours only (< 255 distinct): the palette is exact, so frames must decode bit-for-bit.
        var doc = new DocumentBuilder(64, 40, fps: 12, frameCount: 6)
            .AddRasterLayer("Paper", 1f, Fill(64, 40, (_, _) => Paper))
            .AddRasterLayer("Ink").Build();
        var ink = (RasterLayer)doc.Layers[1];
        var history = new CommandHistory();
        for (int k = 0; k < 3; k++)
        {
            if (k > 0) history.Execute(TrackEditCommand.NewDrawing(doc, ink, 2 * k, duplicate: false)!); // drawings on 0, 2, 4 (a held frame gets the key)
            var s = new StrokeSession(doc, ink, 2 * k, new BrushSettings { Diameter = 6, Hardness = 1f, Color = Rgba.Pack((byte)(60 * k), 40, 200, 255) }, StrokeMode.Paint);
            s.Add(new StrokeSample(10 + 20 * k, 20, 1f));
            history.Execute(s.End()!);
        }
        Assert.Equal(new[] { 0, 2, 4 }, ink.Track.KeyFrames);

        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "a.gif");
            Exporter.Export(doc, new ExportOptions(ExportFormat.Gif, 0, 5), path);
            var (frames, w, h, loops) = Decoders.Gif(File.ReadAllBytes(path));
            Assert.True(loops);
            Assert.Equal((64, 40), (w, h));
            Assert.Equal(3, frames.Count); // each drawing holds 2 frames → merged
            Assert.Equal(50, frames.Sum(f => f.DelayCs)); // 6 frames at 12 fps = 0.5 s
            var r = new FrameRenderer(doc, new ExportOptions(ExportFormat.Gif, 0, 5));
            for (int k = 0; k < 3; k++) Assert.Equal(r.Render(2 * k, out _), frames[k].Pixels);
            Assert.True(frames[1].W < 64 || frames[1].H < 40); // later frames store only what changed
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Gif_Transparent_ClearsBetweenFrames()
    {
        var doc = Animation(paper: false);
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "t.gif");
            Exporter.Export(doc, new ExportOptions(ExportFormat.Gif, 0, 3, Transparent: true), path);
            var (frames, _, _, _) = Decoders.Gif(File.ReadAllBytes(path));
            Assert.Equal(3, frames.Count);
            Assert.All(frames, f => Assert.Equal(2, f.Disposal));
            var r = new FrameRenderer(doc, new ExportOptions(ExportFormat.Gif, 0, 3, Transparent: true));
            var first = r.Render(0, out _);
            for (int i = 0; i < first.Length; i++)
                Assert.Equal(Rgba.A(first[i]) < 128, frames[0].Pixels[i] == 0); // transparency survives
            // The first ball (x = 40) is gone in the second frame.
            Assert.Equal(0u, frames[1].Pixels[100 * W + 40]);
            Assert.NotEqual(0u, frames[0].Pixels[100 * W + 40]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Gif_ManyColours_StaysCloseAndLzwSurvivesTableResets()
    {
        // A smooth gradient (thousands of colours) forces median cut and long LZW streams with table resets.
        const int w = 400, h = 300;
        var px = Fill(w, h, (x, y) => Rgba.Pack((byte)(x * 255 / w), (byte)(y * 255 / h), (byte)((x + y) % 256), 255));
        var builder = new GifPaletteBuilder();
        builder.Add(px, false);
        var palette = builder.Build();
        Assert.Equal(GifWriter.MaxColors, palette.Length);
        using var ms = new MemoryStream();
        var gif = new GifWriter(ms, w, h, palette, transparent: false);
        gif.AddFrame(px, 10);
        gif.Finish();
        var (frames, _, _, _) = Decoders.Gif(ms.ToArray());
        var decoded = Assert.Single(frames).Pixels;
        double err = 0;
        for (int i = 0; i < px.Length; i++)
            err += Math.Abs(Rgba.R(px[i]) - Rgba.R(decoded[i])) + Math.Abs(Rgba.G(px[i]) - Rgba.G(decoded[i])) + Math.Abs(Rgba.B(px[i]) - Rgba.B(decoded[i]));
        Assert.InRange(err / px.Length / 3, 0, 12); // mean error per channel
    }

    // ---------------------------------------------------------------- GIF dithering

    /// <summary>Mean over 8×8 blocks of |average of decoded − average of source| (red channel): what the eye sees from afar.</summary>
    private static double BlockError(uint[] src, uint[] decoded, int w, int h)
    {
        double total = 0;
        int blocks = 0;
        for (int by = 0; by + 8 <= h; by += 8)
            for (int bx = 0; bx + 8 <= w; bx += 8)
            {
                double a = 0, b = 0;
                for (int y = by; y < by + 8; y++)
                    for (int x = bx; x < bx + 8; x++) { a += Rgba.R(src[y * w + x]); b += Rgba.R(decoded[y * w + x]); }
                total += Math.Abs(a - b) / 64;
                blocks++;
            }
        return total / blocks;
    }

    [Theory]
    [InlineData(GifDither.Pattern)]
    [InlineData(GifDither.Diffusion)]
    public void Gif_Dither_KeepsGradientsSmooth(GifDither dither)
    {
        // A grey ramp with only 9 greys in the palette: without dithering it bands (up to 16 off per block).
        const int w = 256, h = 64;
        var px = Fill(w, h, (x, _) => Rgba.Pack((byte)x, (byte)x, (byte)x, 255));
        var palette = Enumerable.Range(0, 9).Select(i => { byte v = (byte)Math.Min(255, i * 32); return Rgba.Pack(v, v, v, 255); }).ToArray();
        double Error(GifDither d)
        {
            using var ms = new MemoryStream();
            var gif = new GifWriter(ms, w, h, palette, transparent: false, d);
            gif.AddFrame(px, 10);
            gif.Finish();
            return BlockError(px, Assert.Single(Decoders.Gif(ms.ToArray()).Frames).Pixels, w, h);
        }
        double none = Error(GifDither.None), dithered = Error(dither);
        Assert.True(none > 6, $"no dither {none:0.0}");
        Assert.True(dithered < none / 2, $"{dither} {dithered:0.0} vs none {none:0.0}");
    }

    [Fact]
    public void Gif_PatternDither_IsStableAcrossFrames()
    {
        // The same picture twice, then a small change: pattern dithering mustn't make the unchanged area crawl.
        const int w = 128, h = 64;
        var a = Fill(w, h, (x, y) => Rgba.Pack((byte)(x * 2), (byte)(y * 4), 90, 255));
        var b = (uint[])a.Clone();
        for (int y = 10; y < 20; y++) for (int x = 10; x < 20; x++) b[y * w + x] = Rgba.Pack(255, 0, 0, 255);
        var palette = new[] { 0u, 64u, 128u, 192u, 255u }.SelectMany(r => new[] { 0u, 128u, 255u }.Select(g => Rgba.Pack((byte)r, (byte)g, 90, 255))).ToArray();
        using var ms = new MemoryStream();
        var gif = new GifWriter(ms, w, h, palette, transparent: false, GifDither.Pattern);
        gif.AddFrame(a, 10);
        gif.AddFrame(a, 10);
        gif.AddFrame(b, 10);
        gif.Finish();
        var frames = Decoders.Gif(ms.ToArray()).Frames;
        Assert.Equal((1, 1), (frames[1].W, frames[1].H)); // nothing changed
        Assert.True(frames[2].W <= 10 && frames[2].H <= 10, $"{frames[2].W}×{frames[2].H}"); // only the red square
    }

    [Fact]
    public void Gif_ExactPalette_IgnoresDither()
    {
        var doc = new DocumentBuilder(64, 40, fps: 12, frameCount: 1)
            .AddRasterLayer("Paper", 1f, Fill(64, 40, (_, _) => Paper))
            .AddRasterLayer("Ink", 1f, Fill(64, 40, (x, _) => x < 30 ? Rgba.Pack(10, 200, 30, 255) : 0)).Build();
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "d.gif");
            var options = new ExportOptions(ExportFormat.Gif, 0, 0, Dither: GifDither.Diffusion);
            Exporter.Export(doc, options, path);
            Assert.Equal(new FrameRenderer(doc, options).Render(0, out _), Assert.Single(Decoders.Gif(File.ReadAllBytes(path)).Frames).Pixels);
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------------------------------------------------------------- APNG

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apng_IsLossless_HoldsMerged_DelaysExact(bool transparent)
    {
        var doc = Animation(paper: !transparent);
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "a.png");
            var options = new ExportOptions(ExportFormat.Apng, 0, 3, Transparent: transparent);
            var files = Exporter.Export(doc, options, path);
            Assert.Equal(new[] { path }, files);
            Assert.False(File.Exists(path + ".tmp"));
            var (frames, w, h, colorType, plays) = Decoders.Apng(File.ReadAllBytes(path));
            Assert.Equal((W, H), (w, h));
            Assert.Equal(transparent ? 6 : 2, colorType);
            Assert.Equal(0, plays); // loops forever
            Assert.Equal(3, frames.Count); // frame 2 holds drawing 2
            Assert.Equal(new[] { 1, 2, 1 }, frames.Select(f => f.DelayNum));
            Assert.All(frames, f => Assert.Equal(12, f.DelayDen));
            var r = new FrameRenderer(doc, options);
            int[] starts = { 0, 1, 3 };
            for (int k = 0; k < 3; k++)
            {
                var expected = r.Render(starts[k], out _);
                if (transparent) expected = expected.Select(p => Rgba.A(p) == 0 ? 0u : p).ToArray(); // fully transparent: colour is irrelevant
                var got = transparent ? frames[k].Pixels.Select(p => Rgba.A(p) == 0 ? 0u : p).ToArray() : frames[k].Pixels;
                Assert.Equal(expected, got);
            }
            Assert.True(frames[1].W < W || frames[1].H < H); // later frames store only what changed
        }
        finally { Directory.Delete(dir, true); }
    }
}
