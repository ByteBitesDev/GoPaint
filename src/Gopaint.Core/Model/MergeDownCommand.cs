using Gopaint.Core.History;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>Why a layer can't be merged down (<see cref="MergeDownCommand.Check"/>).</summary>
public enum MergeDownBlocker
{
    None,
    NotInDocument,
    /// <summary>Nothing below to merge into.</summary>
    BottomLayer,
    /// <summary>The layer or the one below isn't a raster layer (e.g. a group).</summary>
    NotRaster,
    /// <summary>The layer or the one below is hidden.</summary>
    Hidden,
    /// <summary>The layer below is clipped but this one isn't: the merged layer would stay clipped and lose pixels.</summary>
    LowerClipped,
    /// <summary>Merging several layers: they aren't all in the same group.</summary>
    DifferentGroups,
}

/// <summary>
/// Merges a raster layer ("upper") into the layer directly below it in the same group ("lower"), Krita/CSP style:
/// <list type="bullet">
/// <item>The result keeps lower's settings (name, opacity, blend mode, clipping, alpha lock); upper is removed.
/// Upper's opacity and blend mode are baked against lower's pixels only, with the display kernels
/// (<see cref="Compositor.BlendRegion"/>), so when lower is the bottom layer at Normal/100% the picture is
/// bit-identical before and after. Lower's alpha lock is ignored.</item>
/// <item>Upper clipped to lower (its base): upper is masked by lower's alpha. Both clipped (same base): merged
/// unmasked and the result stays clipped. Lower clipped but upper not: unavailable. Layers clipped to upper
/// re-base onto the merged layer.</item>
/// <item>Timeline: over the union of both tracks' key frames, each distinct (upper cel, lower cel) pair becomes
/// one new cel, so cycles stay cycles. Where upper shows nothing, lower keeps its cel. Lower's cels that are no
/// longer exposed anywhere leave its library (undo puts them back).</item>
/// <item>Existing grids are never written: merged grids are new and share untouched tiles copy-on-write, so
/// older commands holding the old cels stay valid.</item>
/// </list>
/// All pixel work happens when the command is built; Do/Undo only swap references.
/// </summary>
public sealed class MergeDownCommand : ICommand
{
    private readonly Document _doc;
    private readonly GroupLayer? _parent;
    private readonly int _upperIndex;
    private readonly KeyValuePair<int, CelId?>[] _keysBefore;
    private readonly KeyValuePair<int, CelId?>[] _keysAfter;
    private readonly RasterCel[] _newCels;
    private readonly RasterCel[] _retiredCels; // lower cels exposed before the merge but not after

    public MergeDownCommand(Document doc, RasterLayer upper)
    {
        var blocker = Check(doc, upper);
        if (blocker != MergeDownBlocker.None)
            throw new InvalidOperationException($"Cannot merge '{upper.Name}' down: {blocker}.");
        _doc = doc;
        Upper = upper;
        _parent = upper.Parent;
        _upperIndex = doc.IndexOf(upper);
        Lower = (RasterLayer)doc.SiblingsOf(upper)[_upperIndex - 1];

        bool masked = upper.ClipToBelow && !Lower.ClipToBelow;
        uint opacity = CompositeLayer.ToOpacity255(upper.Opacity);
        var frames = new SortedSet<int>(upper.Track.KeyFrames);
        frames.UnionWith(Lower.Track.KeyFrames);
        var lowerKeyFrames = new HashSet<int>(Lower.Track.KeyFrames);

        var merged = new Dictionary<(CelId Upper, CelId? Lower), RasterCel>();
        var keys = new List<KeyValuePair<int, CelId?>>(frames.Count);
        long bytes = 0;
        CelId? inEffect = null;
        foreach (int frame in frames)
        {
            var u = upper.Track.CelAt(frame);
            var l = Lower.Track.CelAt(frame);
            CelId? result = l?.Id;
            if (u is not null)
            {
                if (!merged.TryGetValue((u.Id, l?.Id), out var cel))
                {
                    var grid = MergeGrids(u.Grid, l?.Grid, opacity, upper.BlendMode, masked, ref bytes);
                    merged.Add((u.Id, l?.Id), cel = new RasterCel(doc.NewCelId(), grid));
                }
                result = cel.Id;
            }
            // Keep every key lower had; add upper's key frames only where the exposure actually changes.
            if (lowerKeyFrames.Contains(frame) || result != inEffect) keys.Add(new(frame, result));
            inEffect = result;
        }

        _keysBefore = Lower.Track.Keys.ToArray();
        _keysAfter = keys.ToArray();
        _newCels = merged.Values.ToArray();
        var stillUsed = new HashSet<CelId>(_keysAfter.Where(k => k.Value is not null).Select(k => k.Value!.Value));
        _retiredCels = _keysBefore
            .Where(k => k.Value is { } id && !stillUsed.Contains(id))
            .Select(k => Lower.Track.Library[k.Value!.Value])
            .Distinct()
            .ToArray();
        MemoryBytes = bytes;
    }

    public string Name => "Merge down";
    public long MemoryBytes { get; }
    /// <summary>The layer merged away.</summary>
    public RasterLayer Upper { get; }
    /// <summary>The layer that receives the merge and stays.</summary>
    public RasterLayer Lower { get; }
    /// <summary>The cels created for the merged drawings.</summary>
    public IReadOnlyList<RasterCel> NewCels => _newCels;

    public static bool CanMerge(Document doc, Layer upper) => Check(doc, upper) == MergeDownBlocker.None;

    public static MergeDownBlocker Check(Document doc, Layer upper)
    {
        int index = doc.IndexOf(upper);
        if (index < 0) return MergeDownBlocker.NotInDocument;
        if (index == 0) return MergeDownBlocker.BottomLayer;
        var lower = doc.SiblingsOf(upper)[index - 1];
        if (upper is not RasterLayer || lower is not RasterLayer) return MergeDownBlocker.NotRaster;
        if (!upper.Visible || !lower.Visible) return MergeDownBlocker.Hidden;
        if (lower.ClipToBelow && !upper.ClipToBelow) return MergeDownBlocker.LowerClipped;
        return MergeDownBlocker.None;
    }

    public void Do()
    {
        var track = Lower.Track;
        foreach (var cel in _newCels) track.AddCel(cel);
        SetKeys(track, _keysAfter);
        foreach (var cel in _retiredCels) track.RemoveCel(cel.Id);
        _doc.RemoveLayer(_parent, _upperIndex);
        _doc.RaiseLayersChanged(Lower, LayerChangeKind.Structure);
    }

    public void Undo()
    {
        var track = Lower.Track;
        foreach (var cel in _retiredCels) track.AddCel(cel);
        SetKeys(track, _keysBefore);
        foreach (var cel in _newCels) track.RemoveCel(cel.Id);
        _doc.InsertLayer(_parent, _upperIndex, Upper);
        _doc.RaiseLayersChanged(Upper, LayerChangeKind.Structure);
    }

    private static void SetKeys(Track<RasterCel> track, KeyValuePair<int, CelId?>[] keys)
    {
        track.ClearKeys();
        foreach (var (frame, cel) in keys) track.SetKey(frame, cel);
    }

    /// <summary>
    /// Lower's tiles with upper blended over them, as a new grid. Tiles upper doesn't touch are shared with
    /// lower; a lone upper tile at full opacity is shared as is. Adds the bytes of new tiles to <paramref name="bytes"/>.
    /// </summary>
    private static SparseTileGrid MergeGrids(SparseTileGrid upper, SparseTileGrid? lower, uint opacity, BlendMode mode,
        bool masked, ref long bytes)
    {
        var result = lower?.Clone() ?? new SparseTileGrid();
        if (opacity == 0) return result;

        var coords = upper.Coords.ToArray();
        var tiles = new Tile?[coords.Length];
        var shared = new bool[coords.Length];
        Parallel.For(0, coords.Length, i =>
        {
            var src = upper.GetTile(coords[i])!;
            var below = lower?.GetTile(coords[i]);
            if (below is null)
            {
                if (masked) return;                                          // clipped to nothing
                if (opacity == 255) { tiles[i] = src; shared[i] = true; return; } // any mode over transparent == source
            }
            var tile = new Tile();
            var px = tile.WritablePixels;
            below?.Pixels.CopyTo(px);
            Compositor.BlendRegion(src.Pixels, px, Compositor.FullTile, opacity, mode,
                masked ? below!.Pixels : default, dstIsTransparent: below is null);
            tiles[i] = tile;
        });

        for (int i = 0; i < coords.Length; i++)
        {
            if (tiles[i] is not { } t) continue;
            result.SetTile(coords[i], t); // freezes; a shared upper tile becomes copy-on-write for upper too
            if (!shared[i]) bytes += Tile.PixelCount * sizeof(uint);
        }
        return result;
    }
}
