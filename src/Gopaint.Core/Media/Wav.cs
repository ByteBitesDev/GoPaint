using System.Buffers.Binary;

namespace Gopaint.Core.Media;

/// <summary>Decoded audio: interleaved float samples in −1…1.</summary>
public sealed record Pcm(float[] Samples, int SampleRate, int Channels)
{
    public double DurationSeconds => Channels == 0 || SampleRate == 0 ? 0 : (double)Samples.Length / Channels / SampleRate;
}

/// <summary>Reads RIFF/WAVE files: PCM 8/16/24/32-bit integer and 32/64-bit float (incl. WAVE_FORMAT_EXTENSIBLE).</summary>
public static class WavReader
{
    public static bool IsWav(ReadOnlySpan<byte> data) =>
        data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WAVE"u8);

    public static Pcm Read(byte[] data)
    {
        if (!IsWav(data)) throw new InvalidDataException("Not a WAV file.");
        int pos = 12, format = 0, channels = 0, rate = 0, bits = 0;
        ReadOnlySpan<byte> samples = default;
        while (pos + 8 <= data.Length)
        {
            var id = data.AsSpan(pos, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 4));
            int body = pos + 8;
            if (size < 0 || body + size > data.Length) size = data.Length - body; // tolerate truncated / streaming headers
            if (id.SequenceEqual("fmt "u8))
            {
                format = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(body));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(body + 2));
                rate = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(body + 4));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(body + 14));
                if (format == 0xFFFE && size >= 26) format = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(body + 24));
            }
            else if (id.SequenceEqual("data"u8)) samples = data.AsSpan(body, size);
            pos = body + size + (size & 1);
        }
        if (channels <= 0 || rate <= 0 || bits <= 0) throw new InvalidDataException("WAV file has no format chunk.");
        int bytes = bits / 8, frames = samples.Length / (bytes * channels);
        var result = new float[frames * channels];
        for (int i = 0; i < result.Length; i++)
        {
            var s = samples.Slice(i * bytes, bytes);
            result[i] = (format, bits) switch
            {
                (1, 8) => (s[0] - 128) / 128f,
                (1, 16) => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
                (1, 24) => ((s[0] | s[1] << 8 | (sbyte)s[2] << 16)) / 8388608f,
                (1, 32) => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f,
                (3, 32) => BinaryPrimitives.ReadSingleLittleEndian(s),
                (3, 64) => (float)BinaryPrimitives.ReadDoubleLittleEndian(s),
                _ => throw new InvalidDataException($"Unsupported WAV encoding (format {format}, {bits} bits)."),
            };
        }
        return new Pcm(result, rate, channels);
    }

    /// <summary>Waveform for the timeline: the loudest sample of every 1/<see cref="AudioClip.PeaksPerSecond"/> s, 0–255.</summary>
    public static byte[] Peaks(Pcm pcm)
    {
        long frames = pcm.Samples.Length / Math.Max(1, pcm.Channels);
        var max = new float[(int)Math.Ceiling(frames * (double)AudioClip.PeaksPerSecond / pcm.SampleRate)];
        for (long f = 0; f < frames; f++)
        {
            int bin = (int)(f * AudioClip.PeaksPerSecond / pcm.SampleRate);
            for (int c = 0; c < pcm.Channels; c++) max[bin] = Math.Max(max[bin], Math.Abs(pcm.Samples[f * pcm.Channels + c]));
        }
        return max.Select(m => (byte)Math.Clamp((int)MathF.Round(m * 255f), 0, 255)).ToArray();
    }
}

/// <summary>Writes 16-bit PCM WAV.</summary>
public static class WavWriter
{
    public static byte[] Write(Pcm pcm)
    {
        int dataBytes = pcm.Samples.Length * 2;
        var b = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(b);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), 36 + dataBytes);
        "WAVE"u8.CopyTo(b.AsSpan(8));
        "fmt "u8.CopyTo(b.AsSpan(12));
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(22), (short)pcm.Channels);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(24), pcm.SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(28), pcm.SampleRate * pcm.Channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(32), (short)(pcm.Channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(34), 16);
        "data"u8.CopyTo(b.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(40), dataBytes);
        for (int i = 0; i < pcm.Samples.Length; i++)
        {
            int v = (int)MathF.Round(Math.Clamp(pcm.Samples[i], -1f, 1f) * 32767f);
            BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(44 + i * 2), (short)v);
        }
        return b;
    }
}

/// <summary>
/// Mixes the document's audio for an exported frame range into one stereo track: each unmuted clip placed at its
/// start frame relative to the range, resampled (linear) to <see cref="SampleRate"/>, scaled by its volume, summed
/// and clamped. Clips are given as already decoded PCM (WAV decodes in Core; the App decodes other formats with ffmpeg).
/// </summary>
public static class AudioMixer
{
    public const int SampleRate = 48000;

    public static Pcm Mix(IEnumerable<(AudioClip Clip, Pcm Pcm)> clips, int fps, int firstFrame, int frameCount)
    {
        long total = (long)Math.Round((double)frameCount / fps * SampleRate);
        var output = new float[total * 2];
        foreach (var (clip, pcm) in clips)
        {
            if (clip.Muted || clip.Volume <= 0 || pcm.Samples.Length == 0) continue;
            double offset = (double)(clip.StartFrame - firstFrame) / fps; // seconds into the output where the clip starts
            int ch = pcm.Channels;
            long srcFrames = pcm.Samples.Length / ch;
            for (long o = Math.Max(0, (long)Math.Ceiling(offset * SampleRate)); o < total; o++)
            {
                double t = (double)o / SampleRate - offset; // seconds into the clip
                if (t < 0) continue;
                double pos = t * pcm.SampleRate;
                long i0 = (long)pos;
                if (i0 >= srcFrames) break;
                long i1 = Math.Min(i0 + 1, srcFrames - 1);
                float f = (float)(pos - i0);
                for (int c = 0; c < 2; c++)
                {
                    int sc = Math.Min(c, ch - 1);
                    float a = pcm.Samples[i0 * ch + sc], b = pcm.Samples[i1 * ch + sc];
                    output[o * 2 + c] += (a + (b - a) * f) * clip.Volume;
                }
            }
        }
        for (long i = 0; i < output.Length; i++) output[i] = Math.Clamp(output[i], -1f, 1f);
        return new Pcm(output, SampleRate, 2);
    }
}
