using Gopaint.Core.Imaging;

namespace Gopaint.Core.Painting;

/// <summary>One raw pointer sample in document pixel space.</summary>
/// <param name="Pressure">0..1 (mice report 1 while a button is held).</param>
/// <param name="TiltX">-1..1, as reported by the tablet (unused by the round brush, kept for future tips).</param>
/// <param name="TimeMs">Monotonic timestamp in milliseconds.</param>
public readonly record struct StrokeSample(float X, float Y, float Pressure, float TiltX = 0f, float TiltY = 0f, double TimeMs = 0);

/// <summary>A single brush stamp: centre, radius in pixels and opacity 0..1.</summary>
public readonly record struct Dab(float X, float Y, float Radius, float Opacity);

/// <summary>Whether a stroke adds colour or removes alpha.</summary>
public enum StrokeMode
{
    Paint,
    Erase,
}

public enum StabilizerKind
{
    None,
    /// <summary>Moving weighted average of recent samples; strength = window size.</summary>
    Average,
    /// <summary>"Lazy brush": the brush trails the pen on a string; strength = string length in screen-independent px.</summary>
    PulledString,
}

/// <summary>Parameters of the round stamp brush. Immutable; tools swap whole instances.</summary>
public sealed record BrushSettings
{
    /// <summary>Diameter in document pixels at full pressure.</summary>
    public float Diameter { get; init; } = 12f;
    /// <summary>0 = fully soft falloff, 1 = hard edge (still antialiased).</summary>
    public float Hardness { get; init; } = 0.9f;
    public float Opacity { get; init; } = 1f;
    /// <summary>Distance between dabs as a fraction of the current diameter.</summary>
    public float Spacing { get; init; } = 0.1f;
    public bool PressureSize { get; init; } = true;
    /// <summary>Diameter fraction at zero pressure when <see cref="PressureSize"/> is on.</summary>
    public float MinSizeFraction { get; init; } = 0.15f;
    public bool PressureOpacity { get; init; }
    /// <summary>Opacity fraction at zero pressure when <see cref="PressureOpacity"/> is on.</summary>
    public float MinOpacityFraction { get; init; } = 0.2f;
    /// <summary>Pressure response: output = pressure^gamma (1 = linear, &gt;1 = softer, &lt;1 = firmer).</summary>
    public float PressureGamma { get; init; } = 1f;
    /// <summary>Straight-alpha colour; its alpha is ignored (use <see cref="Opacity"/>).</summary>
    public uint Color { get; init; } = Rgba.Pack(24, 24, 32, 255);
    public StabilizerKind Stabilizer { get; init; } = StabilizerKind.None;
    public float StabilizerStrength { get; init; } = 8f;

    public float CurvedPressure(float pressure) =>
        PressureGamma == 1f ? Math.Clamp(pressure, 0f, 1f) : MathF.Pow(Math.Clamp(pressure, 0f, 1f), PressureGamma);

    public float DiameterAt(float pressure) =>
        PressureSize ? Diameter * Lerp(MinSizeFraction, 1f, CurvedPressure(pressure)) : Diameter;

    public float OpacityAt(float pressure) =>
        PressureOpacity ? Opacity * Lerp(MinOpacityFraction, 1f, CurvedPressure(pressure)) : Opacity;

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
