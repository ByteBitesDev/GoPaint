namespace Gopaint.Core.Painting;

/// <summary>Smooths raw pointer samples before dab spacing. Stateful per stroke.</summary>
public interface IStabilizer
{
    void Reset();
    /// <summary>Feeds one raw sample; appends any stabilized samples to <paramref name="output"/>.</summary>
    void Push(StrokeSample sample, List<StrokeSample> output);
    /// <summary>Pen lifted; appends any trailing samples.</summary>
    void Finish(List<StrokeSample> output);

    static IStabilizer Create(StabilizerKind kind, float strength) => kind switch
    {
        StabilizerKind.Average => new AverageStabilizer(Math.Max(2, (int)MathF.Round(strength))),
        StabilizerKind.PulledString => new PulledStringStabilizer(Math.Max(0f, strength)),
        _ => new PassThroughStabilizer(),
    };
}

public sealed class PassThroughStabilizer : IStabilizer
{
    public void Reset() { }
    public void Push(StrokeSample sample, List<StrokeSample> output) => output.Add(sample);
    public void Finish(List<StrokeSample> output) { }
}

/// <summary>
/// Linearly weighted moving average of the last <c>window</c> positions (newest weighs most).
/// Pressure is taken from the newest sample so it stays responsive. On finish the stroke catches up to
/// the pen-up point so lines end where the pen did.
/// </summary>
public sealed class AverageStabilizer : IStabilizer
{
    private readonly StrokeSample[] _ring;
    private int _count, _head;
    private StrokeSample _last;

    public AverageStabilizer(int window) => _ring = new StrokeSample[window];

    public void Reset() { _count = 0; _head = 0; }

    public void Push(StrokeSample sample, List<StrokeSample> output)
    {
        _ring[_head] = sample;
        _head = (_head + 1) % _ring.Length;
        _count = Math.Min(_count + 1, _ring.Length);
        _last = sample;
        output.Add(Average(sample));
    }

    public void Finish(List<StrokeSample> output)
    {
        if (_count > 1) output.Add(_last);
    }

    private StrokeSample Average(StrokeSample newest)
    {
        float x = 0, y = 0, wsum = 0;
        for (int i = 0; i < _count; i++)
        {
            // i = 0 is the newest sample.
            var s = _ring[(_head - 1 - i + _ring.Length) % _ring.Length];
            float w = _count - i;
            x += s.X * w; y += s.Y * w; wsum += w;
        }
        return newest with { X = x / wsum, Y = y / wsum };
    }
}

/// <summary>
/// Lazy-brush stabilizer: the brush point stays still until the pen is more than <c>length</c> away,
/// then is dragged along the line towards the pen. Produces very smooth curves and corners.
/// </summary>
public sealed class PulledStringStabilizer : IStabilizer
{
    private readonly float _length;
    private bool _started;
    private float _x, _y;

    public PulledStringStabilizer(float length) => _length = length;

    public void Reset() => _started = false;

    public void Push(StrokeSample sample, List<StrokeSample> output)
    {
        if (!_started)
        {
            _started = true;
            _x = sample.X; _y = sample.Y;
            output.Add(sample);
            return;
        }
        float dx = sample.X - _x, dy = sample.Y - _y;
        float dist = MathF.Sqrt(dx * dx + dy * dy);
        if (dist <= _length) return;
        float move = (dist - _length) / dist;
        _x += dx * move; _y += dy * move;
        output.Add(sample with { X = _x, Y = _y });
    }

    public void Finish(List<StrokeSample> output) { }
}
