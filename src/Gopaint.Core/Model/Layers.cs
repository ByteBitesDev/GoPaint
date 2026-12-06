using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>Identifies a layer. Unique within a <see cref="Document"/>.</summary>
public readonly record struct LayerId(int Value);

/// <summary>The user-editable settings of a layer, as one value (for <see cref="SetLayerPropertiesCommand"/>).</summary>
public readonly record struct LayerProperties(
    string Name, bool Visible, float Opacity, BlendMode BlendMode, bool AlphaLock, bool ClipToBelow);

/// <summary>Base for all layer kinds: raster and group now; vector layers (Tier 2) derive from this too.</summary>
public abstract class Layer
{
    protected Layer(LayerId id, string name)
    {
        Id = id;
        Name = name;
    }

    public LayerId Id { get; }
    public string Name { get; internal set; }
    public bool Visible { get; internal set; } = true;
    public float Opacity { get; internal set; } = 1f;
    public BlendMode BlendMode { get; internal set; } = BlendMode.Normal;
    /// <summary>Painting only affects already non-transparent pixels. Always false for groups.</summary>
    public bool AlphaLock { get; internal set; }
    /// <summary>
    /// Clipped to the alpha of the nearest non-clipping layer below it <b>in the same group</b> (its base); hiding
    /// the base hides it too. The layer's own opacity and blend mode still apply against everything below.
    /// </summary>
    public bool ClipToBelow { get; internal set; }

    /// <summary>The group this layer is in, or null at the top level. Kept when the layer is removed, so undo can put it back.</summary>
    public GroupLayer? Parent { get; internal set; }

    /// <summary>Visible, and so is every group it is in.</summary>
    public bool IsVisibleInTree
    {
        get
        {
            for (Layer? l = this; l is not null; l = l.Parent)
                if (!l.Visible) return false;
            return true;
        }
    }

    /// <summary>Nesting depth: 0 at the top level.</summary>
    public int Depth
    {
        get
        {
            int d = 0;
            for (var p = Parent; p is not null; p = p.Parent) d++;
            return d;
        }
    }

    /// <summary>True when <paramref name="group"/> is this layer's parent, grandparent, ….</summary>
    public bool IsInside(GroupLayer group)
    {
        for (var p = Parent; p is not null; p = p.Parent)
            if (ReferenceEquals(p, group)) return true;
        return false;
    }

    public LayerProperties Properties => new(Name, Visible, Opacity, BlendMode, AlphaLock, ClipToBelow);

    /// <summary>What <paramref name="p"/> becomes on this kind of layer (e.g. groups have no alpha lock).</summary>
    public virtual LayerProperties Sanitize(LayerProperties p) =>
        p with { Opacity = Math.Clamp(p.Opacity, 0f, 1f) };

    internal void Apply(LayerProperties p)
    {
        p = Sanitize(p);
        Name = p.Name;
        Visible = p.Visible;
        Opacity = p.Opacity;
        BlendMode = p.BlendMode;
        AlphaLock = p.AlphaLock;
        ClipToBelow = p.ClipToBelow;
    }
}

/// <summary>A pixel layer whose drawings live in a cel-decoupled <see cref="Track{TCel}"/>.</summary>
public sealed class RasterLayer : Layer
{
    internal RasterLayer(LayerId id, string name) : base(id, name) { }

    public Track<RasterCel> Track { get; } = new();

    /// <summary>Pass-through is for groups; a raster layer gets Normal instead.</summary>
    public override LayerProperties Sanitize(LayerProperties p) => base.Sanitize(p) with
    {
        BlendMode = p.BlendMode == BlendMode.PassThrough ? BlendMode.Normal : p.BlendMode,
    };
}

/// <summary>
/// A folder of layers (bottom first). With <see cref="BlendMode.PassThrough"/> (the default) its members blend
/// straight into what is below the group and the group's opacity fades that result; any other blend mode
/// <i>isolates</i> the group: its members are composited on their own, then blended as one layer. Clipping
/// inside a group only looks for a base among the group's own members.
/// </summary>
public sealed class GroupLayer : Layer
{
    internal GroupLayer(LayerId id, string name) : base(id, name) => BlendMode = BlendMode.PassThrough;

    internal readonly List<Layer> ChildList = new();

    /// <summary>Members, bottom first.</summary>
    public IReadOnlyList<Layer> Children => ChildList;

    public bool IsPassThrough => BlendMode == BlendMode.PassThrough;

    /// <summary>
    /// Folded in the layer panel and timeline. View state: saved in the file, but changing it isn't an edit (no undo
    /// step, doesn't mark the document unsaved).
    /// </summary>
    public bool Collapsed { get; set; }

    /// <summary>Every layer inside, at any depth, in stack order (bottom first; a group after its members).</summary>
    public IEnumerable<Layer> Descendants
    {
        get
        {
            foreach (var child in ChildList)
            {
                if (child is GroupLayer g)
                    foreach (var d in g.Descendants) yield return d;
                yield return child;
            }
        }
    }

    public override LayerProperties Sanitize(LayerProperties p) => base.Sanitize(p) with { AlphaLock = false };
}

/// <summary>
/// Footage on the timeline (rotoscoping): an embedded <see cref="Media.VideoClip"/> starting at
/// <see cref="StartFrame"/>. Composited and exported like any layer, but never painted on; fill borders ignore it.
/// </summary>
public sealed class VideoLayer : Layer
{
    internal VideoLayer(LayerId id, string name, Media.VideoClip clip, int startFrame) : base(id, name)
    {
        Clip = clip;
        StartFrame = startFrame;
    }

    /// <summary>Replaced (never mutated) when the canvas is resized, to keep the footage where it was.</summary>
    public Media.VideoClip Clip { get; internal set; }
    public int StartFrame { get; internal set; }
    /// <summary>First document frame after the clip.</summary>
    public int EndFrame => StartFrame + Clip.Span;

    /// <summary>The clip frame shown at document frame <paramref name="frame"/>, or null outside the clip.</summary>
    public int? ClipFrameAt(int frame)
    {
        int relative = frame - StartFrame;
        if (relative < 0) return null;
        int index = relative / Clip.Step;
        return index < Clip.FrameCount ? index : null;
    }

    public override LayerProperties Sanitize(LayerProperties p) => base.Sanitize(p) with
    {
        AlphaLock = false,
        BlendMode = p.BlendMode == BlendMode.PassThrough ? BlendMode.Normal : p.BlendMode,
    };
}
