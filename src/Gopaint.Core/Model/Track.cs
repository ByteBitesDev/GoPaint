namespace Gopaint.Core.Model;

/// <summary>
/// Exposure timeline for one layer, decoupled from the drawings it shows (CSP/Krita-style).
/// <list type="bullet">
/// <item>The <b>library</b> owns every cel; keys only reference them by <see cref="CelId"/>.</item>
/// <item>A key at frame <c>f</c> holds its cel until the next key. A key with a null cel is a blank exposure.</item>
/// <item>Frames before the first key show nothing. Cycles are keys reusing the same <see cref="CelId"/>.</item>
/// </list>
/// </summary>
public sealed class Track<TCel> where TCel : Cel
{
    private readonly Dictionary<CelId, TCel> _library = new();
    private readonly SortedList<int, CelId?> _keys = new();

    public IReadOnlyDictionary<CelId, TCel> Library => _library;

    /// <summary>Keys ordered by frame. Value null = blank exposure.</summary>
    public IReadOnlyList<KeyValuePair<int, CelId?>> Keys
    {
        get
        {
            var list = new List<KeyValuePair<int, CelId?>>(_keys.Count);
            foreach (var kv in _keys) list.Add(kv);
            return list;
        }
    }

    public int KeyCount => _keys.Count;

    /// <summary>Frame of the key in effect at <paramref name="frame"/>, or null if none.</summary>
    public int? KeyFrameAt(int frame)
    {
        int i = FloorKeyIndex(frame);
        return i < 0 ? null : _keys.Keys[i];
    }

    /// <summary>Cel exposed at <paramref name="frame"/>, or null for blank / before the first key.</summary>
    public TCel? CelAt(int frame)
    {
        int i = FloorKeyIndex(frame);
        if (i < 0) return null;
        var id = _keys.Values[i];
        return id is { } celId ? _library[celId] : null;
    }

    internal void AddCel(TCel cel) => _library.Add(cel.Id, cel);

    internal bool RemoveCel(CelId id) => _library.Remove(id);

    /// <summary>Sets (or replaces) the key at <paramref name="frame"/>. The cel must already be in the library.</summary>
    internal void SetKey(int frame, CelId? cel)
    {
        if (frame < 0) throw new ArgumentOutOfRangeException(nameof(frame));
        if (cel is { } id && !_library.ContainsKey(id))
            throw new InvalidOperationException($"{id} is not in this track's library.");
        _keys[frame] = cel;
    }

    internal bool RemoveKey(int frame) => _keys.Remove(frame);

    /// <summary>Removes every key (the library is untouched). For commands that swap a whole key set.</summary>
    internal void ClearKeys() => _keys.Clear();

    /// <summary>Frames that have a key, ascending.</summary>
    public IEnumerable<int> KeyFrames => _keys.Keys;

    /// <summary>True if a key sits exactly at <paramref name="frame"/>; <paramref name="cel"/> is its cel (null = blank).</summary>
    public bool TryGetKey(int frame, out CelId? cel) => _keys.TryGetValue(frame, out cel);

    /// <summary>Greatest key frame strictly before <paramref name="frame"/>, or null.</summary>
    public int? PreviousKeyFrame(int frame)
    {
        int i = FloorKeyIndex(frame - 1);
        return i < 0 ? null : _keys.Keys[i];
    }

    /// <summary>Smallest key frame strictly after <paramref name="frame"/>, or null.</summary>
    public int? NextKeyFrame(int frame)
    {
        int i = FloorKeyIndex(frame) + 1;
        return i < _keys.Count ? _keys.Keys[i] : null;
    }

    /// <summary>Frame of the last key, or null when the track has none.</summary>
    public int? LastKeyFrame => _keys.Count == 0 ? null : _keys.Keys[^1];

    /// <summary>Index of the greatest key frame ≤ <paramref name="frame"/>, or -1.</summary>
    private int FloorKeyIndex(int frame)
    {
        var frames = _keys.Keys;
        int lo = 0, hi = frames.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (frames[mid] <= frame) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found;
    }
}
