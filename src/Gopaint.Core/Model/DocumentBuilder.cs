using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>
/// Assembles a new <see cref="Document"/> (new canvas, image import, tests) before it is handed to the UI.
/// Once built, the document is edited only through commands.
/// </summary>
public sealed class DocumentBuilder
{
    private Document? _doc;

    public DocumentBuilder(int width, int height, int fps = 24, int frameCount = 1)
    {
        _doc = new Document(width, height, fps, frameCount);
    }

    private Document Doc => _doc ?? throw new InvalidOperationException("Build() was already called.");

    /// <summary>
    /// Adds a raster layer on top of the stack with one key at frame 0 holding a cel.
    /// <paramref name="straightPixels"/> (optional) is a Width×Height straight-alpha RGBA image for that cel.
    /// </summary>
    public DocumentBuilder AddRasterLayer(string name, float opacity = 1f, ReadOnlySpan<uint> straightPixels = default)
    {
        var doc = Doc;
        var layer = new RasterLayer(doc.NewLayerId(), name) { Opacity = Math.Clamp(opacity, 0f, 1f) };
        var grid = new SparseTileGrid();
        if (!straightPixels.IsEmpty)
        {
            if (straightPixels.Length != doc.Width * doc.Height)
                throw new ArgumentException("Pixel buffer must be exactly Width×Height.", nameof(straightPixels));
            grid.WriteStraightPixels(0, 0, doc.Width, doc.Height, straightPixels);
        }
        var cel = new RasterCel(doc.NewCelId(), grid);
        layer.Track.AddCel(cel);
        layer.Track.SetKey(0, cel.Id);
        doc.InsertLayer(doc.Layers.Count, layer);
        return this;
    }

    public Document Build()
    {
        var doc = Doc;
        _doc = null;
        return doc;
    }
}
