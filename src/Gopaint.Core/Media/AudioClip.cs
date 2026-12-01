namespace Gopaint.Core.Media;

/// <summary>Identifies an audio clip. Unique within a <see cref="Model.Document"/>.</summary>
public readonly record struct AudioClipId(int Value);

/// <summary>The editable timing / mix settings of an audio clip, as one value.</summary>
public readonly record struct AudioClipSettings(int StartFrame, float Volume, bool Muted);

/// <summary>
/// A sound on the timeline: the encoded file (<see cref="Format"/> <c>wav</c>, <c>ogg</c> or <c>mp3</c>) kept as is,
/// starting at a document frame. <see cref="Peaks"/> is an optional waveform for the timeline: one byte (0–255) per
/// 1/<see cref="PeaksPerSecond"/> s. The data is immutable; settings change through
/// <see cref="Model.SetAudioClipCommand"/>.
/// </summary>
public sealed class AudioClip
{
    public const int PeaksPerSecond = 100;

    public AudioClip(AudioClipId id, string name, byte[] data, string format, double durationSeconds, byte[]? peaks)
    {
        if (format is not ("wav" or "ogg" or "mp3")) throw new ArgumentException($"Unknown audio format '{format}'.", nameof(format));
        Id = id;
        Name = name;
        Data = data;
        Format = format;
        DurationSeconds = Math.Max(0, durationSeconds);
        Peaks = peaks;
    }

    public AudioClipId Id { get; }
    public string Name { get; }
    public byte[] Data { get; }
    public string Format { get; }
    public double DurationSeconds { get; }
    public byte[]? Peaks { get; }

    public int StartFrame { get; internal set; }
    public float Volume { get; internal set; } = 1f;
    public bool Muted { get; internal set; }

    public AudioClipSettings Settings => new(StartFrame, Volume, Muted);

    internal void Apply(AudioClipSettings s)
    {
        StartFrame = s.StartFrame;
        Volume = Math.Clamp(s.Volume, 0f, 2f);
        Muted = s.Muted;
    }

    /// <summary>Document frames the clip covers at <paramref name="fps"/> (at least 1).</summary>
    public int FrameSpan(int fps) => Math.Max(1, (int)Math.Ceiling(DurationSeconds * fps));

    /// <summary>A copy with the same data and settings (shared bytes) — for frozen document copies.</summary>
    public AudioClip CloneShared()
    {
        var c = new AudioClip(Id, Name, Data, Format, DurationSeconds, Peaks);
        c.Apply(Settings);
        return c;
    }
}
