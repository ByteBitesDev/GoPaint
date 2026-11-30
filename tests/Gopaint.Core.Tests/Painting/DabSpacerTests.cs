using Gopaint.Core.Painting;

namespace Gopaint.Core.Tests.Painting;

public class DabSpacerTests
{
    private static readonly BrushSettings Fixed = new() { Diameter = 10f, Spacing = 0.25f, PressureSize = false };

    private static List<Dab> Run(BrushSettings brush, params StrokeSample[] samples)
    {
        var spacer = new DabSpacer(brush);
        var dabs = new List<Dab>();
        foreach (var s in samples) spacer.Add(s, dabs);
        return dabs;
    }

    [Fact]
    public void StraightLine_EmitsEvenlySpacedDabs()
    {
        var dabs = Run(Fixed, new(0, 0, 1), new(100, 0, 1));
        Assert.Equal(41, dabs.Count); // 0, 2.5, ..., 100
        for (int i = 1; i < dabs.Count; i++) Assert.Equal(2.5f, dabs[i].X - dabs[i - 1].X, 3);
        Assert.All(dabs, d => Assert.Equal(5f, d.Radius));
    }

    [Fact]
    public void Spacing_IsIndependentOfSampleChunking()
    {
        var oneSegment = Run(Fixed, new(0, 0, 1), new(100, 0, 1));
        var manySegments = Run(Fixed, new(0, 0, 1), new(13, 0, 1), new(14, 0, 1), new(57.3f, 0, 1), new(100, 0, 1));
        Assert.Equal(oneSegment.Select(d => d.X), manySegments.Select(d => d.X), new FloatComparer(1e-3f));
    }

    [Fact]
    public void RepeatedPoint_AddsNoDabs()
    {
        var dabs = Run(Fixed, new(5, 5, 1), new(5, 5, 1), new(5, 5, 1));
        Assert.Single(dabs);
    }

    [Fact]
    public void PressureSize_InterpolatesRadiusAlongSegment()
    {
        var brush = Fixed with { PressureSize = true, MinSizeFraction = 0f };
        var dabs = Run(brush, new(0, 0, 0.2f), new(100, 0, 1f));
        Assert.True(dabs[0].Radius < dabs[^1].Radius);
        Assert.Equal(1f, dabs[0].Radius, 3);   // 10 × 0.2 / 2
        // Spacing shrinks with size, so the thin start packs dabs tighter than the thick end.
        Assert.True(dabs[1].X - dabs[0].X < dabs[^1].X - dabs[^2].X);
    }

    private sealed class FloatComparer(float eps) : IEqualityComparer<float>
    {
        public bool Equals(float a, float b) => MathF.Abs(a - b) <= eps;
        public int GetHashCode(float f) => 0;
    }
}
