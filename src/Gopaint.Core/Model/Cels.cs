using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>Identifies a drawing in a track's cel library. Unique within a <see cref="Document"/>.</summary>
public readonly record struct CelId(int Value)
{
    public override string ToString() => $"cel#{Value}";
}

/// <summary>A drawing that can be exposed on a timeline. Vector cels (Tier 2) derive from this too.</summary>
public abstract class Cel
{
    protected Cel(CelId id) => Id = id;
    public CelId Id { get; }
}

/// <summary>A raster drawing: sparse premultiplied tiles in document pixel space.</summary>
public sealed class RasterCel : Cel
{
    internal RasterCel(CelId id, SparseTileGrid grid) : base(id) => Grid = grid;

    public SparseTileGrid Grid { get; }
}
