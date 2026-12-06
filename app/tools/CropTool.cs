using System;
using System.Linq;
using Godot;
using CursorShape = Godot.Control.CursorShape;
using Gopaint.Core.Imaging;

namespace Gopaint.App.Tools;

/// <summary>
/// The Crop tool: drag a rectangle (it may reach past the canvas to grow it), adjust it with the handles or drag it
/// inside, then Enter / double-click / Apply crops every layer and frame to it (Esc cancels). Shift or a ratio preset
/// keeps the aspect ratio. Outside the rectangle is dimmed; thirds guides help composing. Waits as the
/// <see cref="AppState.PendingEdit"/> while a rectangle exists.
/// </summary>
public sealed class CropTool : IEditSession
{
    private const float HandleRadius = 9f;

    private readonly AppState _app;
    private PixelRect? _rect;
    private TransformHit _dragging;
    private D2 _startMouse;
    private PixelRect _startRect;

    public CropTool(AppState app) => _app = app;

    /// <summary>Raised when the rectangle changes (the tool bar shows its numbers).</summary>
    public event Action? Changed;

    public PixelRect? Rect => _rect;
    public bool IsDragging => _dragging != TransformHit.None;

    /// <summary>Width ÷ height to keep (0 = free).</summary>
    public double Ratio { get; private set; }

    public bool HasChanges => _rect is { } r && _app.Document is { } doc && r != doc.Bounds;

    public void Apply()
    {
        var r = _rect;
        End();
        if (r is { } rect && _app.Document is { } doc && rect != doc.Bounds) _app.ResizeCanvas(rect, "Crop");
    }

    public void Cancel() => End();

    private void End()
    {
        _rect = null;
        _dragging = TransformHit.None;
        Changed?.Invoke();
    }

    public void SetRatio(double ratio)
    {
        Ratio = Math.Max(0, ratio);
        if (_rect is { } r && Ratio > 0)
        {
            // Keep the area's centre and width; fit the height.
            int h = Math.Max(1, (int)Math.Round(r.Width / Ratio));
            Set(new PixelRect(r.X, r.Y + (r.Height - h) / 2, r.Width, h));
        }
    }

    /// <summary>Sets the rectangle from the tool bar's fields (starts the session if needed).</summary>
    public void Set(PixelRect rect)
    {
        if (rect.IsEmpty || _app.Document is null) return;
        rect = new PixelRect(rect.X, rect.Y, Math.Min(rect.Width, Gopaint.Core.Model.ResizeCanvasCommand.MaxSide),
            Math.Min(rect.Height, Gopaint.Core.Model.ResizeCanvasCommand.MaxSide));
        _rect = rect;
        _app.BeginEdit(this);
        Changed?.Invoke();
    }

    // ---------------------------------------------------------------- canvas interaction

    private Vector2[] ScreenCorners(PixelRect r, Transform2D view) => new[]
    {
        view * new Vector2(r.X, r.Y), view * new Vector2(r.Right, r.Y), view * new Vector2(r.Right, r.Bottom), view * new Vector2(r.X, r.Bottom),
    };

    public TransformHit HitTest(Vector2 local, Transform2D view)
    {
        if (_rect is not { } r) return TransformHit.Outside;
        var s = ScreenCorners(r, view);
        for (int i = 0; i < 4; i++)
            if (local.DistanceTo(s[i]) <= HandleRadius) return TransformHit.Corner0 + i;
        for (int i = 0; i < 4; i++)
            if (local.DistanceTo((s[i] + s[(i + 1) % 4]) / 2) <= HandleRadius) return TransformHit.Edge0 + i;
        return Geometry2D.IsPointInPolygon(local, s) ? TransformHit.Inside : TransformHit.Outside;
    }

    public CursorShape CursorFor(TransformHit hit) => hit switch
    {
        TransformHit.Inside => CursorShape.Move,
        TransformHit.Corner0 or TransformHit.Corner2 => CursorShape.Fdiagsize,
        TransformHit.Corner1 or TransformHit.Corner3 => CursorShape.Bdiagsize,
        TransformHit.Edge0 or TransformHit.Edge2 => CursorShape.Vsize,
        TransformHit.Edge1 or TransformHit.Edge3 => CursorShape.Hsize,
        _ => CursorShape.Cross,
    };

    public void BeginDrag(Vector2 local, Transform2D view, Vector2 doc)
    {
        _dragging = HitTest(local, view);
        _startMouse = D2.From(doc);
        if (_dragging == TransformHit.Outside)
        {
            // A new rectangle from the press point; it grows as the pen moves (until then it is one pixel).
            var p = _startMouse.Rounded;
            _startRect = new PixelRect((int)p.X, (int)p.Y, 0, 0);
        }
        else _startRect = _rect!.Value;
        _app.BeginEdit(this);
    }

    public void DragTo(Vector2 doc, bool shift)
    {
        if (_dragging == TransformHit.None) return;
        var m = D2.From(doc).Rounded;
        var d = m - _startMouse.Rounded;
        var r = _startRect;
        // A preset ratio always holds; Shift holds the current one (a square for a new rectangle).
        double ratio = Ratio;
        if (ratio == 0 && shift)
            ratio = _dragging == TransformHit.Outside ? 1 : r.Height > 0 ? (double)r.Width / r.Height : 0;
        PixelRect next;
        switch (_dragging)
        {
            case TransformHit.Inside:
                next = new PixelRect(r.X + (int)d.X, r.Y + (int)d.Y, r.Width, r.Height);
                break;
            case TransformHit.Outside:
                next = FromAnchor(r.X, r.Y, (int)m.X, (int)m.Y, ratio);
                break;
            case >= TransformHit.Corner0 and <= TransformHit.Corner3:
            {
                int i = _dragging - TransformHit.Corner0;
                int ax = i is 0 or 3 ? r.Right : r.X, ay = i is 0 or 1 ? r.Bottom : r.Y;
                next = FromAnchor(ax, ay, (int)m.X, (int)m.Y, ratio);
                break;
            }
            default:
            {
                int i = _dragging - TransformHit.Edge0;
                int left = r.X, top = r.Y, right = r.Right, bottom = r.Bottom;
                if (i == 0) top = Math.Min((int)m.Y, bottom - 1);
                if (i == 2) bottom = Math.Max((int)m.Y, top + 1);
                if (i == 3) left = Math.Min((int)m.X, right - 1);
                if (i == 1) right = Math.Max((int)m.X, left + 1);
                next = PixelRect.FromEdges(left, top, right, bottom);
                if (ratio > 0)
                {
                    // Fit the other side, centred.
                    if (i % 2 == 0)
                    {
                        int w = Math.Max(1, (int)Math.Round(next.Height * ratio));
                        next = new PixelRect(r.X + (r.Width - w) / 2, next.Y, w, next.Height);
                    }
                    else
                    {
                        int h = Math.Max(1, (int)Math.Round(next.Width / ratio));
                        next = new PixelRect(next.X, r.Y + (r.Height - h) / 2, next.Width, h);
                    }
                }
                break;
            }
        }
        if (next.IsEmpty) return;
        _rect = next;
        Changed?.Invoke();
    }

    /// <summary>Rectangle from a fixed corner to the mouse, optionally held at <paramref name="ratio"/> (w / h).</summary>
    private static PixelRect FromAnchor(int ax, int ay, int mx, int my, double ratio)
    {
        int w = Math.Abs(mx - ax), h = Math.Abs(my - ay);
        if (ratio > 0)
        {
            if (h == 0 || (double)w / h > ratio) h = (int)Math.Round(w / ratio);
            else w = (int)Math.Round(h * ratio);
        }
        w = Math.Max(1, w);
        h = Math.Max(1, h);
        int x = mx < ax ? ax - w : ax, y = my < ay ? ay - h : ay;
        return new PixelRect(x, y, w, h);
    }

    public void EndDrag()
    {
        _dragging = TransformHit.None;
        if (_rect is null) _app.FinishPending(apply: false); // a click without a drag: nothing to crop
    }

    // ---------------------------------------------------------------- overlay

    public void DrawOverlay(Rid item, Transform2D view)
    {
        if (_rect is not { } r || _app.Document is not { } doc) return;
        // Dim the canvas outside the crop: four bands around it, clipped to the canvas.
        var canvas = doc.Bounds;
        var shade = new Color(0, 0, 0, 0.55f);
        foreach (var band in new[]
        {
            PixelRect.FromEdges(canvas.X, canvas.Y, canvas.Right, r.Y),
            PixelRect.FromEdges(canvas.X, r.Bottom, canvas.Right, canvas.Bottom),
            PixelRect.FromEdges(canvas.X, Math.Max(r.Y, canvas.Y), r.X, Math.Min(r.Bottom, canvas.Bottom)),
            PixelRect.FromEdges(r.Right, Math.Max(r.Y, canvas.Y), canvas.Right, Math.Min(r.Bottom, canvas.Bottom)),
        })
        {
            var b = band.Intersect(canvas);
            if (!b.IsEmpty) Overlay.Fill(item, ScreenCorners(b, view), shade);
        }
        var s = ScreenCorners(r, view);
        for (int k = 1; k <= 2; k++)
        {
            float f = k / 3f;
            Overlay.Line(item, new[] { s[0].Lerp(s[1], f), s[3].Lerp(s[2], f) }, 0.35f);
            Overlay.Line(item, new[] { s[0].Lerp(s[3], f), s[1].Lerp(s[2], f) }, 0.35f);
        }
        Overlay.Line(item, s.Append(s[0]).ToArray());
        for (int i = 0; i < 4; i++)
        {
            Overlay.Handle(item, s[i], square: true);
            Overlay.Handle(item, (s[i] + s[(i + 1) % 4]) / 2, square: false);
        }
    }
}
