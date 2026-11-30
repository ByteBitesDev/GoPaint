using Gopaint.Core.Model;

namespace Gopaint.Core.Painting;

/// <summary>Live stroke shown on top of its cel while drawing (see <see cref="FrameCompositor"/>).</summary>
public sealed record StrokePreview(RasterLayer Layer, RasterCel Cel, StrokeBuffer Buffer, uint StraightColor, StrokeMode Mode);

/// <summary>
/// One pen-down → pen-up stroke: raw samples → stabilizer → dab spacer → rasterizer → stroke buffer.
/// Nothing touches the document until <see cref="End"/> returns a command for the history.
/// </summary>
public sealed class StrokeSession
{
    private readonly Document _document;
    private readonly IStabilizer _stabilizer;
    private readonly DabSpacer _spacer;
    private readonly IDabRasterizer _rasterizer;
    private readonly List<StrokeSample> _stable = new();
    private readonly List<Dab> _dabs = new();
    private bool _ended;

    public StrokeSession(Document document, RasterLayer layer, int frame, BrushSettings brush, StrokeMode mode,
        IDabRasterizer? rasterizer = null)
    {
        var cel = layer.Track.CelAt(frame)
            ?? throw new InvalidOperationException($"Layer '{layer.Name}' has no drawing at frame {frame}.");
        _document = document;
        Brush = brush;
        Preview = new StrokePreview(layer, cel, new StrokeBuffer(document.Bounds), brush.Color, mode);
        _stabilizer = IStabilizer.Create(brush.Stabilizer, brush.StabilizerStrength);
        _spacer = new DabSpacer(brush);
        _rasterizer = rasterizer ?? new RoundDabRasterizer(brush.Hardness);
    }

    public BrushSettings Brush { get; }
    public StrokePreview Preview { get; }
    public int DabCount { get; private set; }

    public void Add(StrokeSample sample)
    {
        if (_ended) throw new InvalidOperationException("Stroke already ended.");
        _stable.Clear();
        _stabilizer.Push(sample, _stable);
        Rasterize();
    }

    /// <summary>Finishes the stroke. Returns the command to execute, or null if nothing changed.</summary>
    public StrokeCommand? End()
    {
        if (_ended) throw new InvalidOperationException("Stroke already ended.");
        _stable.Clear();
        _stabilizer.Finish(_stable);
        Rasterize();
        _ended = true;
        return StrokeCommand.Create(_document, Preview.Layer, Preview.Cel, Preview.Buffer, Preview.StraightColor, Preview.Mode);
    }

    private void Rasterize()
    {
        foreach (var s in _stable)
        {
            _dabs.Clear();
            _spacer.Add(s, _dabs);
            foreach (var dab in _dabs) _rasterizer.Rasterize(dab, Preview.Buffer);
            DabCount += _dabs.Count;
        }
    }
}
