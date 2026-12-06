using Gopaint.Core.Imaging;

namespace Gopaint.Core.Model;

/// <summary>
/// Grids to show in place of some cels' own while an edit is being previewed (a transform before it is applied).
/// Read-only once handed to a compositor, which may read it from several threads.
/// </summary>
public sealed class CelOverrides : Dictionary<RasterCel, SparseTileGrid>
{
    public CelOverrides() : base(ReferenceEqualityComparer.Instance) { }
}
