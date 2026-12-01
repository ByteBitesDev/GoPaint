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
    /// <summary>
    /// The ffmpeg to use: <paramref name="configured"/> if it exists, else the first <c>ffmpeg(.exe)</c> on PATH. On
    /// Windows the PATH is also re-read from the registry (user + machine) and winget's install folders are searched,
    /// so ffmpeg installed while the app (or the shell / editor that started it) was running is found without a restart.
    /// </summary>
    public static string? Find(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        string exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var paths = new List<string?> { Environment.GetEnvironmentVariable("PATH") };
        if (OperatingSystem.IsWindows())
        {
            paths.Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User));
            paths.Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
        }
        foreach (var path in paths)
            foreach (var dir in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                if (InDir(Environment.ExpandEnvironmentVariables(dir.Trim('"')), exe) is { } found) return found;
        return OperatingSystem.IsWindows() ? FindWingetInstall(exe) : null;
    }

    private static string? InDir(string dir, string exe)
    {
        try
        {
            string candidate = Path.Combine(dir, exe);
            return File.Exists(candidate) ? candidate : null;
        }
        catch (ArgumentException) { return null; } // malformed PATH entry
    }

    /// <summary>winget's shim folder, then its package folders (e.g. Gyan.FFmpeg_…\ffmpeg-7.1-full_build\bin).</summary>
    private static string? FindWingetInstall(string exe)
    {
        string winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet");
        if (InDir(Path.Combine(winget, "Links"), exe) is { } link) return link;
        try
        {
            string packages = Path.Combine(winget, "Packages");
            if (!Directory.Exists(packages)) return null;
            foreach (var package in Directory.EnumerateDirectories(packages, "*FFmpeg*"))
                foreach (var build in Directory.EnumerateDirectories(package))
                    if (InDir(Path.Combine(build, "bin"), exe) is { } found) return found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not readable: not found */ }
        return null;
    }

    /// <summary>
    /// Encodes <paramref name="frames"/> (straight RGBA, <paramref name="width"/> × <paramref name="height"/>, opaque) to
    /// <paramref name="path"/>; <paramref name="audioWav"/>, if given, is the soundtrack (AAC, as long as the frames).
    /// </summary>
    public static void Encode(string ffmpeg, IEnumerable<uint[]> frames, int width, int height, int fps, int frameCount,
        string path, IProgress<double>? progress, CancellationToken cancel, string? audioWav = null)
    {
        string tmp = path + ".tmp";
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "rawvideo", "-pix_fmt", "rgba", "-s", $"{width}x{height}", "-r", fps.ToString(), "-i", "-",
        };
        if (audioWav is not null) args.AddRange(new[] { "-i", audioWav, "-map", "0:v", "-map", "1:a", "-c:a", "aac", "-b:a", "192k", "-shortest" });
        args.AddRange(new[]
        {
            "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "18", "-preset", "medium", "-movflags", "+faststart",
            "-f", "mp4", tmp,
        });
        foreach (var a in args) psi.ArgumentList.Add(a);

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
