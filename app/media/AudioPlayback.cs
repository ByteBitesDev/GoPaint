using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Gopaint.Core.Media;
using Gopaint.Core.Model;

namespace Gopaint.App.Media;

/// <summary>
/// Plays the document's sounds in sync with the playhead: one <see cref="AudioStreamPlayer"/> per clip (streams built
/// once per clip data — WAV, OGG Vorbis or MP3 from memory). During playback each frame checks every clip: it starts
/// (at the right offset) when the playhead is inside it, stops outside it, restarts when playback loops, and is
/// re-seeked when it drifts more than <see cref="MaxDrift"/> from the frame clock. When stopped, moving the playhead
/// (scrubbing, stepping) plays a slice of about one frame of sound — enough to hear lip-sync sounds frame by frame.
/// </summary>
public partial class AudioPlayback : Node
{
    private const double MaxDrift = 0.08;

    private sealed class Voice
    {
        public required AudioStreamPlayer Player;
        public required AudioClip Clip;
        public double StopAt = double.MaxValue; // scrub slice end (Time.GetTicksMsec seconds)
    }

    private AppState _app = null!;
    private readonly Dictionary<AudioClip, Voice> _voices = new();
    private readonly Dictionary<byte[], AudioStream?> _streams = new(ReferenceEqualityComparer.Instance);
    private Document? _doc;
    private bool _wasPlaying;
    private int _lastFrame;

    /// <summary>Clips sounding right now (dev checks).</summary>
    public int PlayingCount => _voices.Values.Count(v => v.Player.Playing);

    public override void _Ready()
    {
        _app = AppState.Instance;
        _app.DocumentChanged += OnDocumentChanged;
        _app.StateChanged += OnStateChanged;
        _app.FrameChanged += OnFrameChanged;
        OnDocumentChanged();
    }

    public override void _ExitTree()
    {
        _app.DocumentChanged -= OnDocumentChanged;
        _app.StateChanged -= OnStateChanged;
        _app.FrameChanged -= OnFrameChanged;
    }

    private void OnDocumentChanged()
    {
        foreach (var v in _voices.Values) v.Player.QueueFree();
        _voices.Clear();
        _streams.Clear();
        _doc = _app.Document;
        _wasPlaying = false;
        _lastFrame = _app.CurrentFrame;
        Sync();
    }

    /// <summary>History steps (clips added / removed / moved / muted), playback start and stop.</summary>
    private void OnStateChanged()
    {
        if (_doc is null) return;
        // Players for clips that left the document go; new clips get theirs lazily.
        foreach (var gone in _voices.Keys.Where(c => !_doc.AudioClips.Contains(c)).ToList())
        {
            _voices[gone].Player.QueueFree();
            _voices.Remove(gone);
        }
        if (_app.IsPlaying != _wasPlaying)
        {
            _wasPlaying = _app.IsPlaying;
            if (!_app.IsPlaying) StopAll();
            else Sync(restart: true);
        }
        else if (_app.IsPlaying) Sync(); // a clip moved or was muted mid-playback: the drift check re-seeks it
    }

    private void OnFrameChanged()
    {
        int frame = _app.CurrentFrame;
        bool looped = frame < _lastFrame;
        _lastFrame = frame;
        if (_app.IsPlaying) Sync(restart: looped);
        else Scrub();
    }

    /// <summary>Starts, stops or re-seeks every clip for the current frame during playback.</summary>
    private void Sync(bool restart = false)
    {
        if (_doc is null || !_app.IsPlaying) return;
        double now = (double)_app.CurrentFrame / _doc.Fps;
        foreach (var clip in _doc.AudioClips)
        {
            double t = now - (double)clip.StartFrame / _doc.Fps; // seconds into the clip
            bool inside = !clip.Muted && t >= 0 && t < clip.DurationSeconds;
            if (!inside)
            {
                if (_voices.TryGetValue(clip, out var idle) && idle.Player.Playing) idle.Player.Stop();
                continue;
            }
            if (VoiceFor(clip) is not { } v) continue;
            v.StopAt = double.MaxValue;
            v.Player.VolumeDb = Mathf.LinearToDb(clip.Volume);
            if (!v.Player.Playing || restart) v.Player.Play((float)t);
            else
            {
                double heard = v.Player.GetPlaybackPosition() + AudioServer.GetTimeSinceLastMix();
                if (Math.Abs(heard - t) > MaxDrift) v.Player.Seek((float)t);
            }
        }
    }

    /// <summary>Playhead moved while stopped: about one frame of every clip under it.</summary>
    private void Scrub()
    {
        if (_doc is null) return;
        double now = (double)_app.CurrentFrame / _doc.Fps;
        double slice = Math.Max(1.5 / _doc.Fps, 0.06);
        double until = Time.GetTicksMsec() / 1000.0 + slice;
        foreach (var clip in _doc.AudioClips)
        {
            double t = now - (double)clip.StartFrame / _doc.Fps;
            if (clip.Muted || t < 0 || t >= clip.DurationSeconds || VoiceFor(clip) is not { } v) continue;
            v.Player.VolumeDb = Mathf.LinearToDb(clip.Volume);
            v.Player.Play((float)t);
            v.StopAt = until;
        }
        SetProcess(true);
    }

    public override void _Process(double delta)
    {
        double now = Time.GetTicksMsec() / 1000.0;
        bool pending = false;
        foreach (var v in _voices.Values)
        {
            if (v.StopAt == double.MaxValue) continue;
            if (now >= v.StopAt)
            {
                v.Player.Stop();
                v.StopAt = double.MaxValue;
            }
            else pending = true;
        }
        if (!pending) SetProcess(false);
    }

    private void StopAll()
    {
        foreach (var v in _voices.Values)
        {
            v.Player.Stop();
            v.StopAt = double.MaxValue;
        }
    }

    private Voice? VoiceFor(AudioClip clip)
    {
        if (_voices.TryGetValue(clip, out var v)) return v;
        if (!_streams.TryGetValue(clip.Data, out var stream))
        {
            stream = clip.Format switch
            {
                "wav" => AudioStreamWav.LoadFromBuffer(clip.Data),
                "ogg" => AudioStreamOggVorbis.LoadFromBuffer(clip.Data),
                "mp3" => AudioStreamMP3.LoadFromBuffer(clip.Data),
                _ => null,
            };
            if (stream is null) GD.PushWarning($"Sound '{clip.Name}' ({clip.Format}) can't be played.");
            _streams[clip.Data] = stream;
        }
        if (stream is null) return null;
        var player = new AudioStreamPlayer { Stream = stream };
        AddChild(player);
        return _voices[clip] = new Voice { Player = player, Clip = clip };
    }
}
