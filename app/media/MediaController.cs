using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Gopaint.App.Files;
using Gopaint.Core.Media;

namespace Gopaint.App.Media;

/// <summary>
/// File → Import video / image sequence… and File → Import audio….
/// <para>
/// Video files go through ffmpeg (probe, then frames resampled to the document's rate ÷ the timing step and scaled
/// to the chosen size, as JPEG; optionally the sound as WAV). A picked image whose name ends in a number brings in
/// its whole numbered sequence with Godot's loaders — no ffmpeg needed. Either way the work runs on a worker thread
/// behind a progress window with Cancel, then <see cref="AppState.ImportVideo"/> adds the layer (+ sound, + length)
/// as one undo step.
/// </para>
/// <para>
/// Sounds: WAV is read by Core; OGG and MP3 are kept as they are (Godot plays them; ffmpeg, if found, draws their
/// waveform); anything else is converted to WAV with ffmpeg. They start at the current frame.
/// </para>
/// </summary>
public partial class MediaController : Node
{
    private AppState _app = null!;
    private FileDialog _videoPick = null!, _audioPick = null!;
    private ImportVideoDialog _options = null!;
    private AcceptDialog _progressWindow = null!, _error = null!;
    private ProgressBar _progressBar = null!;
    private Label _progressLabel = null!;
    private CancellationTokenSource? _cancel;
    private Source? _pending;

    /// <summary>What the options dialog is open for: a video file (with its probe) or an image sequence.</summary>
    private sealed record Source(string Path, MediaInfo? Video, List<string>? Sequence, int Width, int Height);

    private sealed record Imported(List<byte[]> Frames, AppState.ImportedSound? Sound);

    public bool IsBusy { get; private set; }
    public string? BusyText { get; private set; }
    public event Action? Changed;

    /// <summary>For dev automation.</summary>
    internal ImportVideoDialog OptionsDialog => _options;

    private string? Ffmpeg => FfmpegRunner.Find(_app.Settings.FfmpegPath);
    private FfmpegSetupDialog _ffmpegSetup = null!;
    /// <summary>A video waiting for ffmpeg to be set up.</summary>
    private (string Path, int? StartFrame)? _ffmpegWaiting;

    public override void _Ready()
    {
        _app = AppState.Instance;

        var videoFilters = string.Join(", ", FfmpegTools.VideoExtensions.Select(e => "*" + e));
        var imageFilters = string.Join(", ", ImageSequence.Extensions.Select(e => "*" + e));
        _videoPick = MakeFileDialog("Import video or image sequence",
            $"{videoFilters}, {imageFilters} ; Video or numbered images", $"{videoFilters} ; Video (needs ffmpeg)",
            $"{imageFilters} ; Image sequence (pick any one of the images)");
        _videoPick.FileSelected += p => _ = PrepareVideoAsync(p);
        _audioPick = MakeFileDialog("Import audio",
            string.Join(", ", FfmpegTools.AudioExtensions.Select(e => "*" + e)) + " ; Sound");
        _audioPick.FileSelected += p => _ = ImportAudioAsync(p);

        _options = new ImportVideoDialog();
        _options.Accepted += o => { if (_pending is { } s) _ = ImportVideoAsync(s, o, _options.FrameSize); };
        AddChild(_options);

        _progressWindow = new AcceptDialog { Title = "Importing", OkButtonText = "Cancel", Exclusive = false, Unresizable = true };
        var box = new VBoxContainer { CustomMinimumSize = new Vector2(360, 0) };
        _progressLabel = new Label();
        _progressBar = new ProgressBar { MinValue = 0, MaxValue = 1, Step = 0.001, CustomMinimumSize = new Vector2(0, 20) };
        box.AddChild(_progressLabel);
        box.AddChild(_progressBar);
        _progressWindow.AddChild(box);
        _progressWindow.Confirmed += () => _cancel?.Cancel();
        _progressWindow.Canceled += () => _cancel?.Cancel();
        AddChild(_progressWindow);

        _error = new AcceptDialog { Title = "Import failed" };
        AddChild(_error);

        _ffmpegSetup = new FfmpegSetupDialog();
        _ffmpegSetup.Found += found =>
        {
            if (_ffmpegWaiting is not var (path, startFrame)) return;
            _ffmpegWaiting = null;
            _ffmpegSetup.Hide();
            _ = PrepareVideoAsync(path, startFrame);
        };
        AddChild(_ffmpegSetup);
    }

    private FileDialog MakeFileDialog(string title, params string[] filters)
    {
        var d = new FileDialog
        {
            FileMode = FileDialog.FileModeEnum.OpenFile, Access = FileDialog.AccessEnum.Filesystem, UseNativeDialog = true,
            Title = title, Filters = filters, Size = new Vector2I(820, 560),
        };
        AddChild(d);
        return d;
    }

    public void ImportVideo() { if (!IsBusy) _videoPick.PopupCentered(); }
    public void ImportAudio() { if (!IsBusy) _audioPick.PopupCentered(); }

    // ---------------------------------------------------------------- video / image sequence

    /// <summary>
    /// Reads what the source is and opens the options dialog for it, starting at <paramref name="startFrame"/>
    /// (default: the current frame). Returns false if it can't be imported.
    /// </summary>
    public async Task<bool> PrepareVideoAsync(string path, int? startFrame = null)
    {
        if (IsBusy || _app.Document is not { } doc) return false;
        int start = Math.Max(0, startFrame ?? _app.CurrentFrame);
        string name = System.IO.Path.GetFileName(path);
        if (ImageSequence.Extensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant()))
        {
            var files = ImageSequence.Find(path);
            var first = Image.LoadFromFile(files[0]);
            if (first is null || first.IsEmpty()) return Fail($"Couldn't read “{name}”.");
            _pending = new Source(path, null, files, first.GetWidth(), first.GetHeight());
            string range = files.Count == 1 ? "a single image" : $"{files.Count} images, {System.IO.Path.GetFileName(files[0])} … {System.IO.Path.GetFileName(files[^1])}";
            _options.Open($"Image sequence: {range} ({first.GetWidth()} × {first.GetHeight()}). Each image becomes one drawing-frame of the video layer.",
                first.GetWidth(), first.GetHeight(), doc.Width, doc.Height, null, false, start);
            return true;
        }
        if (Ffmpeg is not { } ffmpeg)
        {
            _ffmpegWaiting = (path, startFrame);
            _ffmpegSetup.Open("Importing video needs ffmpeg, a free program that isn't part of Gopaint. Once it is set up, the import goes on.\n\n" +
                              "Numbered image sequences and WAV / OGG / MP3 sounds import without it.");
            return false;
        }
        SetStatus($"Reading {name}…");
        try
        {
            var info = await Task.Run(() => FfmpegTools.Probe(ffmpeg, path));
            if (!info.HasVideo || info.Width <= 0 || info.Height <= 0) return Fail($"“{name}” has no video stream.");
            _pending = new Source(path, info, null, info.Width, info.Height);
            string fps = info.Fps > 0 ? $"{info.Fps:0.##} fps" : "unknown frame rate";
            _options.Open($"{name}: {info.Width} × {info.Height}, {fps}, {info.DurationSeconds:0.0} s{(info.HasAudio ? ", with sound" : "")}. " +
                          $"Frames are taken at the animation's {doc.Fps} fps.",
                info.Width, info.Height, doc.Width, doc.Height, info.DurationSeconds > 0 ? info.DurationSeconds : null, info.HasAudio,
                start);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return Fail(ex.Message);
        }
        finally { SetStatus(null); }
    }

    /// <summary>
    /// Imports <paramref name="source"/> (as prepared by <see cref="PrepareVideoAsync"/>) with
    /// <paramref name="options"/>, frames stored at <paramref name="frameSize"/>. Returns whether a layer was added.
    /// </summary>
    private async Task<bool> ImportVideoAsync(Source source, VideoImportOptions options, (int W, int H) frameSize)
    {
        if (IsBusy || _app.Document is not { } doc) return false;
        string name = System.IO.Path.GetFileNameWithoutExtension(source.Path);
        if (source.Sequence is { Count: > 1 }) // "shot_0003" → "shot"
            name = System.Text.RegularExpressions.Regex.Replace(name, @"[\s_.\-]*\d+$", "") is { Length: > 0 } stem ? stem : name;
        string? ffmpeg = source.Video is null ? null : Ffmpeg;
        if (source.Video is not null && ffmpeg is null) return Fail("ffmpeg is no longer available.");
        double rate = (double)doc.Fps / options.Step; // clip frames per second
        double start = options.TrimStart, duration = (options.TrimEnd ?? source.Video?.DurationSeconds ?? 0) - start;
        int expected = source.Sequence?.Count ?? Math.Max(1, (int)Math.Ceiling(duration * rate));
        var (w, h) = frameSize;

        var result = await RunAsync($"Importing {System.IO.Path.GetFileName(source.Path)}", (progress, token) =>
        {
            List<byte[]> frames = source.Sequence is { } files
                ? ImageSequence.Encode(files, w, h, progress, token)
                : FfmpegTools.ExtractFrames(ffmpeg!, source.Path, rate, w, h, start, options.TrimEnd is null ? null : duration, expected, progress, token);
            if (frames.Count == 0) throw new IOException("No frames could be read.");
            AppState.ImportedSound? sound = null;
            if (options.Audio && ffmpeg is not null)
            {
                var wav = FfmpegTools.ExtractWav(ffmpeg, source.Path, start, options.TrimEnd is null ? null : duration, token);
                var pcm = WavReader.Read(wav);
                if (pcm.Samples.Length > 0) sound = new AppState.ImportedSound(name, wav, "wav", pcm.DurationSeconds, WavReader.Peaks(pcm));
            }
            return new Imported(frames, sound);
        });
        if (result is not var (frames, sound) || !await ReadyFor(doc)) return false;
        var clip = new VideoClip(frames, w, h, doc.Width, doc.Height, options.Step, source.Video?.Fps ?? 0);
        _app.ImportVideo(name, clip, options.StartFrame, sound, options.Extend);
        Finish($"Imported {name} ({frames.Count} frames{(sound is null ? "" : " + sound")})");
        return true;
    }

    /// <summary>Dev automation: imports with the options dialog's current choices, without showing it.</summary>
    internal async Task<bool> ImportPreparedAsync(VideoImportOptions options)
    {
        _options.Hide();
        return _pending is { } s && await ImportVideoAsync(s, options, _options.FrameSize);
    }

    // ---------------------------------------------------------------- audio

    /// <summary>
    /// Imports a sound at <paramref name="startFrame"/> (default: the current frame), lengthening the animation to
    /// fit. Returns whether it was added.
    /// </summary>
    public async Task<bool> ImportAudioAsync(string path, int? startFrame = null)
    {
        if (IsBusy || _app.Document is not { } doc) return false;
        string? ffmpeg = Ffmpeg;
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        var sound = await RunAsync($"Importing {System.IO.Path.GetFileName(path)}", (_, token) => LoadSound(path, name, ffmpeg, token));
        if (sound is null || !await ReadyFor(doc)) return false;
        _app.ImportAudio(sound, Math.Max(0, startFrame ?? _app.CurrentFrame), extend: true);
        Finish($"Imported {name} ({sound.DurationSeconds:0.0} s)");
        return true;
    }

    /// <summary>Worker thread: the file as a sound the timeline can hold (see the class summary).</summary>
    private static AppState.ImportedSound LoadSound(string path, string name, string? ffmpeg, CancellationToken token)
    {
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        var bytes = File.ReadAllBytes(path);
        if (ext == ".wav" && WavReader.IsWav(bytes))
        {
            try
            {
                var pcm = WavReader.Read(bytes);
                return new AppState.ImportedSound(name, bytes, "wav", pcm.DurationSeconds, WavReader.Peaks(pcm));
            }
            catch (InvalidDataException) when (ffmpeg is not null) { /* compressed WAV: convert below */ }
        }
        else if (ext is ".ogg" or ".mp3")
        {
            AudioStream? stream = ext == ".ogg" ? AudioStreamOggVorbis.LoadFromBuffer(bytes) : AudioStreamMP3.LoadFromBuffer(bytes);
            if (stream is null) throw new InvalidDataException($"“{System.IO.Path.GetFileName(path)}” couldn't be read.");
            byte[]? peaks = ffmpeg is null ? null : WavReader.Peaks(FfmpegTools.DecodePcm(ffmpeg, bytes, token));
            return new AppState.ImportedSound(name, bytes, ext[1..], stream.GetLength(), peaks);
        }
        if (ffmpeg is null)
            throw new IOException($"“{System.IO.Path.GetFileName(path)}” needs ffmpeg to import. WAV, OGG and MP3 sounds import without it.");
        var wav = FfmpegTools.ExtractWav(ffmpeg, path, 0, null, token);
        var converted = WavReader.Read(wav);
        return new AppState.ImportedSound(name, wav, "wav", converted.DurationSeconds, WavReader.Peaks(converted));
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>Runs <paramref name="work"/> on a worker behind the progress window. Null when it failed (shown) or was cancelled.</summary>
    private async Task<T?> RunAsync<T>(string label, Func<IProgress<double>, CancellationToken, T> work) where T : class?
    {
        IsBusy = true;
        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        var progress = new Progress<double>(p =>
        {
            _progressBar.Value = p;
            SetStatus($"Importing {p * 100:0}%…");
        });
        _progressLabel.Text = label;
        _progressBar.Value = 0;
        _progressWindow.PopupCentered();
        SetStatus("Importing…");
        try
        {
            return await Task.Run(() => work(progress, token), token);
        }
        catch (OperationCanceledException)
        {
            Finish("Import cancelled");
            return null;
        }
        catch (Exception ex)
        {
            Finish(null);
            GD.PushWarning($"Import failed: {ex}");
            Fail(ex.Message);
            return null;
        }
    }

    /// <summary>After the worker: the same document is still open; waits for a stroke in progress to end.</summary>
    private async Task<bool> ReadyFor(Gopaint.Core.Model.Document doc)
    {
        while (_app.IsStroking) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (ReferenceEquals(_app.Document, doc)) return true;
        Finish("Import dropped: another document was opened");
        return false;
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

    private bool Fail(string message)
    {
        _error.DialogText = message;
        _error.PopupCentered();
        return false;
    }
}
