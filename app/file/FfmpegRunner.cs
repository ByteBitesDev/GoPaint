using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Gopaint.App.Files;

/// <summary>
/// MP4 export through an external ffmpeg: raw RGBA frames are piped into its stdin and encoded as H.264
/// (yuv420p, CRF 18, padded to even sizes, faststart). The file is written as <c>path.tmp</c> and moved into place;
/// on failure or cancellation it is deleted. Bundling ffmpeg is deferred: it comes from the configured path or PATH.
/// </summary>
public static class FfmpegRunner
{
    /// <summary>The ffmpeg to use: <paramref name="configured"/> if it exists, else the first <c>ffmpeg(.exe)</c> on PATH.</summary>
    public static string? Find(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        string exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim('"'), exe);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { /* malformed PATH entry */ }
        }
        return null;
    }

    /// <summary>Encodes <paramref name="frames"/> (straight RGBA, <paramref name="width"/> × <paramref name="height"/>, opaque) to <paramref name="path"/>.</summary>
    public static void Encode(string ffmpeg, IEnumerable<uint[]> frames, int width, int height, int fps, int frameCount,
        string path, IProgress<double>? progress, CancellationToken cancel)
    {
        string tmp = path + ".tmp";
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        foreach (var a in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-y",
                     "-f", "rawvideo", "-pix_fmt", "rgba", "-s", $"{width}x{height}", "-r", fps.ToString(), "-i", "-",
                     "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2",
                     "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "18", "-preset", "medium", "-movflags", "+faststart",
                     "-f", "mp4", tmp,
                 })
            psi.ArgumentList.Add(a);

        var errors = new Queue<string>();
        using var process = new Process { StartInfo = psi };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (errors)
            {
                errors.Enqueue(e.Data);
                while (errors.Count > 12) errors.Dequeue();
            }
        };
        process.OutputDataReceived += (_, _) => { };
        try
        {
            if (!process.Start()) throw new IOException("ffmpeg didn't start.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new IOException($"Couldn't run ffmpeg at '{ffmpeg}': {ex.Message}", ex);
        }
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        bool ok = false;
        try
        {
            using (cancel.Register(() => { try { process.Kill(entireProcessTree: true); } catch { /* already gone */ } }))
            {
                var stdin = process.StandardInput.BaseStream;
                int done = 0;
                try
                {
                    foreach (var frame in frames)
                    {
                        stdin.Write(MemoryMarshal.AsBytes(frame.AsSpan(0, width * height)));
                        progress?.Report((double)++done / frameCount);
                    }
                    stdin.Close();
                }
                catch (IOException) when (!cancel.IsCancellationRequested)
                {
                    // ffmpeg quit early (bad arguments, codec missing, disk full): its error output says why.
                }
                process.WaitForExit();
                cancel.ThrowIfCancellationRequested();
                if (process.ExitCode != 0)
                {
                    string why;
                    lock (errors) why = string.Join("\n", errors);
                    throw new IOException($"ffmpeg failed (exit code {process.ExitCode}).\n{why}".TrimEnd());
                }
            }
            File.Move(tmp, path, overwrite: true);
            ok = true;
        }
        finally
        {
            if (!ok)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                try { File.Delete(tmp); } catch { /* best effort */ }
            }
        }
    }
}
