using Gopaint.Core.History;
using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>
/// Replaces a group with one raster layer holding what its members draw (Krita's "flatten group" / CSP's "merge
/// layers in folder"):
/// <list type="bullet">
/// <item>The new layer keeps the group's name, visibility, opacity, clipping and blend mode (pass-through becomes
/// Normal). Its pixels are the group's <i>content</i>: the members composited on their own over transparent
/// (<see cref="FrameCompositor.GroupContent"/>; hidden members are left out).</item>
/// <item>The picture is unchanged for an isolated group (any mode but pass-through), and for a pass-through group whose
/// members all blend Normal; otherwise members that blended into what is below the group now blend only with each
/// other (as in Krita).</item>
/// <item>Timeline: one cel per distinct combination of what the members show, keyed where that combination
/// changes (member keys, video frame steps), so holds stay holds and cycles stay cycles.</item>
/// </list>
/// All pixel work happens when the command is built; Do/Undo only swap the layers (undo puts the same group back).
/// </summary>
public sealed class FlattenGroupCommand : ICommand
{
    private readonly Document _doc;
    private readonly GroupLayer? _parent;
    private readonly int _index;

    public FlattenGroupCommand(Document doc, GroupLayer group)
    {
        if (!doc.Contains(group)) throw new ArgumentException("Group is not in the document.", nameof(group));
        _doc = doc;
        Group = group;
        _parent = group.Parent;
        _index = doc.IndexOf(group);

        var flat = new RasterLayer(doc.NewLayerId(), group.Name);
        flat.Apply(group.Properties with { AlphaLock = false });
        var cels = new Dictionary<string, CelId?>();
        string? inEffect = null;
        long bytes = 0;
        foreach (int frame in ChangeFrames(group))
        {
            string key = ExposureKey(group, frame);
            if (key == inEffect) continue;
            inEffect = key;
            if (!cels.TryGetValue(key, out var id))
            {
                var grid = FrameCompositor.GroupContent(doc, group, frame);
                if (grid.TileCount == 0) id = null;
                else
                {
                    var cel = new RasterCel(doc.NewCelId(), grid);
                    flat.Track.AddCel(cel);
                    id = cel.Id;
                    bytes += (long)grid.TileCount * Tile.PixelCount * sizeof(uint);
                }
                cels.Add(key, id);
            }
            // Frames before the first key show nothing: a leading blank needs no key.
            if (id is not null || flat.Track.KeyCount > 0) flat.Track.SetKey(frame, id);
        }
        Flat = flat;
        MemoryBytes = bytes;
    }

    public string Name => "Flatten group";
    public long MemoryBytes { get; }
    /// <summary>The group that is replaced (and put back by undo).</summary>
    public GroupLayer Group { get; }
    /// <summary>The raster layer that replaces it.</summary>
    public RasterLayer Flat { get; }

    public void Do()
    {
        _doc.RemoveLayer(_parent, _index);
        _doc.InsertLayer(_parent, _index, Flat);
        _doc.RaiseLayersChanged(Flat, LayerChangeKind.Structure);
    }

    public void Undo()
    {
        _doc.RemoveLayer(_parent, _index);
        _doc.InsertLayer(_parent, _index, Group);
        _doc.RaiseLayersChanged(Group, LayerChangeKind.Structure);
    }

    /// <summary>Frames where some member's exposure may change, ascending (frame 0 included).</summary>
    private static SortedSet<int> ChangeFrames(GroupLayer group)
    {
        var frames = new SortedSet<int> { 0 };
        foreach (var layer in group.Descendants)
        {
            if (layer is RasterLayer r) frames.UnionWith(r.Track.KeyFrames);
            else if (layer is VideoLayer v)
                for (int k = 0; k <= v.Clip.FrameCount; k++) frames.Add(v.StartFrame + k * v.Clip.Step);
        }
        return frames;
    }

    /// <summary>What every member shows at <paramref name="frame"/> (cel ids, video frame indices), as one comparable key.</summary>
    private static string ExposureKey(GroupLayer group, int frame) => string.Join(",", group.Descendants.Select(l => l switch
    {
        RasterLayer r => r.Track.CelAt(frame) is { } c ? $"c{c.Id.Value}" : "-",
        VideoLayer v => v.ClipFrameAt(frame) is { } i ? $"v{i}" : "-",
        _ => "",
    }));
}
