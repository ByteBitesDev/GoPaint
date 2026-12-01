using Gopaint.Core.History;
using Gopaint.Core.Media;

namespace Gopaint.Core.Model;

/// <summary>Adds a sound to the timeline (after the existing ones). Redo puts back the same clip object.</summary>
public sealed class AddAudioClipCommand : ICommand
{
    private readonly Document _doc;

    private AddAudioClipCommand(Document doc, AudioClip clip)
    {
        _doc = doc;
        Clip = clip;
    }

    /// <summary>A new clip with a fresh id, starting at <paramref name="startFrame"/>.</summary>
    public static AddAudioClipCommand Create(Document doc, string name, byte[] data, string format, double durationSeconds,
        byte[]? peaks, int startFrame)
    {
        var clip = new AudioClip(doc.NewAudioId(), name, data, format, durationSeconds, peaks);
        clip.Apply(new AudioClipSettings(Math.Max(0, startFrame), 1f, false));
        return new AddAudioClipCommand(doc, clip);
    }

    public string Name => "Import audio";
    public long MemoryBytes => Clip.Data.Length;
    public AudioClip Clip { get; }

    public void Do()
    {
        _doc.InsertAudio(_doc.AudioClips.Count, Clip);
        _doc.RaiseAudioChanged(Clip);
    }

    public void Undo()
    {
        _doc.RemoveAudio(Clip);
        _doc.RaiseAudioChanged(Clip);
    }
}

/// <summary>Removes a sound; undo puts it back where it was.</summary>
public sealed class RemoveAudioClipCommand : ICommand
{
    private readonly Document _doc;
    private int _index = -1;

    public RemoveAudioClipCommand(Document doc, AudioClip clip)
    {
        if (!doc.AudioClips.Contains(clip)) throw new ArgumentException("Clip is not in the document.", nameof(clip));
        _doc = doc;
        Clip = clip;
    }

    public string Name => "Delete audio";
    public long MemoryBytes => 0;
    public AudioClip Clip { get; }

    public void Do()
    {
        _index = _doc.AudioClips.ToList().IndexOf(Clip);
        _doc.RemoveAudio(Clip);
        _doc.RaiseAudioChanged(Clip);
    }

    public void Undo()
    {
        _doc.InsertAudio(_index, Clip);
        _doc.RaiseAudioChanged(Clip);
    }
}

/// <summary>Moves, mutes or changes the volume of a sound. Consecutive changes to the same clip merge (drags).</summary>
public sealed class SetAudioClipCommand : IMergeableCommand
{
    private readonly Document _doc;
    private readonly AudioClipSettings _before;
    private AudioClipSettings _after;

    public SetAudioClipCommand(Document doc, AudioClip clip, AudioClipSettings after)
    {
        _doc = doc;
        Clip = clip;
        _before = clip.Settings;
        _after = after with { StartFrame = Math.Max(0, after.StartFrame), Volume = Math.Clamp(after.Volume, 0f, 2f) };
    }

    public string Name => _before.Muted != _after.Muted ? (_after.Muted ? "Mute audio" : "Unmute audio")
        : _before.Volume != _after.Volume ? "Audio volume" : "Move audio";
    public long MemoryBytes => 0;
    public AudioClip Clip { get; }

    public void Do() => Set(_after);
    public void Undo() => Set(_before);

    public bool TryMerge(ICommand next)
    {
        if (next is not SetAudioClipCommand n || !ReferenceEquals(n.Clip, Clip)) return false;
        _after = n._after;
        return true;
    }

    private void Set(AudioClipSettings s)
    {
        Clip.Apply(s);
        _doc.RaiseAudioChanged(Clip);
    }
}
