using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using Gopaint.App.Media;
using Gopaint.Core.IO;

namespace Gopaint.App.Files;

/// <summary>
/// Files dropped onto the window from the OS (the root window's <c>files_dropped</c>; Godot's GUI drag-and-drop
/// never sees them):
/// <list type="bullet">
/// <item>a <c>.gopaint</c> opens (after the unsaved-changes guard) and the rest of the drop is ignored;</item>
/// <item>images become one layer each, in drop order (the last one ends up active);</item>
/// <item>sounds are imported one after another;</item>
/// <item>a video or GIF opens the import options (or the ffmpeg setup) — one per drop, since it needs that dialog.</item>
/// </list>
/// Godot doesn't say where files were dropped, so the OS cursor is read right after: over the timeline's cells
/// everything starts at that frame, anywhere else at the current frame.
/// </summary>
public partial class DropController : Node
{
    private AppState _app = null!;
    private FileController _files = null!;
    private MediaController _media = null!;
    /// <summary>The timeline frame under a viewport position, or null (set by Main).</summary>
    private Func<Vector2, int?> _frameAt = _ => null;

    /// <summary>A short report of the last drop ("Dropped 2 images, 1 sound"), cleared after a few seconds.</summary>
    public string? Message { get; private set; }
    public event Action? Changed;

    public void Init(FileController files, MediaController media, Func<Vector2, int?> frameAt)
    {
        _app = AppState.Instance;
        (_files, _media, _frameAt) = (files, media, frameAt);
    }

    /// <summary>Where the OS cursor is now, in the window's viewport coordinates.</summary>
    public Vector2 CursorInViewport()
    {
        var window = GetWindow();
        Vector2 inWindow = DisplayServer.MouseGetPosition() - window.Position;
        return GetViewport().GetFinalTransform().AffineInverse() * inWindow;
    }

    /// <summary>Handler for the root window's <see cref="Window.FilesDropped"/>.</summary>
    public void OnFilesDropped(string[] paths) => _ = HandleAsync(paths, CursorInViewport());

    /// <summary>Imports <paramref name="paths"/> as if dropped at <paramref name="at"/> (viewport coordinates). Returns what was done.</summary>
    public async Task<string> HandleAsync(IReadOnlyList<string> paths, Vector2 at)
    {
        GetWindow().GrabFocus(); // the drop came from another app: keys should come back here
        if (_app.Document is null || paths.Count == 0) return Report("");
        if (_app.IsStroking || _files.IsBusy || _media.IsBusy) return Report("Busy: drop the files again in a moment");

        var project = paths.FirstOrDefault(p => p.EndsWith(GopaintFile.Extension, StringComparison.OrdinalIgnoreCase));
        if (project is not null)
        {
            _files.OpenRecent(project);
            return Report(paths.Count > 1 ? $"Opening {Path.GetFileName(project)} (other files ignored)" : $"Opening {Path.GetFileName(project)}");
        }

        _app.StopPlayback();
        int? dropFrame = _frameAt(at);
        int frame = dropFrame ?? _app.CurrentFrame;
        var images = new List<string>();
        var sounds = new List<string>();
        var videos = new List<string>();
        var unknown = new List<string>();
        foreach (var p in paths)
        {
            string ext = Path.GetExtension(p).ToLowerInvariant();
            if (Directory.Exists(p)) unknown.Add(p);
            else if (FileController.ImageExtensions.Contains(ext)) images.Add(p);
            else if (FfmpegTools.AudioExtensions.Contains(ext)) sounds.Add(p);
            else if (FfmpegTools.VideoExtensions.Contains(ext)) videos.Add(p);
            else unknown.Add(p);
        }

        int layers = images.Count(p => _files.ImportImageAt(p, frame));
        int imported = 0;
        foreach (var p in sounds)
            if (await _media.ImportAudioAsync(p, frame)) imported++;
        bool video = videos.Count > 0 && await _media.PrepareVideoAsync(videos[0], frame);

        var parts = new List<string>();
        if (layers > 0) parts.Add(layers == 1 ? "1 image as a layer" : $"{layers} images as layers");
        if (imported > 0) parts.Add(imported == 1 ? "1 sound" : $"{imported} sounds");
        string text = parts.Count > 0 ? $"Dropped {string.Join(", ", parts)} at frame {frame + 1}" : "";
        if (videos.Count > 1) text = Join(text, $"one video at a time: {string.Join(", ", videos.Skip(1).Select(Path.GetFileName))} skipped");
        if (unknown.Count > 0) text = Join(text, $"can't import {string.Join(", ", unknown.Select(u => $"“{Path.GetFileName(u.TrimEnd('/', '\\'))}”"))}");
        GD.Print($"drop: {paths.Count} file(s) at frame {frame + 1}{(dropFrame is null ? " (current)" : " (timeline)")}: " +
                 $"{layers} layer(s), {imported} sound(s), video {(videos.Count == 0 ? "none" : video ? "options shown" : "not ready")}, {unknown.Count} unsupported");
        return Report(text);
    }

    private static string Join(string a, string b) => a.Length == 0 ? char.ToUpperInvariant(b[0]) + b[1..] : $"{a} · {b}";

    private string Report(string text)
    {
        Message = text.Length == 0 ? null : text;
        Changed?.Invoke();
        if (Message is { } shown)
            GetTree().CreateTimer(5).Timeout += () => { if (Message == shown) { Message = null; Changed?.Invoke(); } };
        return text;
    }
}
