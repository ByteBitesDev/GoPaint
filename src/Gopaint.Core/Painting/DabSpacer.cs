namespace Gopaint.Core.Painting;

/// <summary>
/// Walks the polyline of stabilized samples and emits evenly spaced <see cref="Dab"/>s every
/// <c>Spacing × diameter</c> (at the local pressure), carrying leftover distance across segments so spacing is
/// independent of how input is chunked. Linear interpolation: with unaccumulated tablet input samples are
/// dense enough that curve fitting adds little; revisit if mouse strokes look faceted.
/// </summary>
public sealed class DabSpacer
{
    private const float MinStep = 0.5f;

    private readonly BrushSettings _brush;
    private StrokeSample _last;
    private bool _started;
    private float _untilNext;

    public DabSpacer(BrushSettings brush) => _brush = brush;

    public void Reset() => _started = false;

    public void Add(StrokeSample s, List<Dab> output)
    {
        if (!_started)
        {
            _started = true;
            _last = s;
            output.Add(MakeDab(s.X, s.Y, s.Pressure));
            _untilNext = Step(s.Pressure);
            return;
        }

        float dx = s.X - _last.X, dy = s.Y - _last.Y;
        float length = MathF.Sqrt(dx * dx + dy * dy);
        if (length <= 0f)
        {
            _last = _last with { Pressure = s.Pressure };
            return;
        }

        float travelled = 0f;
        while (_untilNext <= length - travelled)
        {
            travelled += _untilNext;
            float t = travelled / length;
            float p = _last.Pressure + (s.Pressure - _last.Pressure) * t;
            output.Add(MakeDab(_last.X + dx * t, _last.Y + dy * t, p));
            _untilNext = Step(p);
        }
        _untilNext -= length - travelled;
        _last = s;
    }

    private float Step(float pressure) => Math.Max(MinStep, _brush.Spacing * _brush.DiameterAt(pressure));

    private Dab MakeDab(float x, float y, float pressure) =>
        new(x, y, Math.Max(0.5f, _brush.DiameterAt(pressure) * 0.5f), _brush.OpacityAt(pressure));
}
