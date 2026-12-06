using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.Core.IO;

/// <summary>
/// Everything a <c>.gopaint</c> file stores, captured on the thread that owns the document. Tiles are frozen and
/// shared, never copied, so capturing costs O(tiles) and the snapshot can be written on a worker thread while the
/// user keeps editing: edits replace tiles in grids, they never change a frozen tile.
/// </summary>
public sealed class DocumentSnapshot
{
    internal sealed record CelSnap(int Id, (TileCoord Coord, Tile Tile)[] Tiles);

    /// <summary>
    /// A layer; <see cref="Children"/> holds a group's members (bottom first) and is null otherwise; <see cref="Video"/>
    /// is a video layer's clip (immutable frames, shared) and <see cref="VideoStart"/> its start frame;
    /// <see cref="Collapsed"/> is a group's fold state.
    /// </summary>
    internal sealed record LayerSnap(int Id, string Kind, LayerProperties Properties, CelSnap[] Cels,
        KeyValuePair<int, CelId?>[] Keys, LayerSnap[]? Children, Media.VideoClip? Video = null, int VideoStart = 0,
        bool Collapsed = false);

    private DocumentSnapshot() { }

    internal int Width { get; private init; }
    internal int Height { get; private init; }
    internal int Fps { get; private init; }
    internal int FrameCount { get; private init; }
    internal int NextLayerId { get; private init; }
    internal int NextCelId { get; private init; }
    internal int NextAudioId { get; private init; } = 1;
    /// <summary>Bottom first.</summary>
    internal LayerSnap[] Layers { get; private init; } = Array.Empty<LayerSnap>();
    /// <summary>Copies of the audio clips (shared data, settings as captured).</summary>
    internal Media.AudioClip[] Audio { get; private init; } = Array.Empty<Media.AudioClip>();

    public static DocumentSnapshot Capture(Document doc) => new()
    {
        Width = doc.Width,
        Height = doc.Height,
        Fps = doc.Fps,
        FrameCount = doc.FrameCount,
        NextLayerId = doc.NextLayerIdValue,
        NextCelId = doc.NextCelIdValue,
        NextAudioId = doc.NextAudioIdValue,
        Layers = doc.Layers.Select(CaptureLayer).ToArray(),
        Audio = doc.AudioClips.Select(a => a.CloneShared()).ToArray(),
    };

    /// <summary>Builds the snapshot of a document being loaded (<see cref="GopaintFile"/>).</summary>
    internal static DocumentSnapshot FromParts(int width, int height, int fps, int frameCount, int nextLayerId, int nextCelId,
        int nextAudioId, LayerSnap[] layers, Media.AudioClip[] audio) => new()
    {
        Width = width, Height = height, Fps = fps, FrameCount = frameCount, NextLayerId = nextLayerId, NextCelId = nextCelId,
        NextAudioId = nextAudioId, Layers = layers, Audio = audio,
    };

    /// <summary>
    /// A separate document with the captured state, sharing the snapshot's frozen tiles (O(tiles), no pixel copies):
    /// render it on a worker thread (export) while the original keeps being edited. Same ids as the original.
    /// </summary>
    public Document ToDocument()
    {
        var doc = new Document(Width, Height, Fps, FrameCount)
        {
            NextLayerIdValue = NextLayerId, NextCelIdValue = NextCelId, NextAudioIdValue = NextAudioId,
        };
        foreach (var l in Layers) Restore(doc, null, l);
        foreach (var a in Audio) doc.InsertAudio(doc.AudioClips.Count, a.CloneShared());
        return doc;
    }

    private static void Restore(Document doc, GroupLayer? parent, LayerSnap snap)
    {
        Layer layer;
        if (snap.Video is { } clip)
        {
            var video = new VideoLayer(new LayerId(snap.Id), snap.Properties.Name, clip.CloneShared(), snap.VideoStart);
            video.Apply(snap.Properties);
            doc.InsertLayer(parent, doc.ChildrenOf(parent).Count, video);
            return;
        }
        if (snap.Children is { } children)
        {
            var group = new GroupLayer(new LayerId(snap.Id), snap.Properties.Name) { Collapsed = snap.Collapsed };
            group.Apply(snap.Properties);
            doc.InsertLayer(parent, doc.ChildrenOf(parent).Count, group);
            foreach (var c in children) Restore(doc, group, c);
            return;
        }
        var raster = new RasterLayer(new LayerId(snap.Id), snap.Properties.Name);
        raster.Apply(snap.Properties);
        foreach (var cel in snap.Cels)
        {
            var grid = new SparseTileGrid();
            foreach (var (coord, tile) in cel.Tiles) grid.SetTile(coord, tile);
            raster.Track.AddCel(new RasterCel(new CelId(cel.Id), grid));
        }
        foreach (var (frame, celId) in snap.Keys) raster.Track.SetKey(frame, celId);
        layer = raster;
        doc.InsertLayer(parent, doc.ChildrenOf(parent).Count, layer);
    }

    private static LayerSnap CaptureLayer(Layer layer) => layer switch
    {
        RasterLayer r => new LayerSnap(r.Id.Value, "raster", r.Properties,
            r.Track.Library.Values.OrderBy(c => c.Id.Value).Select(CaptureCel).ToArray(),
            r.Track.Keys.ToArray(), null),
        VideoLayer v => new LayerSnap(v.Id.Value, "video", v.Properties, Array.Empty<CelSnap>(),
            Array.Empty<KeyValuePair<int, CelId?>>(), null, v.Clip, v.StartFrame),
        GroupLayer g => new LayerSnap(g.Id.Value, "group", g.Properties, Array.Empty<CelSnap>(),
            Array.Empty<KeyValuePair<int, CelId?>>(), g.Children.Select(CaptureLayer).ToArray(), Collapsed: g.Collapsed),
        _ => throw new NotSupportedException($"Layer kind {layer.GetType().Name} can't be saved yet."),
    };

    private static CelSnap CaptureCel(RasterCel cel) =>
        new(cel.Id.Value, cel.Grid.Coords.Select(c => (c, cel.Grid.GetTile(c)!.Freeze())).ToArray());
}
