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
    /// <summary>Animated PNG, looping forever: full colour + alpha, lossless (native encoder).</summary>
    Apng,
    /// <summary>VP9 WebM through ffmpeg; keeps transparency.</summary>
    WebM,
    /// <summary>ProRes 4444 QuickTime (.mov) through ffmpeg, for editing / compositing; keeps transparency.</summary>
    ProRes,
    /// <summary>Animated WebP through ffmpeg, looping forever; keeps transparency.</summary>
    WebP,
    /// <summary>Every frame (or every distinct drawing) laid out in a grid in one PNG, with an optional JSON sidecar (<see cref="Gopaint.Core.Export.SpriteSheet"/>).</summary>
    SpriteSheet,
}

/// <summary>
/// How <see cref="ExportFormat.SpriteSheet"/> lays out its cells. <see cref="Columns"/> 0 = a near-square grid;
/// <see cref="Padding"/> pixels go between cells and around the edge. <see cref="SkipHolds"/>: one cell per distinct
/// picture (holds and repeated cycles share it) instead of one per frame. <see cref="Trim"/> crops every cell to the
/// union of the frames' non-transparent pixels (only with a transparent background). <see cref="WriteJson"/> writes
/// <c>name.json</c> next to the image.
/// </summary>
public sealed record SpriteSheetOptions(int Columns = 0, int Padding = 0, bool SkipHolds = true, bool Trim = false, bool WriteJson = true)
{
    public const int MaxColumns = 1024, MaxPadding = 256;
}

/// <summary>How a GIF maps colours its palette lacks (only when the palette isn't exact).</summary>
public enum GifDither
{
    /// <summary>Nearest palette colour: flat bands on gradients.</summary>
    None,
    /// <summary>Ordered (8×8 Bayer) pattern: stable from frame to frame, so it doesn't crawl and small changes stay small.</summary>
    Pattern,
    /// <summary>Floyd–Steinberg error diffusion: smoothest stills, but the noise shifts wherever a frame changes.</summary>
    Diffusion,
}

/// <summary>Video quality (ffmpeg formats): mapped to each codec's quality scale by the App.</summary>
public enum VideoQuality { Best, High, Medium, Small }

/// <summary>Encoder effort (ffmpeg formats): slower makes smaller files at the same quality.</summary>
public enum EncodeSpeed { Fast, Medium, Slow }

public static class ExportFormats
{
    /// <summary>Encoded by an external ffmpeg (the App's job), not by <see cref="Exporter"/>.</summary>
    public static bool UsesFfmpeg(this ExportFormat f) => f is ExportFormat.Mp4 or ExportFormat.WebM or ExportFormat.ProRes or ExportFormat.WebP;

    /// <summary>Can store transparency.</summary>
    public static bool SupportsTransparency(this ExportFormat f) => f != ExportFormat.Mp4;

    /// <summary>Can carry the soundtrack.</summary>
    public static bool HasAudio(this ExportFormat f) => f is ExportFormat.Mp4 or ExportFormat.WebM or ExportFormat.ProRes;

    /// <summary>Has a quality setting (<see cref="ExportOptions.Quality"/>, <see cref="ExportOptions.Speed"/>).</summary>
    public static bool HasQuality(this ExportFormat f) => f is ExportFormat.Mp4 or ExportFormat.WebM or ExportFormat.WebP;

    public static string Extension(this ExportFormat f) => f switch
    {
        ExportFormat.Gif => ".gif",
        ExportFormat.Mp4 => ".mp4",
        ExportFormat.WebM => ".webm",
        ExportFormat.ProRes => ".mov",
        ExportFormat.WebP => ".webp",
        _ => ".png", // PNG, PNG sequence, APNG, sprite sheet
    };
}

/// <summary>
/// What to export. Frames are 0-based and inclusive. <see cref="Scale"/> is a factor of the canvas size (box-averaged
/// below 1, whole-pixel blocks above 1). With <see cref="Transparent"/> off — always for MP4 — the picture is flattened
/// onto <see cref="Background"/> (straight RGB; its alpha is ignored). <see cref="Dither"/> is for GIF;
/// <see cref="Quality"/> and <see cref="Speed"/> for the ffmpeg formats; <see cref="Sheet"/> for the sprite sheet.
/// </summary>
public sealed record ExportOptions(
    ExportFormat Format,
    int FirstFrame,
    int LastFrame,
    float Scale = 1f,
    bool Transparent = false,
    uint Background = 0xFFFFFFFFu,
    GifDither Dither = GifDither.None,
    VideoQuality Quality = VideoQuality.High,
    EncodeSpeed Speed = EncodeSpeed.Medium,
    SpriteSheetOptions? Sheet = null)
{
    /// <summary>The sprite sheet layout (defaults when <see cref="Sheet"/> is null).</summary>
    public SpriteSheetOptions SheetOrDefault => Sheet ?? new SpriteSheetOptions();

    /// <summary>The scales the UI offers.</summary>
    public static readonly float[] ScalePresets = { 0.25f, 0.5f, 1f, 2f, 4f };

    public bool KeepsTransparency => Transparent && Format.SupportsTransparency();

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
        var sheet = Sheet is null ? null : Sheet with
        {
            Columns = Math.Clamp(Sheet.Columns, 0, SpriteSheetOptions.MaxColumns),
            Padding = Math.Clamp(Sheet.Padding, 0, SpriteSheetOptions.MaxPadding),
        };
        return this with { FirstFrame = first, LastFrame = last, Scale = scale, Sheet = sheet };
    }
}
