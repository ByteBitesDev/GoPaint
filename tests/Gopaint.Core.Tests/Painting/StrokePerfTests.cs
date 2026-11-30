using System.Diagnostics;
using Gopaint.Core.History;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;
using Xunit.Abstractions;

namespace Gopaint.Core.Tests.Painting;

/// <summary>Smoke-level timing for the plan's budget (4K canvas, 200px brush). Bounds are generous to avoid flakiness.</summary>
[Trait("Category", "Perf")]
public class StrokePerfTests(ITestOutputHelper output)
{
    [Fact]
    public void BigBrushStroke_On4K_StaysWithinBudget()
    {
        var doc = new DocumentBuilder(3840, 2160).AddRasterLayer("Paper").AddRasterLayer("Ink").Build();
        var layer = (RasterLayer)doc.Layers[1];
        var brush = new BrushSettings { Diameter = 200, Hardness = 0.5f, Spacing = 0.1f };
        var history = new CommandHistory();

        // Warm up JIT.
        RunStroke(doc, layer, brush, history, 100);
        history.Undo();

        var sw = Stopwatch.StartNew();
        var session = new StrokeSession(doc, layer, 0, brush, StrokeMode.Paint);
        for (int i = 0; i <= 300; i++) session.Add(new StrokeSample(200 + i * 10, 1000 + MathF.Sin(i * 0.05f) * 600, 1f));
        var rasterMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        var cmd = session.End()!;
        var buildMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        history.Execute(cmd);
        var applyMs = sw.Elapsed.TotalMilliseconds;

        output.WriteLine($"dabs={session.DabCount} tiles={cmd.Tiles.Count} rasterize={rasterMs:0.0}ms " +
                         $"(≈{rasterMs / session.DabCount:0.000}ms/dab) build-commit={buildMs:0.0}ms execute={applyMs:0.0}ms");
        Assert.True(buildMs + applyMs < 200, $"commit took {buildMs + applyMs:0.0}ms");
    }

    private static void RunStroke(Document doc, RasterLayer layer, BrushSettings brush, CommandHistory history, int n)
    {
        var s = new StrokeSession(doc, layer, 0, brush, StrokeMode.Paint);
        for (int i = 0; i <= n; i++) s.Add(new StrokeSample(100 + i * 5, 100, 1f));
        history.Execute(s.End()!);
    }
}
