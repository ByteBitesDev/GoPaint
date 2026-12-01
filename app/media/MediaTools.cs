using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Gopaint.Core.Media;

namespace Gopaint.App.Media;

/// <summary>Decodes embedded video frames (JPEG, or PNG) with Godot's image loaders; safe on worker threads.</summary>
public sealed class GodotImageDecoder : IFrameDecoder
{
    public (uint[] Pixels, int Width, int Height)? Decode(byte[] data)
    {
        var image = new Image();
        bool png = data.Length > 4 && data[0] == 0x89 && data[1] == (byte)'P';
        if ((png ? image.LoadPngFromBuffer(data) : image.LoadJpgFromBuffer(data)) != Error.Ok) return null;
        image.Convert(Image.Format.Rgba8);
        var bytes = image.GetData();
        int w = image.GetWidth(), h = image.GetHeight();
        var pixels = new uint[w * h];
        Buffer.BlockCopy(bytes, 0, pixels, 0, Math.Min(bytes.Length, pixels.Length * 4));
        return (pixels, w, h);
    }
}

/// <summary>What ffmpeg reports about a media file.</summary>
public sealed record MediaInfo(int Width, int Height, double Fps, double DurationSeconds, bool HasVideo, bool HasAudio);

/// <summary>Import-side ffmpeg calls: probing, extracting frames as JPEG files, audio as WAV, and decoding audio to PCM.</summary>
public static class FfmpegTools
{
    public static readonly string[] VideoExtensions = { ".mp4", ".mov", ".webm", ".mkv", ".avi", ".m4v", ".mpg", ".mpeg", ".wmv", ".gif" };
    public static readonly string[] AudioExtensions = { ".wav", ".ogg", ".mp3", ".m4a", ".aac", ".flac", ".opus", ".wma" };

    /// <summary>Size, frame rate, duration and streams, parsed from <c>ffmpeg -i</c>'s report.</summary>
    public static MediaInfo Probe(string ffmpeg, string path)
    {
        var (_, err, _) = Run(ffmpeg, new[] { "-hide_banner", "-i", path }, null, CancellationToken.None, allowFailure: true);
        var duration = Regex.Match(err, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
        double seconds = duration.Success
            ? int.Parse(duration.Groups[1].Value) * 3600 + int.Parse(duration.Groups[2].Value) * 60 + double.Parse(duration.Groups[3].Value, CultureInfo.InvariantCulture)
            : 0;
        var video = Regex.Match(err, @"Stream #[^\n]*Video:[^\n]*?(\d{2,5})x(\d{2,5})[^\n]*");
        int w = 0, h = 0;
        double fps = 0;
        if (video.Success)
        {
            w = int.Parse(video.Groups[1].Value);
            h = int.Parse(video.Groups[2].Value);
            var f = Regex.Match(video.Value, @"([\d.]+)\s*(?:fps|tbr)");
            if (f.Success) fps = double.Parse(f.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        bool audio = Regex.IsMatch(err, @"Stream #[^\n]*Audio:");
        if (!video.Success && !audio) throw new IOException($"ffmpeg can't read '{Path.GetFileName(path)}'.\n{Tail(err)}");
        return new MediaInfo(w, h, fps, seconds, video.Success, audio);
    }

    /// <summary>
    /// Frames resampled to <paramref name="fps"/> and scaled to <paramref name="width"/> × <paramref name="height"/>, as
    /// JPEG bytes. <paramref name="start"/> / <paramref name="duration"/> trim the source (seconds).
    /// </summary>
    public static List<byte[]> ExtractFrames(string ffmpeg, string path, double fps, int width, int height, double start, double? duration,
        int expectedFrames, IProgress<double>? progress, CancellationToken cancel)
    {
        string dir = Path.Combine(Path.GetTempPath(), "gopaint-frames-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
            if (start > 0) args.AddRange(new[] { "-ss", start.ToString("0.###", CultureInfo.InvariantCulture) });
            args.AddRange(new[] { "-i", path });
            if (duration is { } d) args.AddRange(new[] { "-t", d.ToString("0.###", CultureInfo.InvariantCulture) });
            args.AddRange(new[]
            {
                "-an", "-vf", $"fps={fps.ToString("0.#####", CultureInfo.InvariantCulture)},scale={width}:{height}:flags=bicubic",
                "-q:v", "3", Path.Combine(dir, "%06d.jpg"),
            });
            using var watch = new System.Threading.Timer(_ =>
            {
                try { progress?.Report(Math.Min(0.99, (double)Directory.GetFiles(dir).Length / Math.Max(1, expectedFrames))); }
                catch { /* directory busy */ }
            }, null, 200, 200);
            Run(ffmpeg, args, null, cancel);
            return Directory.GetFiles(dir, "*.jpg").OrderBy(f => f, StringComparer.Ordinal).Select(File.ReadAllBytes).ToList();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    /// <summary>The audio track as a 48 kHz stereo 16-bit WAV (with a correct header).</summary>
    public static byte[] ExtractWav(string ffmpeg, string path, double start, double? duration, CancellationToken cancel)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error" };
        if (start > 0) args.AddRange(new[] { "-ss", start.ToString("0.###", CultureInfo.InvariantCulture) });
        args.AddRange(new[] { "-i", path });
        if (duration is { } d) args.AddRange(new[] { "-t", d.ToString("0.###", CultureInfo.InvariantCulture) });
        args.AddRange(new[] { "-vn", "-ac", "2", "-ar", "48000", "-c:a", "pcm_s16le", "-f", "wav", "-" });
        var (wav, _, _) = Run(ffmpeg, args, null, cancel);
        return WavWriter.Write(WavReader.Read(wav)); // piped WAV headers carry no sizes: rewrite them
    }

    /// <summary>Decodes any audio file (bytes) to PCM through ffmpeg (48 kHz stereo float).</summary>
    public static Pcm DecodePcm(string ffmpeg, byte[] data, CancellationToken cancel)
    {
        var (raw, _, _) = Run(ffmpeg, new[] { "-hide_banner", "-loglevel", "error", "-i", "-", "-ac", "2", "-ar", "48000", "-f", "f32le", "-" }, data, cancel);
        var samples = new float[raw.Length / 4];
        Buffer.BlockCopy(raw, 0, samples, 0, samples.Length * 4);
        return new Pcm(samples, 48000, 2);
    }

    private static string Tail(string text) => string.Join("\n", text.Split('\n').TakeLast(8)).Trim();

    /// <summary>Runs ffmpeg; returns stdout bytes, stderr text and the exit code. Throws with stderr on failure.</summary>
    private static (byte[] Stdout, string Stderr, int Exit) Run(string exe, IEnumerable<string> args, byte[]? stdin, CancellationToken cancel,
        bool allowFailure = false)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = new Process { StartInfo = psi };
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception ex) { throw new IOException($"Couldn't run ffmpeg at '{exe}': {ex.Message}", ex); }
        using var reg = cancel.Register(() => { try { process.Kill(entireProcessTree: true); } catch { /* gone */ } });
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        try
        {
            if (stdin is not null) process.StandardInput.BaseStream.Write(stdin);
            process.StandardInput.Close();
        }
        catch (IOException) { /* ffmpeg stopped reading: its error output says why */ }
        Task.WaitAll(copy, stderr);
        process.WaitForExit();
        cancel.ThrowIfCancellationRequested();
        if (process.ExitCode != 0 && !allowFailure)
            throw new IOException($"ffmpeg failed (exit code {process.ExitCode}).\n{Tail(stderr.Result)}".TrimEnd());
        return (stdout.ToArray(), stderr.Result, process.ExitCode);
    }
}

/// <summary>A numbered image sequence (<c>shot_0001.png</c>, <c>shot_0002.png</c>, …) found from one of its files.</summary>
public static class ImageSequence
{
    public static readonly string[] Extensions = { ".png", ".jpg", ".jpeg", ".webp" };

    /// <summary>All files of the sequence <paramref name="anyFile"/> belongs to, in number order (just it, if it has no number).</summary>
    public static List<string> Find(string anyFile)
    {
        string dir = Path.GetDirectoryName(anyFile) ?? ".";
        string ext = Path.GetExtension(anyFile);
        var m = Regex.Match(Path.GetFileNameWithoutExtension(anyFile), @"^(.*?)(\d+)$");
        if (!m.Success) return new List<string> { anyFile };
        string prefix = m.Groups[1].Value;
        var pattern = new Regex("^" + Regex.Escape(prefix) + @"(\d+)" + Regex.Escape(ext) + "$", RegexOptions.IgnoreCase);
        return Directory.GetFiles(dir)
            .Select(f => (File: f, Match: pattern.Match(Path.GetFileName(f))))
            .Where(x => x.Match.Success)
            .OrderBy(x => long.Parse(x.Match.Groups[1].Value))
            .Select(x => x.File)
            .ToList();
    }

    /// <summary>Loads, scales to <paramref name="width"/> × <paramref name="height"/> and JPEG-encodes every file (in parallel).</summary>
    public static List<byte[]> Encode(IReadOnlyList<string> files, int width, int height, IProgress<double>? progress, CancellationToken cancel)
    {
        var result = new byte[files.Count][];
        int done = 0;
        Parallel.For(0, files.Count, new ParallelOptions { CancellationToken = cancel }, i =>
        {
            var image = Image.LoadFromFile(files[i]) ?? throw new IOException($"Can't read '{Path.GetFileName(files[i])}'.");
            image.Convert(Image.Format.Rgba8);
            if (image.GetWidth() != width || image.GetHeight() != height) image.Resize(width, height, Image.Interpolation.Cubic);
            result[i] = image.SaveJpgToBuffer(0.9f);
            progress?.Report((double)Interlocked.Increment(ref done) / files.Count);
        });
        return result.ToList();
    }
}
