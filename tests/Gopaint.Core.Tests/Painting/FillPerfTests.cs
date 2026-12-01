using System.Diagnostics;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;
using Xunit.Abstractions;

namespace Gopaint.Core.Tests.Painting;

/// <summary>Timing for a fill over (nearly) the whole canvas — the worst case: every pixel is in the region.</summary>
[Trait("Category", "Perf")]
public class FillPerfTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1920, 1080, 0, 1)]
    [InlineData(1920, 1080, 5, 2)]
    [InlineData(3840, 2160, 5, 2)]
    public void FullCanvasFill(int w, int h, int gaps, int expand)
    {
        var paper = new uint[w * h];
        Array.Fill(paper, Rgba.Pack(250, 248, 242, 255));
        for (int x = 0; x < w; x++) paper[(h / 2) * w + x] = Rgba.Pack(0, 0, 0, 255); // one line across: two regions
        var doc = new DocumentBuilder(w, h).AddRasterLayer("Paper", 1f, paper).AddRasterLayer("Colour").Build();
        var colour = (RasterLayer)doc.Layers[1];
        var settings = new FillSettings { CloseGaps = gaps, Expand = expand };
        uint red = Rgba.Pack(255, 0, 0, 255);

        FloodFill.Create(doc, colour, 0, 10, 10, red, settings); // JIT warm-up
        var sw = Stopwatch.StartNew();
        var cmd = FloodFill.Create(doc, colour, 0, 10, 10, red, settings)!;
        double ms = sw.Elapsed.TotalMilliseconds;

        output.WriteLine($"{w}×{h} gaps={gaps} expand={expand}: {ms:0.0} ms, {cmd.Tiles.Count} tiles");
        Assert.True(ms < (w > 2000 ? 2000 : 500), $"fill took {ms:0.0} ms");
    }
}
