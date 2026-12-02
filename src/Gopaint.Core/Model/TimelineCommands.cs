using Gopaint.Core.History;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Model;

/// <summary>
/// What painting on a frame that holds an earlier drawing does (Krita's auto frame mode): edit the held drawing
/// (Off), or key a new empty drawing (Blank) / a copy of the held one (Duplicate) on that frame first.
/// See <see cref="TrackEditCommand.DrawingForStroke"/>.
/// </summary>
public enum AutoKeyMode
{
    Off,
    Blank,
    Duplicate,
}

/// <summary>
/// One edit of a raster layer's exposure keys: replaces the whole key set, adds the cels it creates, retires cels
/// no key shows any more (undo puts them back) and grows the document length when a key lands past the end.
/// Do/Undo only swap references. Built by the static factories, which return null when the edit would change
/// nothing.
/// <para>
/// A command that created a drawing (<see cref="NewCel"/>) absorbs the first <see cref="StrokeCommand"/> into that
/// drawing when executed with <c>mergeWithPrevious</c>, so "new drawing where you paint + the stroke" undoes as one
/// step.
/// </para>
/// </summary>
public sealed class TrackEditCommand : IMergeableCommand
{
    private readonly Document _doc;
    private readonly KeyValuePair<int, CelId?>[] _keysBefore;
    private readonly KeyValuePair<int, CelId?>[] _keysAfter;
    private readonly RasterCel[] _added;
    private readonly RasterCel[] _retired;
    private readonly int _countBefore;
    private readonly int _countAfter;
    private StrokeCommand? _stroke;

    private TrackEditCommand(Document doc, RasterLayer layer, string name, SortedList<int, CelId?> keysAfter,
        RasterCel? newCel, int targetFrame)
    {
        _doc = doc;
        Layer = layer;
        Name = name;
        NewCel = newCel;
        TargetFrame = targetFrame;
        _keysBefore = layer.Track.Keys.ToArray();
        _keysAfter = keysAfter.ToArray();
        _added = newCel is null ? Array.Empty<RasterCel>() : new[] { newCel };

        var used = new HashSet<CelId>();
        foreach (var (_, id) in _keysAfter) if (id is { } c) used.Add(c);
        _retired = layer.Track.Library.Values.Where(c => !used.Contains(c.Id)).ToArray();

        _countBefore = doc.FrameCount;
        _countAfter = keysAfter.Count == 0 ? doc.FrameCount : Math.Max(doc.FrameCount, keysAfter.Keys[^1] + 1);
    }

    public string Name { get; private set; }
    public long MemoryBytes => _stroke?.MemoryBytes ?? 0; // new cels start empty or share tiles copy-on-write
    public RasterLayer Layer { get; }
    /// <summary>The drawing this edit created, if any.</summary>
    public RasterCel? NewCel { get; }
    /// <summary>The frame the edit is about — where the user should land afterwards.</summary>
    public int TargetFrame { get; }

    public void Do()
    {
        var track = Layer.Track;
        foreach (var cel in _added) track.AddCel(cel);
        SetKeys(track, _keysAfter);
        foreach (var cel in _retired) track.RemoveCel(cel.Id);
        _doc.FrameCount = _countAfter;
        _doc.RaiseTimelineChanged(Layer);
        if (_countAfter != _countBefore) _doc.RaiseTimelineChanged(null);
        _stroke?.Do();
    }

    public void Undo()
    {
        _stroke?.Undo();
        var track = Layer.Track;
        foreach (var cel in _retired) track.AddCel(cel);
        SetKeys(track, _keysBefore);
        foreach (var cel in _added) track.RemoveCel(cel.Id);
        _doc.FrameCount = _countBefore;
        _doc.RaiseTimelineChanged(Layer);
        if (_countAfter != _countBefore) _doc.RaiseTimelineChanged(null);
    }

    public bool TryMerge(ICommand next)
    {
        if (_stroke is not null || NewCel is null || next is not StrokeCommand stroke || !ReferenceEquals(stroke.Cel, NewCel))
            return false;
        _stroke = stroke;
        Name = stroke.Name;
        return true;
    }

    private static void SetKeys(Track<RasterCel> track, KeyValuePair<int, CelId?>[] keys)
    {
        track.ClearKeys();
        foreach (var (frame, cel) in keys) track.SetKey(frame, cel);
    }

    private static SortedList<int, CelId?> CopyKeys(Track<RasterCel> track)
    {
        var keys = new SortedList<int, CelId?>();
        foreach (var (f, c) in track.Keys) keys.Add(f, c);
        return keys;
    }

    /// <summary>Keys at or after <paramref name="from"/> move by <paramref name="delta"/> frames.</summary>
    private static SortedList<int, CelId?> Shifted(SortedList<int, CelId?> keys, int from, int delta)
    {
        var result = new SortedList<int, CelId?>(keys.Count);
        foreach (var (f, c) in keys) result.Add(f >= from ? f + delta : f, c);
        return result;
    }

    private static bool SameKeys(SortedList<int, CelId?> keys, Track<RasterCel> track)
    {
        if (keys.Count != track.KeyCount) return false;
        foreach (var (f, c) in keys)
            if (!track.TryGetKey(f, out var other) || other != c) return false;
        return true;
    }

    // ---------------------------------------------------------------- factories

    /// <summary>
    /// The drawing a stroke (or fill) at <paramref name="frame"/> needs before it can land, keyed exactly at
    /// <paramref name="frame"/>; later keys never move. Null when the stroke should edit what is shown.
    /// <list type="bullet">
    /// <item>Frame shows nothing (a held blank or before the first key): a new empty drawing, whatever the mode.</item>
    /// <item>Frame is a drawing's own key: null in every mode (the stroke edits that drawing).</item>
    /// <item>Frame holds an earlier drawing: <paramref name="autoKey"/> decides — Off: null (the held drawing is
    /// edited everywhere it shows); Blank: a new empty drawing; Duplicate: a copy of the held drawing (sharing its
    /// tiles copy-on-write).</item>
    /// </list>
    /// </summary>
    public static TrackEditCommand? DrawingForStroke(Document doc, RasterLayer layer, int frame, AutoKeyMode autoKey = AutoKeyMode.Off)
    {
        if (frame < 0) return null;
        var track = layer.Track;
        var shown = track.CelAt(frame);
        bool duplicate = false;
        if (shown is not null)
        {
            if (autoKey == AutoKeyMode.Off || track.TryGetKey(frame, out _)) return null;
            duplicate = autoKey == AutoKeyMode.Duplicate;
        }
        var cel = new RasterCel(doc.NewCelId(), duplicate ? shown!.Grid.Clone() : new Imaging.SparseTileGrid());
        var keys = CopyKeys(track);
        keys[frame] = cel.Id;
        return new TrackEditCommand(doc, layer, duplicate ? "Duplicate drawing" : "New drawing", keys, cel, frame);
    }

    /// <summary>
    /// New empty drawing (or, with <paramref name="duplicate"/>, a copy of the one shown at <paramref name="frame"/>,
    /// sharing its tiles copy-on-write). It never replaces a drawing: on a frame that is a held or blank exposure it
    /// is keyed at <paramref name="frame"/>; on a frame whose own key has a drawing it goes to the next frame, and
    /// if that frame has a key too, the layer's later keys move right by one to make room.
    /// See <see cref="TargetFrame"/> for where it went. Null when duplicating a frame that shows nothing.
    /// </summary>
    public static TrackEditCommand? NewDrawing(Document doc, RasterLayer layer, int frame, bool duplicate)
    {
        if (frame < 0) return null;
        var track = layer.Track;
        var source = track.CelAt(frame);
        if (duplicate && source is null) return null;

        var keys = CopyKeys(track);
        int target = frame;
        if (track.TryGetKey(frame, out var here) && here is not null)
        {
            target = frame + 1;
            if (keys.ContainsKey(target)) keys = Shifted(keys, target, +1);
        }
        var cel = new RasterCel(doc.NewCelId(), duplicate ? source!.Grid.Clone() : new Imaging.SparseTileGrid());
        keys[target] = cel.Id;
        return new TrackEditCommand(doc, layer, duplicate ? "Duplicate drawing" : "New drawing", keys, cel, target);
    }

    /// <summary>Removes the key at <paramref name="frame"/> (the previous exposure then holds over it). Null if there is none.</summary>
    public static TrackEditCommand? RemoveKey(Document doc, RasterLayer layer, int frame)
    {
        if (!layer.Track.TryGetKey(frame, out _)) return null;
        var keys = CopyKeys(layer.Track);
        keys.Remove(frame);
        return new TrackEditCommand(doc, layer, "Remove key", keys, null, frame);
    }

    /// <summary>
    /// Inserts one frame after <paramref name="frame"/> on this layer only: the exposure shown there holds one
    /// frame longer and the layer's later keys move right. Null when no later key exists (the last exposure already
    /// holds to the end).
    /// </summary>
    public static TrackEditCommand? InsertFrame(Document doc, RasterLayer layer, int frame)
    {
        if (frame < 0 || layer.Track.NextKeyFrame(frame) is null) return null;
        var keys = Shifted(CopyKeys(layer.Track), frame + 1, +1);
        return new TrackEditCommand(doc, layer, "Insert frame", keys, null, frame);
    }

    /// <summary>
    /// Deletes frame <paramref name="frame"/> on this layer only and slides the layer's later keys left by one.
    /// A key at <paramref name="frame"/> survives if its exposure continues on the next frame; otherwise (a
    /// one-frame exposure) it goes. Null when nothing would change.
    /// </summary>
    public static TrackEditCommand? DeleteFrame(Document doc, RasterLayer layer, int frame)
    {
        var track = layer.Track;
        if (frame < 0) return null;
        var keys = new SortedList<int, CelId?>();
        bool nextIsKey = track.TryGetKey(frame + 1, out _);
        foreach (var (f, c) in track.Keys)
        {
            if (f < frame) keys.Add(f, c);
            else if (f == frame) { if (!nextIsKey) keys.Add(f, c); }
            else keys.Add(f - 1, c);
        }
        if (SameKeys(keys, track)) return null;
        return new TrackEditCommand(doc, layer, "Delete frame", keys, null, frame);
    }
}

/// <summary>Changes the document's frame rate and/or length (end frame). Keys past the end stay but don't play.</summary>
public sealed class SetTimingCommand : IMergeableCommand
{
    private readonly Document _doc;
    private readonly (int Fps, int FrameCount) _before;
    private (int Fps, int FrameCount) _after;

    public SetTimingCommand(Document doc, int fps, int frameCount)
    {
        if (fps <= 0) throw new ArgumentOutOfRangeException(nameof(fps));
        if (frameCount <= 0) throw new ArgumentOutOfRangeException(nameof(frameCount));
        _doc = doc;
        _before = (doc.Fps, doc.FrameCount);
        _after = (fps, frameCount);
    }

    public string Name => _after.Fps != _before.Fps && _after.FrameCount == _before.FrameCount ? "Frame rate" :
        _after.Fps == _before.Fps ? "Animation length" : "Timing";
    public long MemoryBytes => 0;

    public void Do() => Set(_after);
    public void Undo() => Set(_before);

    /// <summary>Consecutive timing edits (spin-box clicks) fold into one undo step.</summary>
    public bool TryMerge(ICommand next)
    {
        if (next is not SetTimingCommand n || !ReferenceEquals(n._doc, _doc)) return false;
        _after = n._after;
        return true;
    }

    private void Set((int Fps, int FrameCount) t)
    {
        _doc.Fps = t.Fps;
        _doc.FrameCount = t.FrameCount;
        _doc.RaiseTimelineChanged(null);
    }
}
