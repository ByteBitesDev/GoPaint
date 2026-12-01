using Gopaint.Core.Imaging;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Tests.Painting;

/// <summary>The optimized paths must match the simple reference implementations.</summary>
public class FastPathEquivalenceTests
{
    private static uint[] Fill(int w, int h, Func<int, int, uint> f)
    {
        var px = new uint[w * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) px[y * w + x] = f(x, y);
        return px;
    }

    /// <summary>Paper, a translucent pattern below, the active ink layer, and a translucent layer above.</summary>
    private static Document LayeredDoc(out RasterLayer ink)
    {
        const int w = 700, h = 400;
        var doc = new DocumentBuilder(w, h)
            .AddRasterLayer("Paper", 1f, Fill(w, h, (_, _) => Rgba.Pack(250, 248, 240, 255)))
            .AddRasterLayer("Below", 0.6f, Fill(w, h, (x, y) => (x / 37 + y / 23) % 3 == 0 ? Rgba.Pack(200, 50, 30, 180) : 0))
            .AddRasterLayer("Ink")
            .AddRasterLayer("Above", 0.45f, Fill(w, h, (x, y) => (x + y) % 61 < 9 ? Rgba.Pack(20, 90, 220, 200) : 0))
            .Build();
        ink = (RasterLayer)doc.Layers[2];
        return doc;
    }

    [Theory]
    [InlineData(StrokeMode.Paint, false)]
    [InlineData(StrokeMode.Erase, false)]
    [InlineData(StrokeMode.Paint, true)]
    public void IncrementalPreview_MatchesFullComposite_AndCommit(StrokeMode mode, bool alphaLock)
    {
        var doc = LayeredDoc(out var ink);
        AssertPreviewMatchesCommit(doc, ink, mode, alphaLock);
    }

    /// <summary>Layer setups for blend modes and clipping (M3). Layers: Paper, Below, Ink (active), Above.</summary>
    public static TheoryData<string> LayerSetups() => new()
    {
        "modes", "ink-is-base", "ink-clipped", "base-hidden", "ink-base-zero-opacity", "ink-base-hidden", "every-mode",
    };

    [Theory]
    [MemberData(nameof(LayerSetups))]
    public void IncrementalPreview_MatchesCommit_WithBlendModesAndClipping(string setup)
    {
        var doc = LayeredDoc(out var ink);
        Layer below = doc.Layers[1], above = doc.Layers[3];
        switch (setup)
        {
            case "modes":
                below.BlendMode = BlendMode.Multiply; ink.BlendMode = BlendMode.Screen; above.BlendMode = BlendMode.Overlay;
                break;
            case "ink-is-base":              // Above is clipped to the ink being painted.
                above.ClipToBelow = true; ink.BlendMode = BlendMode.Darken;
                break;
            case "ink-clipped":              // Ink and Above both clip to Below.
                ink.ClipToBelow = true; above.ClipToBelow = true; above.BlendMode = BlendMode.Difference;
                break;
            case "base-hidden":
                ink.ClipToBelow = true; below.Visible = false;
                break;
            case "ink-base-zero-opacity":    // An invisible base still masks what is clipped to it.
                above.ClipToBelow = true; ink.Opacity = 0f;
                break;
            case "ink-base-hidden":
                above.ClipToBelow = true; ink.Visible = false;
                break;
            case "every-mode":
                foreach (var m in BlendModes.Pixel)
                {
                    ink.BlendMode = m;
                    above.BlendMode = (BlendMode)(((int)m + 3) % BlendModes.Pixel.Length);
                    AssertPreviewMatchesCommit(LayeredDocLike(doc, out var ink2), ink2, StrokeMode.Paint, false);
                }
                return;
        }
        AssertPreviewMatchesCommit(doc, ink, StrokeMode.Paint, false);
    }

    /// <summary>
    /// Paper, Below, Group[GBelow, (Inner[) Ink, GAbove (])], Above — the active Ink inside one or two groups.
    /// </summary>
    private static Document GroupedDoc(bool nested, out RasterLayer ink)
    {
        const int w = 700, h = 400;
        var b = new DocumentBuilder(w, h)
            .AddRasterLayer("Paper", 1f, Fill(w, h, (_, _) => Rgba.Pack(250, 248, 240, 255)))
            .AddRasterLayer("Below", 0.6f, Fill(w, h, (x, y) => (x / 37 + y / 23) % 3 == 0 ? Rgba.Pack(200, 50, 30, 180) : 0))
            .BeginGroup("Group")
            .AddRasterLayer("GBelow", 0.8f, Fill(w, h, (x, y) => (x / 29 + y / 41) % 4 == 1 ? Rgba.Pack(40, 200, 120, 220) : 0));
        if (nested) b.BeginGroup("Inner", BlendMode.Overlay, 0.7f);
        b.AddRasterLayer("Ink")
            .AddRasterLayer("GAbove", 0.5f, Fill(w, h, (x, y) => (x * 3 + y) % 53 < 11 ? Rgba.Pack(230, 200, 20, 255) : 0));
        if (nested) b.EndGroup();
        var doc = b.EndGroup()
            .AddRasterLayer("Above", 0.45f, Fill(w, h, (x, y) => (x + y) % 61 < 9 ? Rgba.Pack(20, 90, 220, 200) : 0))
            .Build();
        ink = (RasterLayer)doc.AllLayers.Single(l => l.Name == "Ink");
        return doc;
    }

    /// <summary>Group setups (M6b): the active layer inside groups, groups above it, clipping to and from groups.</summary>
    public static TheoryData<string> GroupSetups() => new()
    {
        "pass-through", "pass-through-faded", "isolated", "nested", "nested-faded", "clipped-group", "clipped-group-faded",
        "ink-is-base", "ink-clipped-in-group", "group-is-base", "group-is-base-isolated", "hidden-group", "group-above-is-base",
        "zero-opacity-group",
    };

    [Theory]
    [MemberData(nameof(GroupSetups))]
    public void IncrementalPreview_MatchesCommit_WithGroups(string setup)
    {
        var doc = GroupedDoc(setup.StartsWith("nested"), out var ink);
        Layer L(string name) => doc.AllLayers.Single(l => l.Name == name);
        switch (setup)
        {
            case "pass-through":
                ink.BlendMode = BlendMode.Multiply; L("GAbove").BlendMode = BlendMode.Screen;
                break;
            case "pass-through-faded":
                L("Group").Opacity = 0.6f; ink.BlendMode = BlendMode.Overlay;
                break;
            case "isolated":
                L("Group").BlendMode = BlendMode.Multiply; L("Group").Opacity = 0.8f; ink.BlendMode = BlendMode.Screen;
                break;
            case "nested":
                break;
            case "nested-faded":
                L("Group").Opacity = 0.7f; L("Inner").BlendMode = BlendMode.PassThrough; L("Inner").Opacity = 0.5f;
                break;
            case "clipped-group":           // Group clipped to Below
                L("Group").ClipToBelow = true;
                break;
            case "clipped-group-faded":
                L("Group").ClipToBelow = true; L("Group").Opacity = 0.65f;
                break;
            case "ink-is-base":             // GAbove clipped to the ink being painted
                L("GAbove").ClipToBelow = true; L("GAbove").BlendMode = BlendMode.Difference;
                break;
            case "ink-clipped-in-group":    // Ink and GAbove clip to GBelow
                ink.ClipToBelow = true; L("GAbove").ClipToBelow = true;
                break;
            case "group-is-base":           // Above clipped to the group holding the ink: the exact (slow) path
                L("Above").ClipToBelow = true;
                break;
            case "group-is-base-isolated":
                L("Above").ClipToBelow = true; L("Group").BlendMode = BlendMode.Normal; L("Group").Opacity = 0.5f;
                break;
            case "hidden-group":
                L("Group").Visible = false;
                break;
            case "group-above-is-base":     // Ink at the top level, under a group that a layer clips to
            {
                var history = new Gopaint.Core.History.CommandHistory();
                history.Execute(MultiLayerEdits.MoveBlockTo(doc, new[] { (Layer)ink }, null, 2)!); // Paper, Below, Ink, Group, Above
                L("Above").ClipToBelow = true; L("Group").BlendMode = BlendMode.Lighten;
                break;
            }
            case "zero-opacity-group":
                L("Group").Opacity = 0f;
                break;
        }
        AssertPreviewMatchesCommit(doc, ink, StrokeMode.Paint, false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncrementalPreview_MatchesCommit_WithVideoBelow(bool inkClippedToVideo)
    {
        var doc = LayeredDoc(out var ink);
        var add = AddLayerCommand.NewVideo(doc, null, 2, "Video", Media.MediaTests.SolidClip(2, canvasW: 700, canvasH: 400), 0);
        new Gopaint.Core.History.CommandHistory().Execute(add); // Paper, Below, Video, Ink, Above
        add.Layer.Opacity = 0.6f;
        ink.ClipToBelow = inkClippedToVideo;
        AssertPreviewMatchesCommit(doc, ink, StrokeMode.Paint, false);
    }

    /// <summary>A fresh <see cref="LayeredDoc"/> with the same layer settings as <paramref name="template"/>.</summary>
    private static Document LayeredDocLike(Document template, out RasterLayer ink)
    {
        var doc = LayeredDoc(out ink);
        for (int i = 0; i < doc.Layers.Count; i++) doc.Layers[i].Apply(template.Layers[i].Properties);
        return doc;
    }

    private static void AssertPreviewMatchesCommit(Document doc, RasterLayer ink, StrokeMode mode, bool alphaLock)
    {
        var history = new Gopaint.Core.History.CommandHistory();
        // Pre-existing ink so erase / alpha lock / clipping to the ink have something to act on.
        var seed = new StrokeSession(doc, ink, 0, new BrushSettings { Diameter = 90, Hardness = 0.4f }, StrokeMode.Paint);
        foreach (var x in new[] { 50f, 300f, 650f }) seed.Add(new StrokeSample(x, 200, 1f));
        history.Execute(seed.End()!);
        ink.AlphaLock = alphaLock;

        var brush = new BrushSettings { Diameter = 140, Hardness = 0.3f, Color = Rgba.Pack(30, 160, 60, 255) };
        var session = new StrokeSession(doc, ink, 0, brush, mode);
        var preview = new PreviewCompositor(doc, 0, session.Preview);

        // Display state: full composites of every canvas tile, then incremental region updates per "frame".
        var display = new Dictionary<TileCoord, uint[]>();
        foreach (var c in doc.CanvasTiles)
        {
            display[c] = new uint[Tile.PixelCount];
            FrameCompositor.CompositeTile(doc, 0, c, display[c]);
        }
        var rng = new Random(7);
        for (int frame = 0; frame < 12; frame++)
        {
            for (int k = 0; k < 4; k++)
                session.Add(new StrokeSample(rng.Next(-50, 750), rng.Next(-50, 450), (float)rng.NextDouble()));
            foreach (var (coord, rect) in session.Preview.Buffer.TakeDirtyTiles())
                preview.CompositeRegion(coord, rect, display[coord]);
        }

        var reference = new uint[Tile.PixelCount];
        foreach (var c in doc.CanvasTiles)
        {
            FrameCompositor.CompositeTile(doc, 0, c, reference, session.Preview);
            Assert.Equal(reference, display[c]);
        }

        history.Execute(session.End()!);
        foreach (var c in doc.CanvasTiles)
        {
            FrameCompositor.CompositeTile(doc, 0, c, reference);
            Assert.Equal(reference, display[c]);
        }
    }

    [Fact]
    public void DirtyRects_CoverEveryWrittenPixel()
    {
        var buf = new StrokeBuffer(new PixelRect(0, 0, 1000, 1000));
        var r = new RoundDabRasterizer(0.5f);
        r.Rasterize(new Dab(250.3f, 128.7f, 90f, 1f), buf);   // LUT path, straddles 4 tiles
        r.Rasterize(new Dab(600.5f, 600.5f, 6f, 0.8f), buf);  // direct path

        var dirty = buf.TakeDirtyTiles().ToDictionary(d => d.Coord, d => d.LocalRect);
        foreach (var coord in buf.Tiles)
        {
            var mask = buf.GetMask(coord);
            for (int i = 0; i < Tile.PixelCount; i++)
                if (mask[i] != 0)
                    Assert.True(dirty[coord].Contains(i % Tile.Size, i / Tile.Size), $"{coord} pixel {i} not in dirty rect");
        }
        Assert.Empty(buf.TakeDirtyTiles()); // drained
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.5f)]
    [InlineData(1f)]
    public void LutDab_MatchesDirectFormula(float hardness)
    {
        // The same dab rasterized via the LUT path (large radius) must match the exact formula within ±2/255.
        var dab = new Dab(300.37f, 290.81f, 120f, 0.9f);
        var lutBuf = new StrokeBuffer(new PixelRect(0, 0, 1000, 1000));
        new RoundDabRasterizer(hardness).Rasterize(dab, lutBuf);

        float r = dab.Radius, inner = r * hardness, falloff = r - inner;
        int maxDiff = 0;
        foreach (var coord in lutBuf.Tiles)
        {
            var mask = lutBuf.GetMask(coord);
            for (int i = 0; i < Tile.PixelCount; i++)
            {
                float px = coord.X * Tile.Size + i % Tile.Size + 0.5f, py = coord.Y * Tile.Size + i / Tile.Size + 0.5f;
                float d = MathF.Sqrt((px - dab.X) * (px - dab.X) + (py - dab.Y) * (py - dab.Y));
                float cov = Math.Clamp(r - d + 0.5f, 0f, 1f);
                if (d > inner && falloff >= 1f) { float t = Math.Clamp(1f - (d - inner) / falloff, 0f, 1f); cov = Math.Min(cov, t * t * (3 - 2 * t)); }
                int expected = (int)(cov * 0.9f * 255f + 0.5f);
                maxDiff = Math.Max(maxDiff, Math.Abs(expected - mask[i]));
            }
        }
        Assert.InRange(maxDiff, 0, 2);
    }

    [Fact]
    public void CompositeRegion_MatchesFullCompositeInsideRegion_AndLeavesRestAlone()
    {
        var a = new Tile(); a.WritablePixels.Fill(Rgba.Pack(10, 20, 30, 255));
        var b = new Tile();
        for (int i = 0; i < Tile.PixelCount; i++) b.WritablePixels[i] = Rgba.Premultiply(Rgba.Pack((byte)i, (byte)(i >> 3), 99, (byte)(i * 7)));
        var layers = new[] { new CompositeLayer(a.Memory, 1f, BlendMode.Normal), new CompositeLayer(b.Memory, 0.7f, BlendMode.Normal) };

        var full = new uint[Tile.PixelCount];
        Compositor.CompositeTile(layers, full);

        var partial = new uint[Tile.PixelCount];
        Array.Fill(partial, 0xDEADBEEFu);
        var rect = new PixelRect(17, 40, 100, 33);
        Compositor.CompositeRegion(layers, partial, rect);

        for (int i = 0; i < Tile.PixelCount; i++)
        {
            bool inside = rect.Contains(i % Tile.Size, i / Tile.Size);
            Assert.Equal(inside ? full[i] : 0xDEADBEEFu, partial[i]);
        }
    }
}
