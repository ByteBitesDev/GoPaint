using Gopaint.Core.Model;

namespace Gopaint.Core.Export;

/// <summary>
/// Writes the native export formats (PNG sequence, single PNG, GIF, APNG, sprite sheet) from a document no one else edits meanwhile —
/// normally a <see cref="IO.DocumentSnapshot.ToDocument"/> copy rendered on a worker thread. Files are written as
/// <c>.tmp</c> and moved into place; on failure or cancellation everything this export wrote is deleted.
/// The ffmpeg formats (<see cref="ExportFormats.UsesFfmpeg"/>) are the App's job: it pipes <see cref="RenderFrames"/> into ffmpeg.
/// </summary>
public static class Exporter
{
    /// <summary>
    /// Exports <paramref name="options"/> to <paramref name="path"/> (for a sequence, the base name: <c>shot.png</c>
    /// → <c>shot_0001.png</c>, …). Progress goes from 0 to 1. Returns the files written.
    /// </summary>
    public static List<string> Export(Document doc, ExportOptions options, string path, IProgress<double>? progress = null,
        CancellationToken cancel = default)
    {
        options = options.ClampedTo(doc.FrameCount);
        var written = new List<string>();
        try
        {
            switch (options.Format)
            {
                case ExportFormat.Png:
                {
                    var renderer = new FrameRenderer(doc, options);
                    var pixels = renderer.Render(options.FirstFrame, out _);
                    cancel.ThrowIfCancellationRequested();
                    written.Add(path);
                    PngWriter.WriteFile(path, pixels, renderer.Width, renderer.Height);
                    progress?.Report(1);
                    break;
                }
                case ExportFormat.PngSequence:
                    ExportSequence(doc, options, path, written, progress, cancel);
                    break;
                case ExportFormat.Gif:
                    ExportGif(doc, options, path, written, progress, cancel);
                    break;
                case ExportFormat.Apng:
                    ExportApng(doc, options, path, written, progress, cancel);
                    break;
                case ExportFormat.SpriteSheet:
                    SpriteSheet.Export(doc, options, path, written, progress, cancel);
                    break;
                default:
                    throw new NotSupportedException($"{options.Format} is exported by the app (ffmpeg).");
            }
            return written;
        }
        catch
        {
            foreach (var f in written)
            {
                try { File.Delete(f); } catch { /* best effort */ }
                try { File.Delete(f + ".tmp"); } catch { /* best effort */ }
            }
            throw;
        }
    }

    /// <summary><c>dir/shot.png</c>, 12 → <c>dir/shot_0012.png</c> (frame numbers as the user sees them, from 1).</summary>
    public static string SequencePath(string path, int number)
    {
        string dir = Path.GetDirectoryName(path) ?? "";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        if (ext.Length == 0) ext = ".png";
        return Path.Combine(dir, $"{name}_{number:D4}{ext}");
    }

    /// <summary>
    /// Every frame of the range in order, straight RGBA at the output size (<paramref name="width"/> ×
    /// <paramref name="height"/>); a hold yields the same array again.
    /// </summary>
    public static IEnumerable<uint[]> RenderFrames(Document doc, ExportOptions options, out int width, out int height,
        CancellationToken cancel = default)
    {
        options = options.ClampedTo(doc.FrameCount);
        var renderer = new FrameRenderer(doc, options);
        width = renderer.Width;
        height = renderer.Height;
        return Frames(renderer, options, cancel);

        static IEnumerable<uint[]> Frames(FrameRenderer renderer, ExportOptions options, CancellationToken cancel)
        {
            for (int f = options.FirstFrame; f <= options.LastFrame; f++)
            {
                cancel.ThrowIfCancellationRequested();
                yield return renderer.Render(f, out _);
            }
        }
    }

    private static void ExportSequence(Document doc, ExportOptions options, string path, List<string> written,
        IProgress<double>? progress, CancellationToken cancel)
    {
        var renderer = new FrameRenderer(doc, options);
        int total = options.FrameCount, done = 0;
        // Render in order (holds need it), encode in parallel with a bounded number in flight.
        var pending = new Queue<Task>();
        int maxInFlight = Math.Max(1, Environment.ProcessorCount / 2);
        Task? previous = null;
        string? previousFile = null;
        for (int f = options.FirstFrame; f <= options.LastFrame; f++)
        {
            cancel.ThrowIfCancellationRequested();
            var pixels = renderer.Render(f, out bool hold);
            string file = SequencePath(path, f + 1);
            lock (written) written.Add(file);
            Task task;
            if (hold && previous is not null && previousFile is not null)
            {
                // Same picture as the frame before: copy its file once it exists.
                var (src, before) = (previousFile, previous);
                task = before.ContinueWith(t =>
                {
                    t.GetAwaiter().GetResult();
                    File.Copy(src, file + ".tmp", overwrite: true);
                    File.Move(file + ".tmp", file, overwrite: true);
                }, cancel, TaskContinuationOptions.None, TaskScheduler.Default);
            }
            else
            {
                int w = renderer.Width, h = renderer.Height;
                task = Task.Run(() => PngWriter.WriteFile(file, pixels, w, h), cancel);
            }
            task = task.ContinueWith(t =>
            {
                t.GetAwaiter().GetResult();
                progress?.Report((double)Interlocked.Increment(ref done) / total);
            }, TaskScheduler.Default);
            pending.Enqueue(task);
            previous = task;
            previousFile = file;
            while (pending.Count >= maxInFlight) pending.Dequeue().GetAwaiter().GetResult();
        }
        while (pending.Count > 0) pending.Dequeue().GetAwaiter().GetResult();
    }

    private static void ExportGif(Document doc, ExportOptions options, string path, List<string> written,
        IProgress<double>? progress, CancellationToken cancel)
    {
        bool transparent = options.KeepsTransparency;
        int total = options.FrameCount;

        // Pass 1: the palette, from every distinct picture.
        var palette = new GifPaletteBuilder();
        var renderer = new FrameRenderer(doc, options);
        for (int f = options.FirstFrame; f <= options.LastFrame; f++)
        {
            cancel.ThrowIfCancellationRequested();
            var pixels = renderer.Render(f, out bool hold);
            if (!hold) palette.Add(pixels, transparent);
            progress?.Report(0.5 * (f - options.FirstFrame + 1) / total);
        }

        // Pass 2: encode, merging holds into the delay of the drawing before them.
        string tmp = path + ".tmp";
        written.Add(path);
        using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        {
            renderer = new FrameRenderer(doc, options);
            var colours = palette.Build();
            var gif = new GifWriter(file, renderer.Width, renderer.Height, colours, transparent,
                palette.IsExact ? GifDither.None : options.Dither);
            int Centiseconds(int relativeFrame) => (int)Math.Round(relativeFrame * 100.0 / doc.Fps);
            foreach (var (pixels, start, frames) in Drawings(renderer, options, p => progress?.Report(0.5 + 0.5 * p), cancel))
                gif.AddFrame(pixels, Centiseconds(start + frames) - Centiseconds(start));
            gif.Finish();
        }
        File.Move(tmp, path, overwrite: true);
    }

    private static void ExportApng(Document doc, ExportOptions options, string path, List<string> written,
        IProgress<double>? progress, CancellationToken cancel)
    {
        string tmp = path + ".tmp";
        written.Add(path);
        using (var file = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16))
        {
            var renderer = new FrameRenderer(doc, options);
            var apng = new ApngWriter(file, renderer.Width, renderer.Height, options.KeepsTransparency, doc.Fps);
            foreach (var (pixels, _, frames) in Drawings(renderer, options, p => progress?.Report(p), cancel))
                apng.AddFrame(pixels, frames);
            apng.Finish();
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// The range as distinct pictures: each with the (relative) frame it starts at and how many frames it lasts, holds
    /// merged into the picture before them. A picture is yielded once the next one (or the end) is known.
    /// </summary>
    private static IEnumerable<(uint[] Pixels, int Start, int Frames)> Drawings(FrameRenderer renderer, ExportOptions options,
        Action<double> progress, CancellationToken cancel)
    {
        int total = options.FrameCount;
        uint[]? shown = null;
        int since = 0;
        for (int i = 0; i < total; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var pixels = renderer.Render(options.FirstFrame + i, out bool hold);
            if (!hold || shown is null)
            {
                if (shown is not null) yield return (shown, since, i - since);
                shown = pixels;
                since = i;
            }
            progress((double)(i + 1) / total);
        }
        yield return (shown!, since, total - since);
    }
}
