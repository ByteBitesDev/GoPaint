using System;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using Gopaint.App.Tools;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.App;

/// <summary>Dev demos for M11 (Move, Transform, Crop): real input through the canvas, results printed for checking.</summary>
public partial class Main
{
    private Vector2 DocToScreen(double x, double y) => _canvas.GetGlobalRect().Position + _canvas.ViewTransform * new Vector2((float)x, (float)y);

    /// <summary>A left-button drag in screen space from <paramref name="from"/> to <paramref name="to"/>.</summary>
    private Task DragOnCanvas(Vector2 from, Vector2 to, int steps = 30) => Stroke(t => from.Lerp(to, t), _ => 1f, steps, perFrame: 3);

    private async Task Frames(int n)
    {
        for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private async Task PressKey(Key key)
    {
        Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Pressed = true });
        await Frames(1);
        Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Pressed = false });
        await Frames(1);
    }

    /// <summary>Order-sensitive hash of a grid's pixels (tile by tile, sorted by coordinate).</summary>
    private static ulong Hash(SparseTileGrid grid)
    {
        ulong h = 1469598103934665603UL;
        foreach (var c in grid.Coords.OrderBy(c => (c.Y, c.X)))
        {
            h = (h ^ (ulong)(uint)c.X) * 1099511628211UL;
            h = (h ^ (ulong)(uint)c.Y) * 1099511628211UL;
            foreach (var p in grid.GetTile(c)!.Pixels) h = (h ^ p) * 1099511628211UL;
        }
        return h;
    }

    /// <summary>
    /// --demo-transform[=hold]: on "Shapes", the Transform tool through real drags — a corner scaled up, a rotation by
    /// dragging outside the box — applied with Enter; Perspective with a corner pulled in; then Layer → Mirror twice
    /// (must restore the pixels exactly). With <c>=hold</c> a scaled + rotated box is left pending for the screenshot.
    /// </summary>
    private async Task DemoTransform(bool hold)
    {
        var doc = _app.Document!;
        var shapes = (RasterLayer)doc.AllLayers.First(l => l.Name == "Shapes");
        _app.SetActiveLayer(shapes);
        var cel = shapes.Track.CelAt(_app.CurrentFrame)!;
        ulong original = Hash(cel.Grid);
        int steps0 = _app.History.UndoCount;
        _app.SetTool(ToolKind.Transform);
        await Frames(3);
        var t = _app.TransformSession!;
        bool started = t.IsActive && ReferenceEquals(_app.PendingEdit, t);
        var box = t.Source;

        // Corner 2 (bottom-right) out by 20%, then rotate by dragging outside the box from the right edge downwards.
        var corner = t.Quad[2];
        await DragOnCanvas(DocToScreen(corner.X, corner.Y), DocToScreen(corner.X + box.Width * 0.2, corner.Y + box.Height * 0.2));
        double scaled = t.ScaleX;
        var c = t.Centre;
        double far = Math.Max(box.Width, box.Height) * 0.75;
        await DragOnCanvas(DocToScreen(c.X + far, c.Y), DocToScreen(c.X + far * Math.Cos(0.35), c.Y + far * Math.Sin(0.35)));
        double angle = t.AngleDegrees;
        await Frames(8); // let the preview catch up
        if (hold)
        {
            GD.Print($"transform (held): started {started} · scale {scaled:0.00} · angle {angle:0.0}° · changes {t.HasChanges}");
            return;
        }
        await PressKey(Key.Enter);
        bool applied = _app.History.UndoCount == steps0 + 1 && _app.History.NextUndoName == "Transform" && Hash(cel.Grid) != original;
        await Frames(3); // a new box comes up around the result
        bool restarted = t.IsActive;
        _app.Undo();
        bool undone = Hash(cel.Grid) == original;
        await Frames(3);

        // Perspective: pull the top-left corner in.
        t.SetMode(TransformMode.Perspective);
        var tl = t.Quad[0];
        await DragOnCanvas(DocToScreen(tl.X, tl.Y), DocToScreen(tl.X + box.Width * 0.25, tl.Y + box.Height * 0.15));
        bool perspective = !t.Map.IsAffine;
        await Frames(6);
        await PressKey(Key.KpEnter);
        string perspectiveStep = _app.History.NextUndoName ?? "—";
        _app.Undo();
        await Frames(3);

        // Esc cancels without an undo step.
        t.Nudge(5, 0);
        int before = _app.History.UndoCount;
        await PressKey(Key.Escape);
        bool cancelled = _app.History.UndoCount == before && Hash(cel.Grid) == original;

        _app.SetTool(ToolKind.Brush);
        _app.TransformSelected(LayerTransform.MirrorHorizontal);
        bool mirrored = Hash(cel.Grid) != original;
        _app.TransformSelected(LayerTransform.MirrorHorizontal);
        bool flipTwice = Hash(cel.Grid) == original;
        GD.Print($"transform: started {started} · scale {scaled:0.00} · angle {angle:0.0}° · applied {applied} (+1 undo step) · " +
                 $"box again {restarted} · undo restores {undone} · perspective {perspective} → '{perspectiveStep}' · " +
                 $"Esc cancels {cancelled} · mirror changes {mirrored} · flip twice identical {flipTwice}");
    }

    /// <summary>--demo-move: drags "Shapes" 37 px right with the Move tool (one step, whole pixels), then back with arrow keys.</summary>
    private async Task DemoMove()
    {
        var doc = _app.Document!;
        var shapes = (RasterLayer)doc.AllLayers.First(l => l.Name == "Shapes");
        _app.SetActiveLayer(shapes);
        var cel = shapes.Track.CelAt(_app.CurrentFrame)!;
        ulong original = Hash(cel.Grid);
        uint probe = cel.Grid.GetPixel(700, 540);
        int steps0 = _app.History.UndoCount;
        _app.SetTool(ToolKind.Move);
        await Frames(2);
        await DragOnCanvas(DocToScreen(960, 540), DocToScreen(997, 540));
        bool moved = cel.Grid.GetPixel(737, 540) == probe && _app.History.UndoCount == steps0 + 1 && _app.History.NextUndoName == "Move";
        for (int i = 0; i < 7; i++) await PressKey(Key.Left); // 7 nudges
        Input.ParseInputEvent(new InputEventKey { Keycode = Key.Shift, Pressed = true });
        for (int i = 0; i < 3; i++)
        {
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.Left, Pressed = true, ShiftPressed = true });
            await Frames(1);
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.Left, Pressed = false, ShiftPressed = true });
            await Frames(1);
        }
        Input.ParseInputEvent(new InputEventKey { Keycode = Key.Shift, Pressed = false });
        await Frames(1);
        bool lossless = Hash(cel.Grid) == original;
        GD.Print($"move: dragged 37 px {moved} · 7 + 3×10 px of nudges back · lossless {lossless} · steps +{_app.History.UndoCount - steps0}");
        _app.SetTool(ToolKind.Brush);
    }

    /// <summary>
    /// --demo-crop[=hold]: drags a 600×400 crop from (300, 200) with the Crop tool and applies it with Enter (the picture
    /// must shift, the view must not jump), undoes it; grows the canvas by 200 px a side through Canvas size, then
    /// trims back to the content. With <c>=hold</c> the rectangle is left pending for the screenshot.
    /// </summary>
    private async Task DemoCrop(bool hold)
    {
        var doc = _app.Document!;
        int frame = _app.CurrentFrame;
        uint at300 = FrameCompositor.SamplePixel(doc, frame, 300, 200), at650 = FrameCompositor.SamplePixel(doc, frame, 650, 450);
        int w0 = doc.Width, h0 = doc.Height;
        _app.SetTool(ToolKind.Crop);
        await Frames(2);
        await DragOnCanvas(DocToScreen(300.2, 200.2), DocToScreen(900.2, 600.2));
        var rect = _app.CropSession!.Rect;
        if (hold)
        {
            GD.Print($"crop (held): rect {rect}");
            return;
        }
        var screenBefore = DocToScreen(650, 450);
        await PressKey(Key.Enter);
        var screenAfter = DocToScreen(350, 250);
        bool shifted = FrameCompositor.SamplePixel(doc, frame, 0, 0) == at300 && FrameCompositor.SamplePixel(doc, frame, 350, 250) == at650;
        string cropped = $"{doc.Width}×{doc.Height}";
        bool viewKept = screenBefore.DistanceTo(screenAfter) < 0.5f;
        _app.Undo();
        bool undone = doc.Width == w0 && doc.Height == h0 && FrameCompositor.SamplePixel(doc, frame, 650, 450) == at650;

        _app.SetTool(ToolKind.Brush);
        _app.ResizeCanvas(new PixelRect(-200, -200, w0 + 400, h0 + 400), "Canvas size");
        string grown = $"{doc.Width}×{doc.Height}";
        bool grownShifted = FrameCompositor.SamplePixel(doc, frame, 850, 650) == at650 && FrameCompositor.SamplePixel(doc, frame, 50, 50) == 0;
        _app.TrimToContent();
        bool trimmed = doc.Width == w0 && doc.Height == h0 && FrameCompositor.SamplePixel(doc, frame, 650, 450) == at650;
        GD.Print($"crop: rect {rect} → size {cropped} · pixels shifted {shifted} · view kept {viewKept} · undo restores {undone} · " +
                 $"canvas size {grown} (content moved {grownShifted}) · trim back to {doc.Width}×{doc.Height} {trimmed} · undo: {_app.History.NextUndoName}");
    }
}
