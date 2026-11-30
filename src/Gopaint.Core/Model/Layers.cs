using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>Identifies a layer. Unique within a <see cref="Document"/>.</summary>
public readonly record struct LayerId(int Value);

/// <summary>The user-editable settings of a layer, as one value (for <see cref="SetLayerPropertiesCommand"/>).</summary>
public readonly record struct LayerProperties(
    string Name, bool Visible, float Opacity, BlendMode BlendMode, bool AlphaLock, bool ClipToBelow);

/// <summary>Base for all layer kinds. Raster now; vector and group layers (Tier 2) derive from this.</summary>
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
    /// <summary>Painting only affects already non-transparent pixels.</summary>
    public bool AlphaLock { get; internal set; }
    /// <summary>
    /// Clipped to the alpha of the nearest non-clipping layer below (its base); hiding the base hides it too.
    /// The layer's own opacity and blend mode still apply against everything below.
    /// </summary>
    public bool ClipToBelow { get; internal set; }

    public LayerProperties Properties => new(Name, Visible, Opacity, BlendMode, AlphaLock, ClipToBelow);

    internal void Apply(LayerProperties p)
    {
        Name = p.Name;
        Visible = p.Visible;
        Opacity = Math.Clamp(p.Opacity, 0f, 1f);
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
}
