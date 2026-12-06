using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.App.Tools;

/// <summary>
/// The Move tool: drag anywhere to slide the selected layers' content by whole pixels (lossless), arrow keys nudge by
/// one pixel (Shift: ten). Each drag or nudge is one undo step. Acts on the drawings at the current frame, or every
/// drawing with "All drawings". Pixels may go off the canvas and come back intact.
/// </summary>
public sealed class MoveTool
{
    private readonly AppState _app;
    private readonly TransformPreview _preview;
    private List<(RasterLayer Layer, RasterCel Cel)>? _targets;
    private PixelRect _bounds;
    private D2 _start;
    private (int X, int Y) _offset;

    public MoveTool(AppState app, IPreviewHost host)
    {
        _app = app;
        _preview = new TransformPreview(host);
    }

    public bool IsDragging => _targets is not null;

    /// <summary>The content's outline while dragging (document pixels), for the overlay.</summary>
    public PixelRect? MovedBounds => _targets is null ? null : new PixelRect(_bounds.X + _offset.X, _bounds.Y + _offset.Y, _bounds.Width, _bounds.Height);

    public bool Begin(Vector2 doc)
    {
        if (_app.Document is not { } d || _app.IsStroking) return false;
        _app.FinishPending();
        _app.StopPlayback();
        var targets = _app.TransformTargets();
        var bounds = TransformCelsCommand.Bounds(targets);
        if (bounds.IsEmpty) return false;
        _targets = targets;
        _bounds = bounds;
        _start = D2.From(doc);
        _offset = (0, 0);
        int frame = _app.CurrentFrame;
        _preview.Start(d, targets.Where(t => ReferenceEquals(t.Layer.Track.CelAt(frame), t.Cel)).Select(t => t.Cel));
        return true;
    }

    public void DragTo(Vector2 doc, bool constrain)
    {
        if (_targets is null) return;
        var d = (D2.From(doc) - _start).Rounded;
        if (constrain) d = Math.Abs(d.X) >= Math.Abs(d.Y) ? new D2(d.X, 0) : new D2(0, d.Y); // Shift: straight lines
        var offset = ((int)d.X, (int)d.Y);
        if (offset == _offset) return;
        _offset = offset;
        _preview.Request(Projective.Translate(offset.Item1, offset.Item2), TransformFilter.Nearest);
    }

    /// <summary>Commits the drag as one "Move" step (nothing if it ended where it started).</summary>
    public void End()
    {
        if (_targets is not { } targets || _app.Document is not { } doc) return;
        _targets = null;
        var map = Projective.Translate(_offset.X, _offset.Y);
        var ready = _preview.ResultFor(map, TransformFilter.Nearest);
        _preview.Clear(refresh: ready is null);
        if (TransformCelsCommand.Create(doc, targets, map, TransformFilter.Nearest, "Move", ready) is { } command)
            _app.Execute(command);
    }

    /// <summary>Arrow keys: moves the content at once, one undo step.</summary>
    public void Nudge(int dx, int dy)
    {
        if (_targets is not null || _app.Document is not { } doc || _app.IsStroking) return;
        _app.FinishPending();
        var targets = _app.TransformTargets();
        if (TransformCelsCommand.Create(doc, targets, Projective.Translate(dx, dy), TransformFilter.Nearest, "Move") is { } command)
            _app.Execute(command);
    }

    public void DrawOverlay(Rid item, Transform2D view)
    {
        if (MovedBounds is not { } r) return;
        var pts = new[] { new Vector2(r.X, r.Y), new Vector2(r.Right, r.Y), new Vector2(r.Right, r.Bottom), new Vector2(r.X, r.Bottom), new Vector2(r.X, r.Y) };
        Overlay.Line(item, pts.Select(p => view * p).ToArray(), 0.6f);
    }
}
