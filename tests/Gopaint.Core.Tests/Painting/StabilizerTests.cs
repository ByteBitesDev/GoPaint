using Gopaint.Core.Painting;

namespace Gopaint.Core.Tests.Painting;

public class StabilizerTests
{
    private static List<StrokeSample> Feed(IStabilizer stab, IEnumerable<StrokeSample> samples, bool finish = true)
    {
        var output = new List<StrokeSample>();
        foreach (var s in samples) stab.Push(s, output);
        if (finish) stab.Finish(output);
        return output;
    }

    [Fact]
    public void PassThrough_ReturnsInput()
    {
        var input = new[] { new StrokeSample(1, 2, 0.5f), new StrokeSample(3, 4, 0.6f) };
        Assert.Equal(input, Feed(new PassThroughStabilizer(), input));
    }

    [Fact]
    public void Average_ReducesJitter_AndEndsAtPenUp()
    {
        // Zig-zag around y = 0.
        var input = Enumerable.Range(0, 40).Select(i => new StrokeSample(i * 2f, i % 2 == 0 ? 4f : -4f, 1f)).ToList();
        var output = Feed(new AverageStabilizer(6), input);

        float rawJitter = input.Skip(10).Max(s => MathF.Abs(s.Y));
        float smoothJitter = output.Skip(10).Take(25).Max(s => MathF.Abs(s.Y));
        Assert.True(smoothJitter < rawJitter / 2, $"smoothed {smoothJitter} vs raw {rawJitter}");
        Assert.Equal(input[^1], output[^1]);
    }

    [Fact]
    public void PulledString_HoldsUntilPenLeavesRadius_ThenTrailsByLength()
    {
        var stab = new PulledStringStabilizer(10f);
        var output = Feed(stab, new[] { new StrokeSample(0, 0, 1), new StrokeSample(5, 0, 1), new StrokeSample(30, 0, 1) }, finish: false);

        Assert.Equal(2, output.Count);            // start, then nothing for (5,0), then pulled
        Assert.Equal(20f, output[1].X, 3);        // trails the pen by exactly the string length
    }

    [Fact]
    public void Factory_PicksImplementation()
    {
        Assert.IsType<PassThroughStabilizer>(IStabilizer.Create(StabilizerKind.None, 5));
        Assert.IsType<AverageStabilizer>(IStabilizer.Create(StabilizerKind.Average, 5));
        Assert.IsType<PulledStringStabilizer>(IStabilizer.Create(StabilizerKind.PulledString, 5));
    }
}
