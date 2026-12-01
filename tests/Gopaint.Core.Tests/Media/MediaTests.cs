using System.IO.Compression;
using Gopaint.Core.Export;
using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.IO;
using Gopaint.Core.Media;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Tests.Media;

public class MediaTests
{
    private const int W = 300, H = 200;
    private static readonly uint Paper = Rgba.Pack(250, 248, 240, 255);

    /// <summary>A clip of <paramref name="count"/> solid-colour 100×50 frames (raw codec): frame i is (40·i, 100, 200).</summary>
    internal static VideoClip SolidClip(int count, int step = 1, int canvasW = W, int canvasH = H)
    {
        var frames = Enumerable.Range(0, count)
            .Select(i => RawFrameCodec.Encode(Enumerable.Repeat(FrameColor(i), 100 * 50).ToArray(), 100, 50)).ToList();
        return new VideoClip(frames, 100, 50, canvasW, canvasH, step, 30);
    }

    internal static uint FrameColor(int i) => Rgba.Pack((byte)(40 * i), 100, 200, 255);

    private static Document DocWithVideo(out VideoLayer video, int step = 1, int start = 0)
    {
        var doc = new DocumentBuilder(W, H, fps: 12, frameCount: 8)
            .AddRasterLayer("Paper", 1f, Enumerable.Repeat(Paper, W * H).ToArray())
            .AddRasterLayer("Ink").Build();
        var add = AddLayerCommand.NewVideo(doc, null, 1, "Video", SolidClip(4, step), start);
        new CommandHistory().Execute(add);
        video = (VideoLayer)add.Layer;
        return doc;
    }

    private static uint Pixel(Document doc, int frame, int x, int y) => FrameCompositor.SamplePixel(doc, frame, x, y);

    // ---------------------------------------------------------------- video

    [Fact]
    public void Clip_IsFittedCentredAndLetterboxed()
    {
        var clip = SolidClip(1);
        Assert.Equal(new PixelRect(0, 25, 300, 150), clip.Placement); // 100×50 scaled ×3 into 300×200
        var grid = clip.GridAt(0);
        Assert.Equal(0u, grid.GetPixel(150, 10));           // letterbox stays transparent
        Assert.Equal(FrameColor(0), grid.GetPixel(150, 100)); // opaque frame colour
        Assert.Same(grid, clip.GridAt(0));                    // cached: same object (holds)
    }

    [Fact]
    public void Prefetch_FillsTheCache_AndCloneSharedHasItsOwn()
    {
        var clip = SolidClip(6);
        clip.Prefetch(new[] { 0, 1, 2 });
        var g1 = clip.GridAt(1);
        Assert.Same(g1, clip.GridAt(1));
        SpinWait.SpinUntil(() => clip.CachedCount >= 3, 2000);
        Assert.True(clip.CachedCount >= 3);
        var copy = clip.CloneShared();
        Assert.Same(clip.Frames[0], copy.Frames[0]);
        Assert.Equal(0, copy.CachedCount);
    }

    [Fact]
    public void ClipFrameAt_FollowsStartAndStep()
    {
        DocWithVideo(out var video, step: 2, start: 1);
        Assert.Null(video.ClipFrameAt(0));
        Assert.Equal(0, video.ClipFrameAt(1));
        Assert.Equal(0, video.ClipFrameAt(2));
        Assert.Equal(1, video.ClipFrameAt(3));
        Assert.Equal(3, video.ClipFrameAt(8));
        Assert.Null(video.ClipFrameAt(9));
        Assert.Equal(9, video.EndFrame);
    }

    [Fact]
    public void Video_IsComposited_Exported_AndHeldFramesAreHolds()
    {
        var doc = DocWithVideo(out var video, step: 2);
        Assert.Equal(FrameColor(1), Pixel(doc, 2, 150, 100));
        Assert.Equal(Paper, Pixel(doc, 2, 150, 10)); // letterbox shows the paper below

        var exported = new FrameRenderer(doc, new ExportOptions(ExportFormat.Png, 2, 2)).Render(2, out _);
        Assert.Equal(FrameColor(1), exported[100 * W + 150]);

        Assert.Empty(ExposureSnapshot.Capture(doc, 2).ChangedTiles(ExposureSnapshot.Capture(doc, 3))!);
        Assert.NotEmpty(ExposureSnapshot.Capture(doc, 3).ChangedTiles(ExposureSnapshot.Capture(doc, 4))!);
        Assert.Equal(video.Clip.Placement.CoveredTiles().ToHashSet(), FrameCompositor.TilesOf(video, 0));

        new CommandHistory().Execute(new SetLayerPropertiesCommand(doc, video, video.Properties with { Visible = false }));
        Assert.Equal(Paper, Pixel(doc, 2, 150, 100));
    }

    [Fact]
    public void Fill_IgnoresVideo_ButNotDrawings()
    {
        var doc = DocWithVideo(out _);
        var reference = FloodFill.Reference(doc, 0, null);
        Assert.Equal(Paper, reference[100 * W + 150]); // the footage isn't a fill border
    }

    [Fact]
    public void Commands_MoveDuplicateUndo()
    {
        var doc = DocWithVideo(out var video);
        var history = new CommandHistory();
        var timeline = 0;
        doc.TimelineChanged += _ => timeline++;
        history.Execute(new SetVideoStartCommand(doc, video, 2));
        history.Execute(new SetVideoStartCommand(doc, video, 3), mergeWithPrevious: true);
        Assert.Equal(3, video.StartFrame);
        Assert.Equal(2, timeline);
        history.Undo();
        Assert.Equal(0, video.StartFrame);

        Assert.Equal(MergeDownBlocker.NotRaster, MergeDownCommand.Check(doc, video));
        history.Execute(MultiLayerEdits.Group(doc, new[] { (Layer)video }, "G", out var g)!);
        history.Execute(MultiLayerEdits.Duplicate(doc, new[] { (Layer)g! }, out var copies)!);
        var copy = (VideoLayer)((GroupLayer)copies[0]).Children[0];
        Assert.Same(video.Clip, copy.Clip);
        Assert.NotEqual(video.Id, copy.Id);
        history.Undo();
        history.Undo();
        Assert.Same(video, doc.Layers[1]);
    }

    // ---------------------------------------------------------------- audio

    private static byte[] SineWav(double seconds, int rate = 22050, int channels = 1, float amplitude = 0.5f)
    {
        int n = (int)(seconds * rate);
        var samples = new float[n * channels];
        for (int i = 0; i < n; i++)
            for (int c = 0; c < channels; c++) samples[i * channels + c] = amplitude * MathF.Sin(i * 440f * MathF.Tau / rate);
        return WavWriter.Write(new Pcm(samples, rate, channels));
    }

    [Fact]
    public void Wav_RoundTrips_AndPeaksFollowLoudness()
    {
        var bytes = SineWav(1.0);
        var pcm = WavReader.Read(bytes);
        Assert.Equal((22050, 1), (pcm.SampleRate, pcm.Channels));
        Assert.Equal(1.0, pcm.DurationSeconds, 3);
        var peaks = WavReader.Peaks(pcm);
        Assert.Equal(AudioClip.PeaksPerSecond, peaks.Length);
        Assert.All(peaks, p => Assert.InRange(p, 120, 130)); // amplitude 0.5 → ~127
    }

    [Fact]
    public void AudioCommands_AddSetRemove_WithEvents()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("A").Build();
        var history = new CommandHistory();
        int events = 0;
        doc.AudioChanged += _ => events++;
        var add = AddAudioClipCommand.Create(doc, "Voice", SineWav(0.5), "wav", 0.5, null, 3);
        history.Execute(add);
        var clip = Assert.Single(doc.AudioClips);
        Assert.Equal(3, clip.StartFrame);
        history.Execute(new SetAudioClipCommand(doc, clip, clip.Settings with { StartFrame = 5 }));
        history.Execute(new SetAudioClipCommand(doc, clip, clip.Settings with { StartFrame = 7 }), mergeWithPrevious: true);
        history.Execute(new SetAudioClipCommand(doc, clip, clip.Settings with { Muted = true }));
        Assert.Equal((7, true), (clip.StartFrame, clip.Muted));
        history.Undo();
        history.Undo();
        Assert.Equal((3, false), (clip.StartFrame, clip.Muted));
        history.Execute(new RemoveAudioClipCommand(doc, clip));
        Assert.Empty(doc.AudioClips);
        history.Undo();
        Assert.Same(clip, Assert.Single(doc.AudioClips));
        Assert.True(events >= 6);
    }

    [Fact]
    public void Mixer_PlacesTrimsScalesAndMutes()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("A").Build();
        var a = AddAudioClipCommand.Create(doc, "a", SineWav(1.0), "wav", 1.0, null, 12).Clip; // starts at 0.5 s (24 fps)
        var pcm = WavReader.Read(a.Data);

        // Range frames 6…29 (1 s): the clip starts 0.25 s in.
        var mix = AudioMixer.Mix(new[] { (a, pcm) }, 24, 6, 24);
        Assert.Equal((AudioMixer.SampleRate, 2), (mix.SampleRate, mix.Channels));
        Assert.Equal(AudioMixer.SampleRate * 2, mix.Samples.Length);
        float Peak(int fromMs, int toMs) => mix.Samples.Skip(fromMs * 96).Take((toMs - fromMs) * 96).Max(Math.Abs);
        Assert.Equal(0f, Peak(0, 240));
        Assert.InRange(Peak(300, 900), 0.45f, 0.55f);

        a.Apply(a.Settings with { Volume = 2f });
        Assert.InRange(AudioMixer.Mix(new[] { (a, pcm) }, 24, 6, 24).Samples.Max(), 0.9f, 1f);
        a.Apply(a.Settings with { Volume = 4f }); // clamped to 2 by Apply; the sum is clamped to ±1
        Assert.True(AudioMixer.Mix(new[] { (a, pcm), (a, pcm) }, 24, 6, 24).Samples.All(s => s is >= -1f and <= 1f));
        a.Apply(a.Settings with { Muted = true });
        Assert.All(AudioMixer.Mix(new[] { (a, pcm) }, 24, 6, 24).Samples, s => Assert.Equal(0f, s));
    }

    // ---------------------------------------------------------------- file

    [Fact]
    public void File_V2_RoundTripsVideoAndAudio()
    {
        var doc = DocWithVideo(out var video, step: 2, start: 1);
        new CommandHistory().Execute(new SetLayerPropertiesCommand(doc, video, video.Properties with { Opacity = 0.5f }));
        var wav = SineWav(0.25);
        var history = new CommandHistory();
        var add = AddAudioClipCommand.Create(doc, "Song", wav, "wav", 0.25, WavReader.Peaks(WavReader.Read(wav)), 2);
        history.Execute(add);
        history.Execute(new SetAudioClipCommand(doc, add.Clip, add.Clip.Settings with { Volume = 0.7f, Muted = true }));

        using var ms = new MemoryStream();
        GopaintFile.Save(ms, DocumentSnapshot.Capture(doc));
        ms.Position = 0;
        var loaded = GopaintFile.Load(ms);

        var lv = Assert.IsType<VideoLayer>(loaded.Layers[1]);
        Assert.Equal((1, 2, 0.5f, 4), (lv.StartFrame, lv.Clip.Step, lv.Opacity, lv.Clip.FrameCount));
        for (int i = 0; i < 4; i++) Assert.Equal(video.Clip.Frames[i], lv.Clip.Frames[i]);
        for (int f = 0; f < doc.FrameCount; f++)
            Assert.Equal(Pixel(doc, f, 150, 100), Pixel(loaded, f, 150, 100));
        var la = Assert.Single(loaded.AudioClips);
        Assert.Equal(("Song", "wav", 2, 0.7f, true), (la.Name, la.Format, la.StartFrame, la.Volume, la.Muted));
        Assert.Equal(wav, la.Data);
        Assert.Equal(add.Clip.Peaks, la.Peaks);
        Assert.True(loaded.NextAudioIdValue > la.Id.Value);

        // The snapshot copy (export) shows the same.
        var copy = DocumentSnapshot.Capture(doc).ToDocument();
        Assert.Equal(Pixel(doc, 3, 150, 100), Pixel(copy, 3, 150, 100));
        Assert.Single(copy.AudioClips);
    }

    [Fact]
    public void File_V1_StillLoads()
    {
        var doc = new DocumentBuilder(W, H).AddRasterLayer("Paper", 1f, Enumerable.Repeat(Paper, W * H).ToArray()).Build();
        using var ms = new MemoryStream();
        GopaintFile.Save(ms, DocumentSnapshot.Capture(doc));
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.GetEntry("manifest.json")!;
            string json;
            using (var r = new StreamReader(entry.Open())) json = r.ReadToEnd();
            entry.Delete();
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            w.Write(json.Replace($"\"version\":{CoreInfo.FileFormatVersion}", "\"version\":1"));
        }
        ms.Position = 0;
        var loaded = GopaintFile.Load(ms);
        Assert.Equal(Paper, Pixel(loaded, 0, 5, 5));
        Assert.Empty(loaded.AudioClips);
    }
}
