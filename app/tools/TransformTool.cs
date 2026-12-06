using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using CursorShape = Godot.Control.CursorShape;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.App.Tools;

/// <summary>A point in document pixels, in double precision (so whole-pixel moves stay exact).</summary>
public readonly record struct D2(double X, double Y)
{
    public static D2 operator +(D2 a, D2 b) => new(a.X + b.X, a.Y + b.Y);
    public static D2 operator -(D2 a, D2 b) => new(a.X - b.X, a.Y - b.Y);
    public static D2 operator *(D2 a, double k) => new(a.X * k, a.Y * k);
    public double Length => Math.Sqrt(X * X + Y * Y);
    public double Dot(D2 o) => X * o.X + Y * o.Y;
    public double Cross(D2 o) => X * o.Y - Y * o.X;
    public D2 Normalized => Length < 1e-12 ? new D2(1, 0) : this * (1 / Length);
    public D2 Rounded => new(Math.Round(X), Math.Round(Y));
    public Vector2 ToVector2() => new((float)X, (float)Y);
    public static D2 From(Vector2 v) => new(v.X, v.Y);
}

public enum TransformMode
{
    /// <summary>Move, scale, rotate and skew (the box stays a parallelogram).</summary>
    Free,
    /// <summary>Each corner moves on its own.</summary>
    Perspective,
}

/// <summary>Handle on the box, or the regions around it.</summary>
public enum TransformHit { None, Inside, Outside, Corner0, Corner1, Corner2, Corner3, Edge0, Edge1, Edge2, Edge3 }

/// <summary>
/// The Transform tool (Krita-style free transform): a box around the selected layers' content (the drawings at the
/// current frame, or every drawing with "All drawings") with corner / edge handles. Drag inside to move (whole pixels),
/// outside to rotate (Shift: 15° steps), a corner to scale (Shift: keep the aspect ratio, Alt: from the centre), an
/// edge to stretch one way, Ctrl+edge to skew; in Perspective mode corners move freely. The box is four corners
/// (<see cref="Quad"/>) mapped from the content rectangle by <see cref="Projective.FromQuad"/>. The result previews
/// live (<see cref="TransformPreview"/>) and waits as the <see cref="AppState.PendingEdit"/> until applied.
/// </summary>
public sealed class TransformTool : IEditSession
{
    private const float HandleRadius = 9f;

    private readonly AppState _app;
    private readonly TransformPreview _preview;
    private List<(RasterLayer Layer, RasterCel Cel)> _targets = new();
    private PixelRect _source;
    private D2[] _quad = Array.Empty<D2>();
    private D2[] _startQuad = Array.Empty<D2>();
    private D2 _startMouse;
    private TransformHit _dragging;
    private bool _allDrawings;

    public TransformTool(AppState app, IPreviewHost host)
    {
        _app = app;
        _preview = new TransformPreview(host);
    }

    /// <summary>Raised when the box changes (the tool bar shows its numbers).</summary>
    public event Action? Changed;

    public bool IsActive => _targets.Count > 0;
    public bool IsDragging => _dragging != TransformHit.None;
    public TransformMode Mode { get; private set; } = TransformMode.Free;
    public PixelRect Source => _source;
    public IReadOnlyList<D2> Quad => _quad;

    public Projective Map => IsActive && IsConvex(_quad)
        ? Projective.FromQuad(_source.X, _source.Y, _source.Width, _source.Height,
            (_quad[0].X, _quad[0].Y), (_quad[1].X, _quad[1].Y), (_quad[2].X, _quad[2].Y), (_quad[3].X, _quad[3].Y))
        : Projective.Identity;

    public bool HasChanges => IsActive && !Map.IsIdentity;

    // ---------------------------------------------------------------- session

    /// <summary>Starts a session on the current selection (a no-op when one is running). False when there's nothing to transform.</summary>
    public bool TryStart()
    {
        if (IsActive) return true;
        if (_app.Document is not { } doc || _app.IsStroking || _app.IsPlaying) return false;
        var targets = _app.TransformTargets();
        var bounds = TransformCelsCommand.Bounds(targets);
        if (bounds.IsEmpty) return false;
        _targets = targets;
        _allDrawings = _app.TransformAllDrawings;
        _source = bounds;
        _quad = Corners(bounds);
        Mode = TransformMode.Free;
        _preview.Start(doc, ShownCels(doc));
        _app.BeginEdit(this);
        Changed?.Invoke();
        return true;
    }

    /// <summary>"All drawings" was switched: same transform, new targets (and so a new box).</summary>
    public void Retarget()
    {
        if (!IsActive || _app.Document is not { } doc || _allDrawings == _app.TransformAllDrawings) return;
        var map = Map;
        var targets = _app.TransformTargets();
        var bounds = TransformCelsCommand.Bounds(targets);
        if (bounds.IsEmpty) return;
        _targets = targets;
        _allDrawings = _app.TransformAllDrawings;
        _source = bounds;
        _quad = Corners(bounds).Select(p => { var (x, y) = map.Apply(p.X, p.Y); return new D2(x, y); }).ToArray();
        _preview.Start(doc, ShownCels(doc));
        Update();
    }

    /// <summary>The filter changed: preview again with it.</summary>
    public void Refilter()
    {
        if (IsActive) Update();
    }

    public void Apply()
    {
        if (!IsActive || _app.Document is not { } doc) { End(refresh: true); return; }
        var map = Map;
        var filter = _app.TransformFilter;
        var ready = _preview.ResultFor(map, filter);
        var targets = _targets;
        // The preview is exactly what the command commits: when it is up to date, the command's own tile refresh
        // covers every changed tile, so skip re-showing the old pixels in between.
        End(refresh: ready is null);
        if (TransformCelsCommand.Create(doc, targets, map, filter, Mode == TransformMode.Perspective ? "Perspective" : "Transform", ready) is { } command)
            _app.Execute(command);
    }

    public void Cancel() => End(refresh: true);

    private void End(bool refresh)
    {
        _preview.Clear(refresh);
        _targets = new();
        _quad = Array.Empty<D2>();
        _dragging = TransformHit.None;
        Changed?.Invoke();
    }

    private IEnumerable<RasterCel> ShownCels(Document doc)
    {
        int frame = _app.CurrentFrame;
        return _targets.Where(t => ReferenceEquals(t.Layer.Track.CelAt(frame), t.Cel)).Select(t => t.Cel);
    }

    private void Update()
    {
        if (!IsActive) return;
        _preview.Request(Map, _app.TransformFilter);
        Changed?.Invoke();
    }

    private static D2[] Corners(PixelRect r) =>
        new[] { new D2(r.X, r.Y), new D2(r.Right, r.Y), new D2(r.Right, r.Bottom), new D2(r.X, r.Bottom) };

    // ---------------------------------------------------------------- buttons and fields

    public void SetMode(TransformMode mode)
    {
        if (mode == Mode) return;
        Mode = mode;
        // Back to free: keep the parallelogram through corners 0, 1 and 3.
        if (mode == TransformMode.Free && IsActive) _quad[2] = _quad[1] + _quad[3] - _quad[0];
        Update();
    }

    /// <summary>Mirrors the box in its own frame (left↔right or top↔bottom): lossless on an unrotated box.</summary>
    public void Mirror(bool horizontal)
    {
        if (!IsActive) return;
        var q = _quad;
        _quad = horizontal ? new[] { q[1], q[0], q[3], q[2] } : new[] { q[3], q[2], q[1], q[0] };
        Update();
    }

    /// <summary>Turns the box a quarter about its centre rounded to a pixel corner (lossless when nothing else changed).</summary>
    public void Rotate90(bool clockwise)
    {
        if (!IsActive) return;
        var c = Centre.Rounded;
        _quad = _quad.Select(p =>
        {
            var d = p - c;
            return c + (clockwise ? new D2(-d.Y, d.X) : new D2(d.Y, -d.X));
        }).ToArray();
        Update();
    }

    public void Nudge(int dx, int dy)
    {
        if (!IsActive) return;
        _quad = _quad.Select(p => p + new D2(dx, dy)).ToArray();
        Update();
    }

    public D2 Centre => IsActive ? (_quad[0] + _quad[1] + _quad[2] + _quad[3]) * 0.25 : default;

    /// <summary>Top-left of the box's bounding rectangle.</summary>
    public D2 Position => IsActive ? new D2(_quad.Min(p => p.X), _quad.Min(p => p.Y)) : default;
    /// <summary>Width and height as a fraction of the content's (along the box's own sides).</summary>
    public double ScaleX => IsActive ? (_quad[1] - _quad[0]).Length / _source.Width : 1;
    public double ScaleY => IsActive ? (_quad[3] - _quad[0]).Length / _source.Height : 1;
    /// <summary>Rotation of the box's top side, degrees clockwise.</summary>
    public double AngleDegrees => IsActive ? Math.Atan2(_quad[1].Y - _quad[0].Y, _quad[1].X - _quad[0].X) * 180 / Math.PI : 0;

    public void SetPosition(double x, double y)
    {
        if (!IsActive) return;
        var d = new D2(x, y) - Position;
        _quad = _quad.Select(p => p + d).ToArray();
        Update();
    }

    /// <summary>Rebuilds the box from scale and angle about its centre (drops skew and perspective).</summary>
    public void SetScaleAngle(double scaleX, double scaleY, double degrees)
    {
        if (!IsActive || Math.Abs(scaleX) < 1e-4 || Math.Abs(scaleY) < 1e-4) return;
        var c = Centre;
        double w = _source.Width * scaleX / 2, h = _source.Height * scaleY / 2;
        double a = degrees * Math.PI / 180, cos = Math.Cos(a), sin = Math.Sin(a);
        if (Math.Abs(cos) < 1e-12) cos = 0;
        if (Math.Abs(sin) < 1e-12) sin = 0;
        D2 R(double x, double y) => c + new D2(x * cos - y * sin, x * sin + y * cos);
        var quad = new[] { R(-w, -h), R(w, -h), R(w, h), R(-w, h) };
        if (!IsConvex(quad)) return;
        _quad = quad;
        Update();
    }

    // ---------------------------------------------------------------- canvas interaction

    /// <summary>What is under the control-local point (handles are measured on screen so they don't shrink with zoom).</summary>
    public TransformHit HitTest(Vector2 local, Transform2D view)
    {
        if (!IsActive) return TransformHit.None;
        var screen = _quad.Select(p => view * p.ToVector2()).ToArray();
        for (int i = 0; i < 4; i++)
            if (local.DistanceTo(screen[i]) <= HandleRadius) return TransformHit.Corner0 + i;
        for (int i = 0; i < 4; i++)
            if (local.DistanceTo((screen[i] + screen[(i + 1) % 4]) / 2) <= HandleRadius) return TransformHit.Edge0 + i;
        return Geometry2D.IsPointInPolygon(local, screen) ? TransformHit.Inside : TransformHit.Outside;
    }

    public CursorShape CursorFor(TransformHit hit, Transform2D view)
    {
        switch (hit)
        {
            case TransformHit.Inside: return CursorShape.Move;
            case TransformHit.Outside: return CursorShape.PointingHand; // rotate
            case TransformHit.None: return CursorShape.Arrow;
        }
        // Direction of the handle from the centre, on screen.
        var c = view * Centre.ToVector2();
        var screen = _quad.Select(p => view * p.ToVector2()).ToArray();
        int i = hit >= TransformHit.Edge0 ? hit - TransformHit.Edge0 : hit - TransformHit.Corner0;
        var at = hit >= TransformHit.Edge0 ? (screen[i] + screen[(i + 1) % 4]) / 2 : screen[i];
        float angle = Mathf.PosMod(Mathf.RadToDeg((at - c).Angle()), 180f);
        return angle switch
        {
            < 22.5f or >= 157.5f => CursorShape.Hsize,
            < 67.5f => CursorShape.Fdiagsize,
            < 112.5f => CursorShape.Vsize,
            _ => CursorShape.Bdiagsize,
        };
    }

    public bool BeginDrag(Vector2 local, Transform2D view, Vector2 doc)
    {
        if (!TryStart()) return false;
        _dragging = HitTest(local, view);
        if (_dragging == TransformHit.None) return false;
        _startQuad = (D2[])_quad.Clone();
        _startMouse = D2.From(doc);
        return true;
    }

    public void DragTo(Vector2 doc, bool shift, bool ctrl, bool alt)
    {
        if (!IsActive || _dragging == TransformHit.None) return;
        var m = D2.From(doc);
        var delta = m - _startMouse;
        var q = _startQuad;
        D2[] next;
        switch (_dragging)
        {
            case TransformHit.Inside:
                var move = delta.Rounded;
                next = q.Select(p => p + move).ToArray();
                break;
            case TransformHit.Outside:
            {
                var c = (q[0] + q[1] + q[2] + q[3]) * 0.25;
                double a = Math.Atan2(m.Y - c.Y, m.X - c.X) - Math.Atan2(_startMouse.Y - c.Y, _startMouse.X - c.X);
                if (shift) a = Math.Round(a / (Math.PI / 12)) * (Math.PI / 12);
                double cos = Math.Cos(a), sin = Math.Sin(a);
                next = q.Select(p => { var d = p - c; return c + new D2(d.X * cos - d.Y * sin, d.X * sin + d.Y * cos); }).ToArray();
                break;
            }
            default:
                bool corner = _dragging <= TransformHit.Corner3;
                int i = corner ? _dragging - TransformHit.Corner0 : _dragging - TransformHit.Edge0;
                if (Mode == TransformMode.Perspective)
                {
                    next = (D2[])q.Clone();
                    next[i] = q[i] + delta;
                    if (!corner) next[(i + 1) % 4] = q[(i + 1) % 4] + delta;
                }
                else if (!corner && ctrl) next = Skew(q, i, delta);
                else next = Scale(q, corner, i, m, keepAspect: shift && corner, fromCentre: alt);
                break;
        }
        if (!IsConvex(next)) return;
        _quad = next;
        Update();
    }

    public void EndDrag() => _dragging = TransformHit.None;

    // Unit coordinates of the corners and edge midpoints in the box's own frame: P(s, t) = q0 + s·u + t·v.
    private static readonly D2[] CornerUnits = { new(0, 0), new(1, 0), new(1, 1), new(0, 1) };
    private static readonly D2[] EdgeUnits = { new(0.5, 0), new(1, 0.5), new(0.5, 1), new(0, 0.5) };

    private static D2[] Scale(D2[] q, bool corner, int index, D2 mouse, bool keepAspect, bool fromCentre)
    {
        D2 u = q[1] - q[0], v = q[3] - q[0];
        D2 P(D2 st) => q[0] + u * st.X + v * st.Y;
        var h = corner ? CornerUnits[index] : EdgeUnits[index];
        var anchor = fromCentre ? new D2(0.5, 0.5) : new D2(1 - h.X, 1 - h.Y);
        var d = mouse - P(anchor);
        double det = u.Cross(v);
        if (Math.Abs(det) < 1e-9) return q;
        double s = d.Cross(v) / det, t = u.Cross(d) / det;
        double fx = Math.Abs(h.X - anchor.X) > 1e-9 ? s / (h.X - anchor.X) : 1;
        double fy = Math.Abs(h.Y - anchor.Y) > 1e-9 ? t / (h.Y - anchor.Y) : 1;
        if (keepAspect)
        {
            double f = Math.Max(Math.Abs(fx), Math.Abs(fy));
            fx = fx < 0 ? -f : f;
            fy = fy < 0 ? -f : f;
        }
        fx = Math.Abs(fx) < 1e-3 ? (fx < 0 ? -1e-3 : 1e-3) : fx;
        fy = Math.Abs(fy) < 1e-3 ? (fy < 0 ? -1e-3 : 1e-3) : fy;
        var origin = P(anchor);
        return CornerUnits.Select(c => origin + u * ((c.X - anchor.X) * fx) + v * ((c.Y - anchor.Y) * fy)).ToArray();
    }

    /// <summary>Slides edge <paramref name="edge"/> along itself (the box stays a parallelogram).</summary>
    private static D2[] Skew(D2[] q, int edge, D2 delta)
    {
        var next = (D2[])q.Clone();
        var along = (edge % 2 == 0 ? q[1] - q[0] : q[3] - q[0]).Normalized;
        var shift = along * delta.Dot(along);
        next[edge] = q[edge] + shift;
        next[(edge + 1) % 4] = q[(edge + 1) % 4] + shift;
        return next;
    }

    /// <summary>A usable box: corners turn the same way all round (mirrored boxes turn the other way, also fine).</summary>
    private static bool IsConvex(D2[] q)
    {
        if (q.Length != 4) return false;
        int sign = 0;
        for (int i = 0; i < 4; i++)
        {
            double cross = (q[(i + 1) % 4] - q[i]).Cross(q[(i + 2) % 4] - q[(i + 1) % 4]);
            if (Math.Abs(cross) < 1e-6) return false;
            int s = Math.Sign(cross);
            if (sign != 0 && s != sign) return false;
            sign = s;
        }
        return true;
    }

    // ---------------------------------------------------------------- overlay

    public void DrawOverlay(Rid item, Transform2D view)
    {
        if (!IsActive) return;
        var screen = _quad.Select(p => view * p.ToVector2()).ToArray();
        var loop = screen.Append(screen[0]).ToArray();
        Overlay.Line(item, loop);
        // Thirds inside the box help line things up.
        if (Mode == TransformMode.Free)
            for (int k = 1; k <= 2; k++)
            {
                float f = k / 3f;
                Overlay.Line(item, new[] { screen[0].Lerp(screen[1], f), screen[3].Lerp(screen[2], f) }, 0.25f);
                Overlay.Line(item, new[] { screen[0].Lerp(screen[3], f), screen[1].Lerp(screen[2], f) }, 0.25f);
            }
        for (int i = 0; i < 4; i++)
        {
            Overlay.Handle(item, screen[i], square: true);
            Overlay.Handle(item, (screen[i] + screen[(i + 1) % 4]) / 2, square: false);
        }
        var c = view * Centre.ToVector2();
        Overlay.Line(item, new[] { c + new Vector2(-5, 0), c + new Vector2(5, 0) });
        Overlay.Line(item, new[] { c + new Vector2(0, -5), c + new Vector2(0, 5) });
    }
}

/// <summary>Screen-space overlay drawing shared by the canvas tools: a dark halo under a light line, so it shows on any picture.</summary>
public static class Overlay
{
    public static void Line(Rid item, Vector2[] points, float alpha = 1f)
    {
        RenderingServer.CanvasItemAddPolyline(item, points, new[] { new Color(0, 0, 0, 0.6f * alpha) }, 3f, true);
        RenderingServer.CanvasItemAddPolyline(item, points, new[] { new Color(1, 1, 1, 0.95f * alpha) }, 1f, true);
    }

    public static void Handle(Rid item, Vector2 at, bool square)
    {
        float r = square ? 5f : 4f;
        RenderingServer.CanvasItemAddRect(item, new Rect2(at - new Vector2(r + 1, r + 1), new Vector2(2 * r + 2, 2 * r + 2)), new Color(0, 0, 0, 0.7f));
        RenderingServer.CanvasItemAddRect(item, new Rect2(at - new Vector2(r, r), new Vector2(2 * r, 2 * r)), square ? Colors.White : new Color(0.85f, 0.9f, 1f));
    }

    /// <summary>A filled polygon (screen points).</summary>
    public static void Fill(Rid item, Vector2[] points, Color color) =>
        RenderingServer.CanvasItemAddPolygon(item, points, new[] { color });
}
