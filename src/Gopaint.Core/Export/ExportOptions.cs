namespace Gopaint.Core.Export;

public enum ExportFormat
{
    /// <summary>One PNG per frame: <c>name_0001.png</c>, <c>name_0002.png</c>, … (numbered from 1).</summary>
    PngSequence,
    /// <summary>One frame (<see cref="ExportOptions.FirstFrame"/>) as a single PNG.</summary>
    Png,
    /// <summary>Animated GIF, looping forever (native encoder).</summary>
    Gif,
    /// <summary>H.264 MP4 through an external ffmpeg (the App pipes <see cref="Exporter.RenderFrames"/> to it).</summary>
    Mp4,
}

/// <summary>
/// What to export. Frames are 0-based and inclusive. <see cref="Scale"/> is a factor of the canvas size (box-averaged
/// below 1, whole-pixel blocks above 1). With <see cref="Transparent"/> off — always for MP4 — the picture is flattened
/// onto <see cref="Background"/> (straight RGB; its alpha is ignored).
/// </summary>
public sealed record ExportOptions(
    ExportFormat Format,
    int FirstFrame,
    int LastFrame,
    float Scale = 1f,
    bool Transparent = false,
    uint Background = 0xFFFFFFFFu)
{
    /// <summary>The scales the UI offers.</summary>
    public static readonly float[] ScalePresets = { 0.25f, 0.5f, 1f, 2f, 4f };

    public bool KeepsTransparency => Transparent && Format != ExportFormat.Mp4;

    public int FrameCount => LastFrame - FirstFrame + 1;

    /// <summary>Output size for a <paramref name="width"/> × <paramref name="height"/> canvas (at least 1×1).</summary>
    public (int W, int H) OutputSize(int width, int height) =>
        (Math.Max(1, (int)Math.Round(width * (double)Scale)), Math.Max(1, (int)Math.Round(height * (double)Scale)));

    /// <summary>These options clamped to a document with <paramref name="frameCount"/> frames (one frame for <see cref="ExportFormat.Png"/>).</summary>
    public ExportOptions ClampedTo(int frameCount)
    {
        int first = Math.Clamp(FirstFrame, 0, frameCount - 1);
        int last = Format == ExportFormat.Png ? first : Math.Clamp(LastFrame, first, frameCount - 1);
        float scale = Scale > 0 && float.IsFinite(Scale) ? Math.Clamp(Scale, 0.01f, 8f) : 1f;
        return this with { FirstFrame = first, LastFrame = last, Scale = scale };
    }
}
