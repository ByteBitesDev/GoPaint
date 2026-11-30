using System;
using System.Globalization;
using System.Threading.Tasks;
using Godot;
using Gopaint.App.Canvas;
using Gopaint.App.Dev;
using Gopaint.Core.Painting;

namespace Gopaint.App;

/// <summary>Root of the app window. Temporary layout until the dock shell (M6): canvas view + layer panel + status bar.</summary>
public partial class Main : Control
{
    private CanvasView _canvas = null!;
    private Label _status = null!;
    private AppState _app = null!;
    private Vector2 _cursorDoc;

    public override void _Ready()
    {
        _app = AppState.Instance;
        _canvas = GetNode<CanvasView>("%CanvasView");
        _status = GetNode<Label>("%Status");

        _canvas.ViewChanged += UpdateStatus;
        _canvas.CursorMoved += pos => { _cursorDoc = pos; UpdateStatus(); };
        _app.StateChanged += UpdateStatus;

        _app.OpenDocument(DemoDocument.Create());

        // Dev aid for automated checks, e.g.:
        //   godot --path . -- --screenshot=<file.png> [--zoom=4] [--rot=30] [--demo-layers] [--demo-strokes] [--undo]
        foreach (var arg in OS.GetCmdlineUserArgs())
            if (arg.StartsWith("--screenshot=")) CallDeferred(MethodName.RunDevScript, arg["--screenshot=".Length..]);
    }

    public override void _ExitTree() => _app.StateChanged -= UpdateStatus;

    public override void _UnhandledKeyInput(InputEvent e)
    {
        if (e.IsActionPressed(Shortcuts.Undo, allowEcho: true, exactMatch: true)) _app.Undo();
        else if (e.IsActionPressed(Shortcuts.Redo, allowEcho: true, exactMatch: true)) _app.Redo();
        else if (e.IsActionPressed(Shortcuts.ToolBrush, exactMatch: true)) _app.SetTool(ToolKind.Brush);
        else if (e.IsActionPressed(Shortcuts.ToolEraser, exactMatch: true)) _app.SetTool(ToolKind.Eraser);
        else if (e.IsActionPressed(Shortcuts.BrushSmaller, allowEcho: true, exactMatch: true)) ResizeBrush(1f / 1.2f);
        else if (e.IsActionPressed(Shortcuts.BrushLarger, allowEcho: true, exactMatch: true)) ResizeBrush(1.2f);
        else if (e.IsActionPressed(Shortcuts.StabilizerCycle, exactMatch: true)) _app.CycleStabilizer();
        else if (e.IsActionPressed(Shortcuts.LayerNew, exactMatch: true)) _app.AddLayer();
        else if (e.IsActionPressed(Shortcuts.LayerDuplicate, exactMatch: true)) _app.DuplicateActiveLayer();
        else if (e.IsActionPressed(Shortcuts.LayerDelete, exactMatch: true)) _app.DeleteActiveLayer();
        else if (e.IsActionPressed(Shortcuts.LayerClip, exactMatch: true)) _app.ToggleActiveClip();
        else if (e.IsActionPressed(Shortcuts.LayerAlphaLock, exactMatch: true)) _app.ToggleActiveAlphaLock();
        else if (e.IsActionPressed(Shortcuts.LayerSelectUp, allowEcho: true, exactMatch: true)) _app.SelectLayerRelative(1);
        else if (e.IsActionPressed(Shortcuts.LayerSelectDown, allowEcho: true, exactMatch: true)) _app.SelectLayerRelative(-1);
        else if (e.IsActionPressed(Shortcuts.LayerMoveUp, allowEcho: true, exactMatch: true)) _app.MoveActiveLayer(1);
        else if (e.IsActionPressed(Shortcuts.LayerMoveDown, allowEcho: true, exactMatch: true)) _app.MoveActiveLayer(-1);
        else return;
        GetViewport().SetInputAsHandled();
    }

    private void ResizeBrush(float factor) =>
        _app.UpdateCurrentBrush(b => b with { Diameter = Mathf.Clamp(MathF.Round(b.Diameter * factor, 1), 1f, 1000f) });

    private void UpdateStatus()
    {
        var doc = _app.Document;
        var brush = _app.CurrentBrush;
        string size = doc is null ? "—" : $"{doc.Width}×{doc.Height}";
        string undo = _app.History.NextUndoName is { } n ? $"undo: {n} ({_app.History.UndoCount})" : "nothing to undo";
        _status.Text =
            $" {_app.Tool} {brush.Diameter:0.#}px · stabilizer {brush.Stabilizer} · layer {_app.ActiveLayer?.Name ?? "—"} · {undo}   |   " +
            $"{size} · {_canvas.Zoom * 100f:0.#}% · {Mathf.RadToDeg(_canvas.RotationRadians):0.#}° · " +
            $"{Mathf.FloorToInt(_cursorDoc.X)}, {Mathf.FloorToInt(_cursorDoc.Y)}   |   " +
            "B brush · E eraser · [ ] size · S stabilizer · Ctrl+Z/Ctrl+Shift+Z · Space/R/middle-drag · wheel · Home · " +
            "Ctrl+Shift+N new layer · Ctrl+J dup · Alt+[ ] select · Ctrl+[ ] move · Ctrl+Alt+G clip · / alpha lock";
    }

    // ---------------------------------------------------------------- dev automation

    private async void RunDevScript(string screenshotPath)
    {
        OS.LowProcessorUsageMode = false; // otherwise an idle app stops drawing and FramePostDraw never fires
        var args = OS.GetCmdlineUserArgs();
        bool demoStrokes = Array.IndexOf(args, "--demo-strokes") >= 0;
        foreach (var arg in args)
        {
            if (arg.StartsWith("--zoom=")) _canvas.ZoomAt(_canvas.Size / 2f, float.Parse(arg[7..], CultureInfo.InvariantCulture));
            if (arg.StartsWith("--rot=")) _canvas.RotateAround(_canvas.Size / 2f, Mathf.DegToRad(float.Parse(arg[6..], CultureInfo.InvariantCulture)));
        }

        if (Array.IndexOf(args, "--demo-layers") >= 0) await DrawDemoLayers();
        if (demoStrokes) await DrawDemoStrokes();
        if (Array.IndexOf(args, "--perf") >= 0) await RunPerfStrokes();
        if (Array.IndexOf(args, "--undo") >= 0) _app.Undo();

        for (int i = 0; i < 3; i++) await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        var err = GetViewport().GetTexture().GetImage().SavePng(screenshotPath);
        GD.Print($"screenshot {screenshotPath}: {err} · history: {_app.History.UndoCount} undo / {_app.History.RedoCount} redo");
        GetTree().Quit();
    }

    /// <summary>Feeds synthetic pen events through the real input path (viewport → CanvasView → BrushTool).</summary>
    private async Task DrawDemoStrokes()
    {
        var origin = _canvas.GetGlobalRect().Position;
        Vector2 Screen(float docX, float docY) => origin + _canvas.ViewTransform * new Vector2(docX, docY);

        // 1) Pressure-ramped S-curve with the brush.
        _app.UpdateCurrentBrush(b => b with { Diameter = 40f, Color = Gopaint.Core.Imaging.Rgba.Pack(30, 30, 60, 255) });
        await Stroke(t => Screen(200 + t * 1500, 540 + MathF.Sin(t * MathF.Tau) * 300), t => MathF.Sin(t * MathF.PI));

        // 2) Eraser cut across it (pen held inverted would do the same).
        _app.SetTool(ToolKind.Eraser);
        await Stroke(t => Screen(950, 150 + t * 800), _ => 1f);
        _app.SetTool(ToolKind.Brush);

        // 3) Stabilized wobbly line in red.
        _app.CycleStabilizer(); // Average
        _app.UpdateCurrentBrush(b => b with { Diameter = 16f, Color = Gopaint.Core.Imaging.Rgba.Pack(220, 40, 40, 255) });
        await Stroke(t => Screen(200 + t * 1500, 950 + ((int)(t * 120) % 2 == 0 ? 12 : -12)), _ => 0.8f);
    }

    /// <summary>
    /// Layer features through the real UI paths: "Shapes" switched to Multiply, a new layer clipped to it, and a
    /// wide yellow band painted on that layer — it must show only inside the discs.
    /// </summary>
    private async Task DrawDemoLayers()
    {
        var origin = _canvas.GetGlobalRect().Position;
        Vector2 Screen(float docX, float docY) => origin + _canvas.ViewTransform * new Vector2(docX, docY);

        var doc = _app.Document!;
        _app.SetActiveLayer((Gopaint.Core.Model.RasterLayer)doc.Layers[1]); // Shapes
        _app.SetLayerProperties(doc.Layers[1], p => p with { BlendMode = Gopaint.Core.Imaging.BlendMode.Multiply, Opacity = 0.8f });
        _app.AddLayer();
        _app.ToggleActiveClip();
        _app.UpdateCurrentBrush(b => b with { Diameter = 260f, Hardness = 0.7f, Color = Gopaint.Core.Imaging.Rgba.Pack(255, 210, 0, 255) });
        await Stroke(t => Screen(100 + t * 1700, 380 + t * 300), _ => 1f);
        _app.UpdateCurrentBrush(b => b with { Diameter = 40f });
    }

    /// <summary>Big brush + big eraser strokes with paint-loop timings (the "lag with large brushes" case).</summary>
    private async Task RunPerfStrokes()
    {
        var origin = _canvas.GetGlobalRect().Position;
        Vector2 Screen(float docX, float docY) => origin + _canvas.ViewTransform * new Vector2(docX, docY);

        // No warm-up stroke here on purpose: AppState's background Warmup must make the first stroke smooth.
        float size = 300f;
        foreach (var arg in OS.GetCmdlineUserArgs())
            if (arg.StartsWith("--perf-size=")) size = float.Parse(arg[12..], CultureInfo.InvariantCulture);
        for (int i = 0; i < 30; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); // let warm-up finish

        Dev.DevStats.Reset();
        Dev.DevStats.Enabled = true;
        long frameStart = System.Diagnostics.Stopwatch.GetTimestamp();
        void OnFrame()
        {
            Dev.DevStats.Stop("frame.total", frameStart);
            frameStart = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        GetTree().ProcessFrame += OnFrame;

        _app.UpdateCurrentBrush(b => b with { Diameter = size, Hardness = 0.5f });
        await Stroke(t => Screen(150 + t * 1600, 300 + MathF.Sin(t * 9f) * 200), _ => 1f, steps: 240, perFrame: 4);
        _app.SetTool(ToolKind.Eraser);
        _app.UpdateCurrentBrush(b => b with { Diameter = size });
        await Stroke(t => Screen(150 + t * 1600, 700 + MathF.Sin(t * 7f) * 200), _ => 1f, steps: 240, perFrame: 4);
        _app.SetTool(ToolKind.Brush);

        // Layer edits: appearance changes re-composite the layer's tiles, structural ones the whole canvas.
        var shapes = _app.Document!.Layers[1];
        for (int i = 0; i < 4; i++)
        {
            _app.SetLayerProperties(shapes, p => p with { Opacity = 0.2f + i * 0.2f });
            _app.SetLayerProperties(shapes, p => p with { ClipToBelow = !p.ClipToBelow });
        }

        GetTree().ProcessFrame -= OnFrame;
        Dev.DevStats.Enabled = false;
        GD.Print($"perf ({size}px brush + {size}px eraser, 4 samples/frame, first strokes of the session):\n" + Dev.DevStats.Report());
    }

    private async Task Stroke(Func<float, Vector2> path, Func<float, float> pressure, int steps = 120, int perFrame = 4)
    {
        var start = path(0);
        Input.ParseInputEvent(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left, Pressed = true, ButtonMask = MouseButtonMask.Left,
            Position = start, GlobalPosition = start,
        });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            var p = path(t);
            Input.ParseInputEvent(new InputEventMouseMotion
            {
                Position = p, GlobalPosition = p, ButtonMask = MouseButtonMask.Left,
                Pressure = Math.Max(0.05f, pressure(t)),
            });
            if (i % perFrame == 0) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        var end = path(1);
        Input.ParseInputEvent(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left, Pressed = false, Position = end, GlobalPosition = end,
        });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }
}
