using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.App.Tools;

/// <summary>Where a transform preview is shown: the canvas swaps in the grids and re-composites the tiles.</summary>
public interface IPreviewHost
{
    /// <summary>Shows <paramref name="overrides"/> (null = the real cels) and re-composites <paramref name="dirty"/>.</summary>
    void ShowOverrides(CelOverrides? overrides, IEnumerable<TileCoord> dirty);
}

/// <summary>
/// Live preview of a <see cref="Projective"/> map on the drawings shown at the current frame (Move, Transform).
/// Resampling runs on the thread pool, latest request wins: while one runs, newer requests just replace the next map,
/// so a fast drag never queues work. Results are shown through <see cref="CelOverrides"/>, i.e. composited exactly as
/// committing them would be (blend modes, clipping, groups), and can be handed to <see cref="TransformCelsCommand"/>
/// so applying doesn't resample again.
/// </summary>
public sealed class TransformPreview
{
    private readonly IPreviewHost _host;
    private List<RasterCel> _cels = new();
    private HashSet<TileCoord> _original = new();   // tiles the real cels cover (hidden while previewing)
    private HashSet<TileCoord> _shown = new();      // tiles the shown overrides cover
    private bool _showing;
    private int _generation;
    private bool _busy;
    private (Projective Map, TransformFilter Filter)? _wanted;
    private (Projective Map, TransformFilter Filter, CelOverrides Grids)? _done;
    private PixelRect _limit;

    public TransformPreview(IPreviewHost host) => _host = host;

    /// <summary>Previews <paramref name="cels"/> (the targets on screen). Clears any previous preview.</summary>
    public void Start(Document doc, IEnumerable<RasterCel> cels)
    {
        Clear(refresh: true);
        _cels = cels.Distinct().ToList();
        _original = new HashSet<TileCoord>(_cels.SelectMany(c => c.Grid.Coords));
        _limit = TransformCelsCommand.Limit(doc);
    }

    /// <summary>Asks for <paramref name="map"/> to be shown; returns at once.</summary>
    public void Request(Projective map, TransformFilter filter)
    {
        _wanted = (map, filter);
        if (!_busy) _ = Run();
    }

    /// <summary>The finished grids for exactly this map and filter, if the latest result is it.</summary>
    public CelOverrides? ResultFor(Projective map, TransformFilter filter) =>
        _done is { } d && d.Map == map && d.Filter == filter ? d.Grids : null;

    /// <summary>
    /// Stops previewing. With <paramref name="refresh"/> the real cels are shown again at once; without, the caller
    /// is about to commit exactly the shown result, whose own tile refresh covers everything that changes.
    /// </summary>
    public void Clear(bool refresh)
    {
        _generation++;
        _wanted = null;
        _done = null;
        if (_showing)
        {
            var dirty = refresh ? _shown.Union(_original).ToList() : new List<TileCoord>();
            _host.ShowOverrides(null, dirty);
        }
        _showing = false;
        _shown = new();
        _cels = new();
        _original = new();
    }

    private async Task Run()
    {
        _busy = true;
        try
        {
            while (_wanted is { } want && !(_done is { } d && d.Map == want.Map && d.Filter == want.Filter))
            {
                int generation = _generation;
                var cels = _cels.ToArray();
                var limit = _limit;
                long t = Dev.DevStats.Start();
                var grids = await Task.Run(() =>
                {
                    var result = new SparseTileGrid[cels.Length];
                    Parallel.For(0, cels.Length, i => result[i] = GridTransform.Apply(cels[i].Grid, want.Map, want.Filter, limit, out _));
                    return result;
                });
                Dev.DevStats.Stop("transform.preview", t);
                if (generation != _generation) continue; // cleared or restarted meanwhile
                var overrides = new CelOverrides();
                for (int i = 0; i < cels.Length; i++) overrides[cels[i]] = grids[i];
                _done = (want.Map, want.Filter, overrides);
                var now = new HashSet<TileCoord>(grids.SelectMany(g => g.Coords));
                var dirty = new HashSet<TileCoord>(now);
                dirty.UnionWith(_showing ? _shown : _original);
                _shown = now;
                _showing = true;
                _host.ShowOverrides(overrides, dirty);
            }
        }
        finally { _busy = false; }
    }
}
