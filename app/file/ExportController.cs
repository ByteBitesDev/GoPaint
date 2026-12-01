using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Gopaint.Core.Export;
using Gopaint.Core.IO;
using Gopaint.Core.Media;

namespace Gopaint.App.Files;

/// <summary>
/// File → Export animation / Export image. The export dialog picks the options, a native save dialog the path;
/// then the document is captured (<see cref="DocumentSnapshot"/>, main thread, O(tiles)) and rendered from that
/// frozen copy on a worker thread, so painting goes on meanwhile. PNG and GIF are written by Core's
/// <see cref="Exporter"/>; MP4 pipes the rendered frames into ffmpeg (<see cref="FfmpegRunner"/>). A progress window
/// offers Cancel; whatever a failed or cancelled export wrote is deleted. One export at a time.
/// </summary>
public partial class ExportController : Node
{
    private AppState _app = null!;
    private ExportDialog _dialog = null!;
    private FileDialog _saveDialog = null!, _locateDialog = null!;
    private AcceptDialog _progressWindow = null!, _error = null!;
    private ProgressBar _progressBar = null!;
    private Label _progressLabel = null!;
    private CancellationTokenSource? _cancel;
    private ExportOptions? _pending;

    public bool IsBusy { get; private set; }
    /// <summary>"Exporting 40%…" while an export runs, then briefly "Exported shot.gif".</summary>
    public string? BusyText { get; private set; }
    public event Action? Changed;
    /// <summary>Suggested file name without extension (the document's name).</summary>
    public Func<string> DocumentName { get; set; } = () => "export";

    /// <summary>The window shown while exporting (dev automation).</summary>
    internal ExportDialog Dialog => _dialog;

    private ExportPrefs Prefs => _app.Settings.Export ??= new ExportPrefs();

    public override void _Ready()
    {
        _app = AppState.Instance;
        _dialog = new ExportDialog { FfmpegPath = () => FfmpegRunner.Find(_app.Settings.FfmpegPath) };
        _dialog.Accepted += OnOptionsChosen;
        _dialog.LocateFfmpeg += () => _locateDialog.PopupCentered();
        AddChild(_dialog);

        _saveDialog = new FileDialog
        {
            FileMode = FileDialog.FileModeEnum.SaveFile, Access = FileDialog.AccessEnum.Filesystem, UseNativeDialog = true,
            Title = "Export", Size = new Vector2I(820, 560),
        };
        _saveDialog.FileSelected += p => { if (_pending is { } o) _ = RunAsync(o, p); };
        AddChild(_saveDialog);

        _locateDialog = new FileDialog
        {
            FileMode = FileDialog.FileModeEnum.OpenFile, Access = FileDialog.AccessEnum.Filesystem, UseNativeDialog = true,
            Title = "Locate ffmpeg", Filters = new[] { OperatingSystem.IsWindows() ? "ffmpeg.exe ; ffmpeg" : "ffmpeg ; ffmpeg" },
            Size = new Vector2I(820, 560),
        };
        _locateDialog.FileSelected += p =>
        {
            _app.Settings.FfmpegPath = p;
            _app.Settings.Save();
            _dialog.UpdateControls();
        };
        AddChild(_locateDialog);

        _progressWindow = new AcceptDialog { Title = "Exporting", OkButtonText = "Cancel", Exclusive = false, Unresizable = true };
        var box = new VBoxContainer { CustomMinimumSize = new Vector2(360, 0) };
        _progressLabel = new Label();
        _progressBar = new ProgressBar { MinValue = 0, MaxValue = 1, Step = 0.001, CustomMinimumSize = new Vector2(0, 20) };
        box.AddChild(_progressLabel);
        box.AddChild(_progressBar);
        _progressWindow.AddChild(box);
        _progressWindow.Confirmed += Cancel;
        _progressWindow.Canceled += Cancel;
        AddChild(_progressWindow);

        _error = new AcceptDialog { Title = "Export failed" };
        AddChild(_error);
    }

    /// <summary>File → Export animation….</summary>
    public void ExportAnimation() => ShowDialog(image: false);

    /// <summary>File → Export image… (the current frame as one PNG).</summary>
    public void ExportImage() => ShowDialog(image: true);

    private void ShowDialog(bool image)
    {
        if (IsBusy || _app.Document is not { } doc) return;
        _dialog.Open(image, doc.Width, doc.Height, doc.FrameCount, _app.CurrentFrame, Prefs);
    }

    private void OnOptionsChosen(ExportOptions options)
    {
        _app.Settings.Export = _dialog.Prefs(Prefs);
        _app.Settings.Save();
        _pending = options;
        string ext = Extension(options.Format);
        _saveDialog.Filters = new[] { $"*{ext} ; {options.Format switch { ExportFormat.Gif => "GIF animation", ExportFormat.Mp4 => "MP4 video", _ => "PNG image" }}" };
        _saveDialog.Title = options.Format == ExportFormat.PngSequence ? "Export PNG sequence (frames get _0001, _0002, …)" : "Export";
        string name = DocumentName() + (options.Format == ExportFormat.Png ? $"_{_app.CurrentFrame + 1:D4}" : "") + ext;
        if (Prefs.Folder is { } folder && Directory.Exists(folder)) _saveDialog.CurrentDir = folder;
        _saveDialog.CurrentFile = name;
        _saveDialog.PopupCentered();
    }

    public static string Extension(ExportFormat format) => format switch
    {
        ExportFormat.Gif => ".gif",
        ExportFormat.Mp4 => ".mp4",
        _ => ".png",
    };

    private void Cancel() => _cancel?.Cancel();

    /// <summary>
    /// Exports the current document with <paramref name="options"/> to <paramref name="path"/> (the extension is
    /// added if missing). Returns the files written, or null when it failed or was cancelled (errors are shown).
    /// </summary>
    public async Task<List<string>?> RunAsync(ExportOptions options, string path, bool showErrors = true)
    {
        if (IsBusy || _app.Document is not { } doc) return null;
        string ext = Extension(options.Format);
        if (!path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) path += ext;
        string? ffmpeg = null;
        if (options.Format == ExportFormat.Mp4 && (ffmpeg = FfmpegRunner.Find(_app.Settings.FfmpegPath)) is null)
        {
            if (showErrors) ShowError("ffmpeg wasn't found. Install it (e.g. winget install Gyan.FFmpeg) or use Locate ffmpeg… in the export dialog.");
            return null;
        }

        var snapshot = DocumentSnapshot.Capture(doc); // main thread; the worker renders this frozen copy
        int fps = doc.Fps;
        IsBusy = true;
        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        var progress = new Progress<double>(p =>
        {
            _progressBar.Value = p;
            SetStatus($"Exporting {p * 100:0}%…");
        });
        _progressLabel.Text = $"{Path.GetFileName(path)}";
        _progressBar.Value = 0;
        _progressWindow.PopupCentered();
        SetStatus("Exporting…");
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var files = await Task.Run(() =>
            {
                var copy = snapshot.ToDocument();
                if (options.Format != ExportFormat.Mp4) return Exporter.Export(copy, options, path, progress, token);
                var clamped = options.ClampedTo(copy.FrameCount);
                string? wav = MixSoundtrack(ffmpeg!, copy, clamped, token);
                try
                {
                    var frames = Exporter.RenderFrames(copy, clamped, out int w, out int h, token);
                    FfmpegRunner.Encode(ffmpeg!, frames, w, h, fps, clamped.FrameCount, path, progress, token, wav);
                }
                finally
                {
                    if (wav is not null) try { File.Delete(wav); } catch { /* best effort */ }
                }
                return new List<string> { path };
            }, token);
            Prefs.Folder = Path.GetDirectoryName(path);
            _app.Settings.Save();
            double ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            GD.Print($"exported {files.Count} file(s) to {path} in {ms:0} ms");
            Finish($"Exported {Path.GetFileName(files.Count == 1 ? files[0] : path)}{(files.Count > 1 ? $" (+{files.Count - 1})" : "")}");
            return files;
        }
        catch (OperationCanceledException)
        {
            Finish("Export cancelled");
            return null;
        }
        catch (Exception ex)
        {
            Finish(null);
            if (showErrors) ShowError(ex.Message);
            GD.PushWarning($"Export failed: {ex}");
            return null;
        }
    }

    /// <summary>
    /// Worker thread: the unmuted sounds mixed over the exported range into a temporary WAV (null when there are none).
    /// WAV decodes in Core; OGG / MP3 through ffmpeg.
    /// </summary>
    private static string? MixSoundtrack(string ffmpeg, Gopaint.Core.Model.Document doc, ExportOptions range, CancellationToken token)
    {
        var clips = doc.AudioClips.Where(c => !c.Muted && c.Volume > 0).ToList();
        if (clips.Count == 0) return null;
        var decoded = clips.Select(c => (c, c.Format == "wav" ? WavReader.Read(c.Data) : Media.FfmpegTools.DecodePcm(ffmpeg, c.Data, token)));
        var mix = AudioMixer.Mix(decoded, doc.Fps, range.FirstFrame, range.FrameCount);
        string wav = Path.Combine(Path.GetTempPath(), $"gopaint-mix-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(wav, WavWriter.Write(mix));
        return wav;
    }

    private void Finish(string? message)
    {
        IsBusy = false;
        _cancel?.Dispose();
        _cancel = null;
        _progressWindow.Hide();
        SetStatus(message);
        if (message is not null)
            GetTree().CreateTimer(4).Timeout += () => { if (!IsBusy && BusyText == message) SetStatus(null); };
    }

    private void SetStatus(string? text)
    {
        BusyText = text;
        Changed?.Invoke();
    }

    private void ShowError(string message)
    {
        _error.DialogText = message;
        _error.PopupCentered();
    }
}
