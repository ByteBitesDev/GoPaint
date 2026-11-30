using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.Core.Painting;

/// <summary>
/// Runs the paint pipeline once on a throwaway document so the JIT compiles the hot paths before the user's
/// first stroke (otherwise that stroke hitches for ~30 ms). Safe to call from a background thread.
/// </summary>
public static class Warmup
{
    public static void Run()
    {
        var doc = new DocumentBuilder(600, 300).AddRasterLayer("Below").AddRasterLayer("Ink").AddRasterLayer("Above").Build();
        var layer = (RasterLayer)doc.Layers[1];
        var history = new CommandHistory();
        var dst = new uint[Tile.PixelCount];

        foreach (var (mode, diameter) in new[] { (StrokeMode.Paint, 300f), (StrokeMode.Paint, 8f), (StrokeMode.Erase, 120f) })
        {
            var session = new StrokeSession(doc, layer, 0, new BrushSettings { Diameter = diameter, Hardness = 0.5f }, mode);
            var preview = new PreviewCompositor(doc, 0, session.Preview);
            for (int i = 0; i < 20; i++)
            {
                session.Add(new StrokeSample(20 + i * 25, 150, 0.5f + i * 0.02f));
                foreach (var (coord, rect) in session.Preview.Buffer.TakeDirtyTiles())
                    preview.CompositeRegion(coord, rect, dst);
            }
            if (session.End() is { } cmd) history.Execute(cmd);
        }
        foreach (var coord in doc.CanvasTiles) FrameCompositor.CompositeTile(doc, 0, coord, dst);
        history.Undo();
    }
}
