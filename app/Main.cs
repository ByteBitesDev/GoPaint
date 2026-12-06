using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using Gopaint.App.Canvas;
using Gopaint.App.Dev;
using Gopaint.App.Files;
using Gopaint.App.Layers;
using Gopaint.App.Shell;
using Gopaint.Core.Painting;
using AutoKeyMode = Gopaint.Core.Model.AutoKeyMode;

namespace Gopaint.App;

/// <summary>
/// Root of the app window: builds the <see cref="DockShell"/>, registers every user action in
/// <see cref="ActionRegistry"/> (menus, keys and buttons all run them from there) and dispatches unhandled keys.
/// </summary>
public partial class Main : Control
{
    private DockShell _shell = null!;
    private CanvasView _canvas = null!;
    private Label _status = null!;
    private ShortcutsDialog _shortcuts = null!;
    private FileController _files = null!;
    private ExportController _exports = null!;
    private Gopaint.App.Media.MediaController _media = null!;
    private Gopaint.App.Media.AudioPlayback _audio = null!;
    private DropController _drops = null!;
    private AppState _app = null!;
    private Vector2 _cursorDoc;

    public override void _Ready()
    {
        _app = AppState.Instance;
        RegisterActions();

        _shell = new DockShell { Name = "Shell" };
        AddChild(_shell);
        _shell.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _canvas = _shell.Canvas;
        _status = _shell.Status;
        _shortcuts = new ShortcutsDialog { Name = "Shortcuts" };
        AddChild(_shortcuts);
        _files = new FileController { Name = "Files" };
        AddChild(_files);
        _files.Changed += UpdateStatus;
        _exports = new ExportController { Name = "Exports", DocumentName = () => _files.DisplayName };
        AddChild(_exports);
        _exports.Changed += UpdateStatus;
        _media = new Gopaint.App.Media.MediaController { Name = "Media" };
        AddChild(_media);
        _media.Changed += UpdateStatus;
        _audio = new Gopaint.App.Media.AudioPlayback { Name = "Audio" };
        AddChild(_audio);
        _drops = new DropController { Name = "Drops" };
        _drops.Init(_files, _media, pos => ((Gopaint.App.Timeline.TimelinePanel)_shell.Panels["timeline"]).Grid.FrameAtViewport(pos));
        AddChild(_drops);
        _drops.Changed += UpdateStatus;
        GetWindow().FilesDropped += _drops.OnFilesDropped; // files dragged in from Explorer
        MainMenu.RecentFiles = _files.ExistingRecentFiles;
        MainMenu.OpenRecent = _files.OpenRecent;
        GetTree().AutoAcceptQuit = false; // closing the window asks about unsaved changes first

        _canvas.ViewChanged += UpdateStatus;
        _canvas.CursorMoved += pos => { _cursorDoc = pos; UpdateStatus(); };
        _app.StateChanged += UpdateStatus;
        _app.FrameChanged += UpdateStatus;

        // A normal start opens a blank document (or the file given on the command line) and offers crash recovery;
        // dev runs keep the procedural demo document their checks are written against.
        bool dev = Array.Exists(OS.GetCmdlineUserArgs(), a => a.StartsWith("--screenshot="));
        _app.OpenDocument(dev ? DemoDocument.Create() : new NewDocumentSettings().Build());
        var fileArg = OS.GetCmdlineUserArgs().Concat(OS.GetCmdlineArgs()).FirstOrDefault(a => !a.StartsWith('-')
            && (a.EndsWith(Gopaint.Core.IO.GopaintFile.Extension, StringComparison.OrdinalIgnoreCase) || FileController.IsImage(a))
            && System.IO.File.Exists(a));
        // Statement lambdas: Callable.From would try to marshal a returned Task, which Variant can't hold.
        if (fileArg is not null) Callable.From(() => { _ = _files.OpenPathAsync(fileArg); }).CallDeferred();
        else if (!dev) Callable.From(() => { _files.OfferRecovery(); }).CallDeferred();

        // Dev aid for automated checks, e.g.:
        //   godot --path . -- --screenshot=<file.png> [--zoom=4] [--rot=30] [--demo-layers] [--demo-merge[=N]] [--demo-drag]
        //     [--demo-strokes] [--demo-timeline] [--perf-play] [--demo-fill] [--demo-dock] [--demo-shortcuts] [--demo-multi]
        //     [--demo-autokey] [--demo-save=<abs path>] [--demo-new] [--demo-recovery --recovery-dir=<abs dir>] [--undo]
        foreach (var arg in OS.GetCmdlineUserArgs())
            if (arg.StartsWith("--screenshot=")) CallDeferred(MethodName.RunDevScript, arg["--screenshot=".Length..]);
    }

    public override void _Notification(int what)
    {
        if (what == NotificationWMCloseRequest && _files is not null) _files.RequestQuit(() => _shell.SaveLayoutNow());
    }

    public override void _ExitTree()
    {
        _app.StateChanged -= UpdateStatus;
        _app.FrameChanged -= UpdateStatus;
        GetWindow().FilesDropped -= _drops.OnFilesDropped;
    }

    public override void _UnhandledKeyInput(InputEvent e)
    {
        // Enter / Esc / arrows for a pending transform or crop come first (Enter is otherwise Play).
        if (e is InputEventKey key && _canvas.HandleToolKey(key)) { GetViewport().SetInputAsHandled(); return; }
        if (ActionRegistry.Dispatch(e)) GetViewport().SetInputAsHandled();
    }

    /// <summary>Every user command, in menu order within its category; the separator groups follow the menus.</summary>
    private void RegisterActions()
    {
        var a = _app;
        bool Doc() => a.Document is not null && !a.IsStroking;
        void Add(StringName id, string name, string category, System.Action run, Func<bool>? enabled = null, bool echo = false,
            Func<bool>? isChecked = null, string? group = null) =>
            ActionRegistry.Add(new AppAction(id, name, category, run, enabled ?? Doc, Echo: echo, Checked: isChecked, Group: group));

        bool Idle() => !a.IsStroking && !_files.IsBusy;
        Add(Shortcuts.FileNew, "New…", "File", () => _files.New(), Idle, group: "doc");
        Add(Shortcuts.FileOpen, "Open…", "File", () => _files.Open(), Idle, group: "doc");
        Add(Shortcuts.FileSave, "Save", "File", () => _ = _files.Save(), () => Idle() && a.Document is not null, group: "save");
        Add(Shortcuts.FileSaveAs, "Save As…", "File", () => _ = _files.SaveAs(), () => Idle() && a.Document is not null, group: "save");
        Add(Shortcuts.FileImport, "Import image as layer…", "File", () => _files.ImportImage(), () => Idle() && a.Document is not null, group: "import");
        Add(Shortcuts.FileImportVideo, "Import video / image sequence…", "File", () => _media.ImportVideo(),
            () => Idle() && !_media.IsBusy && a.Document is not null, group: "import");
        Add(Shortcuts.FileImportAudio, "Import audio…", "File", () => _media.ImportAudio(),
            () => Idle() && !_media.IsBusy && a.Document is not null, group: "import");
        Add(Shortcuts.FileExport, "Export animation…", "File", () => _exports.ExportAnimation(), () => Idle() && !_exports.IsBusy && a.Document is not null, group: "export");
        Add(Shortcuts.FileExportImage, "Export image…", "File", () => _exports.ExportImage(), () => Idle() && !_exports.IsBusy && a.Document is not null, group: "export");
        Add(Shortcuts.FileQuit, "Quit", "File", () => _files.RequestQuit(() => _shell.SaveLayoutNow()), () => true, group: "quit");

        Add(Shortcuts.Undo, "Undo", "Edit", () => a.Undo(), () => Doc() && (a.History.CanUndo || a.PendingEdit is { HasChanges: true }), echo: true, group: "history");
        Add(Shortcuts.Redo, "Redo", "Edit", () => a.Redo(), () => Doc() && a.History.CanRedo, echo: true, group: "history");
        Add(Shortcuts.ColorSwap, "Swap foreground / background", "Edit", a.SwapColors, group: "colour");

        Add(Shortcuts.ToolBrush, "Brush", "Tools", () => a.SetTool(ToolKind.Brush), isChecked: () => a.Tool == ToolKind.Brush, group: "tools");
        Add(Shortcuts.ToolEraser, "Eraser", "Tools", () => a.SetTool(ToolKind.Eraser), isChecked: () => a.Tool == ToolKind.Eraser, group: "tools");
        Add(Shortcuts.ToolFill, "Fill", "Tools", () => a.SetTool(ToolKind.Fill), isChecked: () => a.Tool == ToolKind.Fill, group: "tools");
        Add(Shortcuts.ToolEyedropper, "Eyedropper", "Tools", () => a.SetTool(ToolKind.Eyedropper), isChecked: () => a.Tool == ToolKind.Eyedropper, group: "tools");
        Add(Shortcuts.ToolMove, "Move", "Tools", () => a.SetTool(ToolKind.Move), isChecked: () => a.Tool == ToolKind.Move, group: "transform");
        Add(Shortcuts.ToolTransform, "Transform", "Tools", () => a.SetTool(ToolKind.Transform), isChecked: () => a.Tool == ToolKind.Transform, group: "transform");
        Add(Shortcuts.ToolCrop, "Crop", "Tools", () => a.SetTool(ToolKind.Crop), isChecked: () => a.Tool == ToolKind.Crop, group: "transform");
        Add(Shortcuts.BrushSmaller, "Smaller brush", "Tools", () => ResizeBrush(1f / 1.2f), echo: true, group: "size");
        Add(Shortcuts.BrushLarger, "Larger brush", "Tools", () => ResizeBrush(1.2f), echo: true, group: "size");
        Add(Shortcuts.StabilizerCycle, "Cycle stabilizer", "Tools", a.CycleStabilizer, group: "size");

        Add(Shortcuts.LayerNew, "New layer", "Layer", a.AddLayer, group: "make");
        Add(Shortcuts.LayerDuplicate, "Duplicate layers", "Layer", a.DuplicateSelected, group: "make");
        Add(Shortcuts.LayerDelete, "Delete layers", "Layer", a.DeleteSelected, () => Doc() && a.CanDeleteSelected, group: "make");
        Add(Shortcuts.LayerNewGroup, "New group", "Layer", a.AddGroup, group: "group");
        Add(Shortcuts.LayerGroup, "Group layers", "Layer", a.GroupSelected, () => Doc() && a.SelectedLayers.Count > 0, group: "group");
        Add(Shortcuts.LayerUngroup, "Ungroup", "Layer", a.UngroupActive, () => Doc() && a.CanUngroup, group: "group");
        Add(Shortcuts.LayerMergeDown, "Merge down", "Layer", a.MergeDown, () => a.CanMergeDown, group: "merge");
        Add(Shortcuts.LayerMergeSelected, "Merge selected layers", "Layer", a.MergeSelected, () => Doc() && a.CanMergeSelected, group: "merge");
        Add(Shortcuts.LayerFlattenGroup, "Flatten group", "Layer", a.FlattenActiveGroup, () => Doc() && a.CanFlattenGroup, group: "merge");
        Add(Shortcuts.LayerMirrorH, "Mirror horizontally", "Layer", () => a.TransformSelected(LayerTransform.MirrorHorizontal), group: "transform");
        Add(Shortcuts.LayerMirrorV, "Mirror vertically", "Layer", () => a.TransformSelected(LayerTransform.MirrorVertical), group: "transform");
        Add(Shortcuts.LayerRotateCw, "Rotate 90° clockwise", "Layer", () => a.TransformSelected(LayerTransform.RotateClockwise), group: "transform");
        Add(Shortcuts.LayerRotateCcw, "Rotate 90° counter-clockwise", "Layer", () => a.TransformSelected(LayerTransform.RotateCounterClockwise), group: "transform");
        Add(Shortcuts.LayerToggleVisible, "Show / hide layers", "Layer", a.ToggleSelectedVisible, group: "props");
        Add(Shortcuts.LayerClip, "Clip to layer below", "Layer", a.ToggleActiveClip, isChecked: () => a.ActiveLayer?.ClipToBelow == true, group: "props");
        Add(Shortcuts.LayerAlphaLock, "Alpha lock", "Layer", a.ToggleActiveAlphaLock, isChecked: () => a.ActiveLayer?.AlphaLock == true, group: "props");
        Add(Shortcuts.LayerSelectUp, "Select layer above", "Layer", () => a.SelectLayerRelative(1), echo: true, group: "nav");
        Add(Shortcuts.LayerSelectDown, "Select layer below", "Layer", () => a.SelectLayerRelative(-1), echo: true, group: "nav");
        Add(Shortcuts.LayerMoveUp, "Move layer up", "Layer", () => a.MoveActiveLayer(1), echo: true, group: "nav");
        Add(Shortcuts.LayerMoveDown, "Move layer down", "Layer", () => a.MoveActiveLayer(-1), echo: true, group: "nav");

        Add(Shortcuts.ImageCanvasSize, "Canvas size…", "Image", OpenCanvasSize, group: "size");
        Add(Shortcuts.ImageTrim, "Trim to content", "Image", () => a.TrimToContent(), group: "size");

        Add(Shortcuts.PlayToggle, "Play / stop", "Frame", a.TogglePlayback, isChecked: () => a.IsPlaying, group: "play");
        Add(Shortcuts.FramePrev, "Previous frame", "Frame", () => a.StepFrame(-1), echo: true, group: "nav");
        Add(Shortcuts.FrameNext, "Next frame", "Frame", () => a.StepFrame(1), echo: true, group: "nav");
        Add(Shortcuts.KeyPrev, "Previous key", "Frame", () => a.StepKey(-1), echo: true, group: "nav");
        Add(Shortcuts.KeyNext, "Next key", "Frame", () => a.StepKey(1), echo: true, group: "nav");
        Add(Shortcuts.DrawingNew, "New drawing", "Frame", () => a.NewDrawing(duplicate: false), group: "edit");
        Add(Shortcuts.DrawingDuplicate, "Duplicate drawing", "Frame", () => a.NewDrawing(duplicate: true), group: "edit");
        Add(Shortcuts.FrameInsert, "Insert frame (hold longer)", "Frame", a.InsertFrame, echo: true, group: "edit");
        Add(Shortcuts.FrameDelete, "Delete frame (hold shorter)", "Frame", a.DeleteFrame, echo: true, group: "edit");
        Add(Shortcuts.KeyRemove, "Remove key", "Frame", a.RemoveKey, group: "edit");
        Add(Shortcuts.OnionToggle, "Onion skin", "Frame", () => a.SetOnion(enabled: !a.OnionEnabled), isChecked: () => a.OnionEnabled, group: "onion");
        Add(Shortcuts.AutoKeyToggle, "Auto-key", "Frame", a.ToggleAutoKey, () => true, isChecked: () => a.AutoKey != AutoKeyMode.Off, group: "autokey");
        Add(Shortcuts.AutoKeyBlank, "Auto-key: blank drawing", "Frame", () => a.SetAutoKey(AutoKeyMode.Blank), () => true,
            isChecked: () => a.AutoKey == AutoKeyMode.Blank, group: "autokey");
        Add(Shortcuts.AutoKeyDuplicate, "Auto-key: duplicate drawing", "Frame", () => a.SetAutoKey(AutoKeyMode.Duplicate), () => true,
            isChecked: () => a.AutoKey == AutoKeyMode.Duplicate, group: "autokey");

        Add(Shortcuts.ViewFit, "Fit canvas", "View", () => _canvas.ResetView(), () => a.Document is not null);
        Add(Shortcuts.View100, "Actual pixels (100%)", "View", () => _canvas.ZoomTo100(), () => a.Document is not null);
        Add(Shortcuts.ViewResetRotation, "Reset rotation", "View", () => _canvas.ResetRotation(), () => a.Document is not null);

        ActionRegistry.Add(new AppAction(Shortcuts.HoldPan, "Pan", "Canvas", null, Hold: true));
        ActionRegistry.Add(new AppAction(Shortcuts.HoldRotate, "Rotate view", "Canvas", null, Hold: true));
        ActionRegistry.Add(new AppAction(Shortcuts.HoldPick, "Eyedropper", "Canvas", null, Hold: true));

        ActionRegistry.Add(new AppAction(Shortcuts.LayoutReset, "Reset layout", "Window", () => _shell.ResetLayout()));
        ActionRegistry.Add(new AppAction(Shortcuts.ShortcutsDialog, "Shortcuts…", "Window", () => _shortcuts.PopupCentered()));
    }

    private Gopaint.App.Shell.CanvasSizeDialog? _canvasSize;

    private void OpenCanvasSize()
    {
        if (_app.Document is not { } doc) return;
        _app.FinishPending();
        if (_canvasSize is null)
        {
            _canvasSize = new Gopaint.App.Shell.CanvasSizeDialog { Name = "CanvasSize" };
            AddChild(_canvasSize);
            _canvasSize.Accepted += rect => _app.ResizeCanvas(rect, "Canvas size");
        }
        _canvasSize.Open(doc.Width, doc.Height);
    }

    private void ResizeBrush(float factor) =>
        _app.UpdateCurrentBrush(b => b with { Diameter = Mathf.Clamp(MathF.Round(b.Diameter * factor, 1), 1f, 1000f) });

    private void UpdateStatus()
    {
        var doc = _app.Document;
        var brush = _app.CurrentBrush;
        string size = doc is null ? "—" : $"{doc.Width}×{doc.Height}";
        string undo = _app.History.NextUndoName is { } n ? $"undo: {n} ({_app.History.UndoCount})" : "nothing to undo";
        string layers = _app.SelectedLayers.Count > 1 ? $"{_app.SelectedLayers.Count} layers selected (active: {_app.ActiveLayer?.Name})" : $"layer {_app.ActiveLayer?.Name ?? "—"}";
        _status.Text = (_files?.BusyText is { } busy ? $" {busy}   |  " : "") +
            (_exports?.BusyText is { } exporting ? $" {exporting}   |  " : "") +
            (_media?.BusyText is { } importing ? $" {importing}   |  " : "") +
            (_drops?.Message is { } dropped ? $" {dropped}   |  " : "") +
            (_app.Tool is ToolKind.Brush or ToolKind.Eraser ? $" {_app.Tool} {brush.Diameter:0.#}px · stabilizer {brush.Stabilizer} · "
                : _app.PendingEdit is { HasChanges: true } ? $" {_app.Tool} (Enter applies, Esc cancels) · " : $" {_app.Tool} · ") +
            $"{layers} · " +
            $"frame {_app.CurrentFrame + 1}/{doc?.FrameCount ?? 0}{(_app.IsPlaying ? " ▶" : "")}" +
            (_app.AutoKey != AutoKeyMode.Off ? $" · auto-key {_app.AutoKey}" : "") + $" · {undo}   |   " +
            $"{size} · {_canvas.Zoom * 100f:0.#}% · {Mathf.RadToDeg(_canvas.RotationRadians):0.#}° · " +
            $"{Mathf.FloorToInt(_cursorDoc.X)}, {Mathf.FloorToInt(_cursorDoc.Y)}";
    }

    // ---------------------------------------------------------------- dev automation

    private async void RunDevScript(string screenshotPath)
    {
        OS.LowProcessorUsageMode = false; // otherwise an idle app stops drawing and FramePostDraw never fires
        // Let the containers finish laying out first: demos measure widget positions to aim synthetic input.
        for (int i = 0; i < 5; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var args = OS.GetCmdlineUserArgs();
        bool demoStrokes = Array.IndexOf(args, "--demo-strokes") >= 0;
        foreach (var arg in args)
        {
            if (arg.StartsWith("--zoom=")) _canvas.ZoomAt(_canvas.Size / 2f, float.Parse(arg[7..], CultureInfo.InvariantCulture));
            if (arg.StartsWith("--rot=")) _canvas.RotateAround(_canvas.Size / 2f, Mathf.DegToRad(float.Parse(arg[6..], CultureInfo.InvariantCulture)));
        }

        if (Array.IndexOf(args, "--demo-layers") >= 0) await DrawDemoLayers();
        foreach (var arg in args)
            if (arg == "--demo-merge" || arg.StartsWith("--demo-merge=")) DemoMerge(arg.Length > 13 ? int.Parse(arg[13..]) : 1);
        if (Array.IndexOf(args, "--demo-drag") >= 0) await DemoDragRow();
        if (Array.IndexOf(args, "--demo-dock") >= 0) await DemoDock();
        if (Array.IndexOf(args, "--demo-multi") >= 0) await DemoMulti();
        if (Array.IndexOf(args, "--demo-groups") >= 0) await DemoGroups();
        if (Array.IndexOf(args, "--demo-flatten") >= 0) DemoFlatten();
        if (Array.IndexOf(args, "--demo-shortcuts") >= 0) await DemoShortcuts();
        if (demoStrokes) await DrawDemoStrokes();
        if (Array.IndexOf(args, "--demo-timeline") >= 0) await DrawDemoTimeline();
        if (Array.IndexOf(args, "--perf-play") >= 0) await RunPerfPlayback();
        if (Array.IndexOf(args, "--demo-fill") >= 0) await DemoFill();
        if (Array.IndexOf(args, "--demo-autokey") >= 0) await DemoAutoKey();
        if (Array.IndexOf(args, "--demo-move") >= 0) await DemoMove();
        foreach (var arg in args)
            if (arg == "--demo-transform" || arg == "--demo-transform=hold") await DemoTransform(arg.EndsWith("=hold"));
        foreach (var arg in args)
            if (arg == "--demo-crop" || arg == "--demo-crop=hold") await DemoCrop(arg.EndsWith("=hold"));
        foreach (var arg in args)
            if (arg.StartsWith("--demo-media=")) await DemoMedia(arg["--demo-media=".Length..]);
        foreach (var arg in args)
            if (arg.StartsWith("--demo-drop=")) await DemoDrop(arg["--demo-drop=".Length..]);
        // File demos last, so they save / recover whatever the demos above made.
        foreach (var arg in args)
            if (arg.StartsWith("--demo-save=")) await DemoSave(arg["--demo-save=".Length..]);
        if (Array.IndexOf(args, "--demo-recovery") >= 0) await DemoRecovery();
        foreach (var arg in args)
            if (arg.StartsWith("--demo-export=")) await DemoExport(arg["--demo-export=".Length..]);
        foreach (var arg in args)
            if (arg == "--demo-export-dialog" || arg.StartsWith("--demo-export-dialog=")) // left open for the screenshot
            {
                _exports.ExportAnimation();
                if (arg.EndsWith("=mp4")) _exports.Dialog.SelectFormat(Gopaint.Core.Export.ExportFormat.Mp4);
                if (arg.EndsWith("=gif")) _exports.Dialog.SelectFormat(Gopaint.Core.Export.ExportFormat.Gif);
                if (arg.EndsWith("=sheet")) _exports.Dialog.SelectFormat(Gopaint.Core.Export.ExportFormat.SpriteSheet);
                if (arg.EndsWith("=setup")) _exports.ShowFfmpegSetup();
            }
        if (Array.IndexOf(args, "--demo-new") >= 0) await DemoNew();
        if (Array.IndexOf(args, "--perf") >= 0 || Array.IndexOf(args, "--perf-group") >= 0) await RunPerfStrokes(Array.IndexOf(args, "--perf-group") >= 0);
        if (Array.IndexOf(args, "--undo") >= 0) _app.Undo();

        while (_files.IsBusy) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); // e.g. a file given on the command line
        _shell.SaveLayoutNow(); // no-op unless --keep-settings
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

    /// <summary>
    /// Merges the active layer down <paramref name="times"/> times through the real path (Ctrl+E). After
    /// --demo-layers the first merge bakes the clipped band into "Shapes" (band stays inside the discs, now under
    /// Shapes' Multiply); a second merges "Shapes" into "Paper" (bottom, Normal 100%) and must change nothing on screen.
    /// </summary>
    private void DemoMerge(int times)
    {
        for (int i = 0; i < times; i++)
        {
            string name = _app.ActiveLayer?.Name ?? "—";
            bool can = _app.CanMergeDown;
            _app.MergeDown();
            GD.Print(can ? $"merged '{name}' down into '{_app.ActiveLayer?.Name}'" : $"merge down of '{name}' unavailable: {_app.MergeDownBlocker}");
        }
    }

    /// <summary>
    /// Drags the bottom layer row above the top row with synthetic mouse events, through Godot's real GUI
    /// drag-and-drop path (threshold, forwarding, drop). Expect one "Move layer" step and that layer on top.
    /// </summary>
    private async Task DemoDragRow()
    {
        var panel = (LayersPanel)_shell.Panels["layers"];
        var doc = _app.Document!;
        var bottom = doc.Layers[0];
        var top = doc.Layers[^1];
        Vector2 from = panel.RowGlobalRect(bottom).GetCenter(), to = panel.RowGlobalRect(top).Position + new Vector2(60, 3);
        await DragMouse(from, to);
        GD.Print($"drag: '{bottom.Name}' now at index {doc.IndexOf(bottom)} of {doc.Layers.Count - 1} · undo: {_app.History.NextUndoName}");
    }

    /// <summary>
    /// Docking through the real tab drag: the Layers tab (default: lower right section) is dragged onto the
    /// lower-left section — which is hidden until a tab drag starts, so the target is measured during the drag. The
    /// right area must keep only Colour, now full height. Then Window → Dock puts Timeline in the upper-left section,
    /// above Layers, and the bottom area disappears.
    /// </summary>
    private async Task DemoDock()
    {
        Vector2 from = _shell.TabGlobalRect("layers").GetCenter();
        string target = DockShell.Section(DockShell.Left, 1);
        await DragMouse(from, () =>
        {
            var bar = _shell.AreaTabBarGlobalRect(target);
            return bar.Size.X > 0 ? new Vector2(bar.Position.X + 40, bar.GetCenter().Y) : from + new Vector2(-200, 0);
        });
        for (int i = 0; i < 3; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        string afterDrag = $"layers in {_shell.AreaOf("layers")}, colour in {_shell.AreaOf("colour")}";
        _shell.MovePanel("timeline", DockShell.Section(DockShell.Left, 0));
        for (int i = 0; i < 3; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GD.Print($"dock: after tab drag {afterDrag} · timeline in {_shell.AreaOf("timeline")}");
    }

    /// <summary>
    /// Rebinding through the Shortcuts dialog's capture path: Undo gets F2, Redo the mouse "forward" button. Then F2
    /// is pressed through the input pipeline (must undo), the forward button clicked on the canvas (must redo), and
    /// a conflict is checked (B is the brush's). Leaves the dialog and the Edit menu open for the screenshot.
    /// </summary>
    private async Task DemoShortcuts()
    {
        _app.AddLayer();
        _app.AddLayer();
        _shortcuts.PopupCentered();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        _shortcuts.Capture(Shortcuts.Undo, Shortcuts.Key(Key.F2));
        _shortcuts.Capture(Shortcuts.Redo, Shortcuts.Mouse(MouseButton.Xbutton2));
        _shortcuts.Hide();
        int before = _app.History.UndoCount;
        Input.ParseInputEvent(new InputEventKey { Keycode = Key.F2, PhysicalKeycode = Key.F2, Pressed = true });
        Input.ParseInputEvent(new InputEventKey { Keycode = Key.F2, PhysicalKeycode = Key.F2, Pressed = false });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        int afterUndo = _app.History.UndoCount;
        var at = _canvas.GetGlobalRect().GetCenter();
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Xbutton2, Pressed = true, Position = at, GlobalPosition = at });
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Xbutton2, Pressed = false, Position = at, GlobalPosition = at });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GD.Print($"shortcuts: undo = [{Shortcuts.Describe(Shortcuts.Undo)}] redo = [{Shortcuts.Describe(Shortcuts.Redo)}] · " +
                 $"F2: {before}→{afterUndo} undo steps · forward button: →{_app.History.UndoCount} · " +
                 $"B is used by: {string.Join(", ", Shortcuts.UsersOf(Shortcuts.Key(Key.B)).Select(id => ActionRegistry.Find(id)?.Name))}");
        _shortcuts.PopupCentered();
        var edit = _shell.Menu.GetChild<PopupMenu>(0);
        edit.Position = (Vector2I)(_shell.Menu.GetGlobalRect().Position + new Vector2(4, _shell.Menu.Size.Y));
        edit.Popup();
    }

    /// <summary>
    /// Save / reopen through the real paths (background save, then Open): every frame's composite must be identical
    /// after the round trip, and the document clean right after saving. Prints sizes and timings.
    /// </summary>
    private async Task DemoSave(string path)
    {
        var doc = _app.Document!;
        var before = Enumerable.Range(0, doc.FrameCount).Select(f => CompositeFrame(doc, f)).ToList();
        // Fold every group through the panel's path: the fold state must come back from the file.
        var folded = doc.AllLayers.OfType<Gopaint.Core.Model.GroupLayer>().ToList();
        foreach (var g in folded) _app.SetCollapsed(g, true);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool saved = await _files.SaveToAsync(path);
        double saveMs = sw.Elapsed.TotalMilliseconds;
        bool cleanAfterSave = !_app.History.IsDirty;
        sw.Restart();
        bool opened = await _files.OpenPathAsync(path);
        double loadMs = sw.Elapsed.TotalMilliseconds;
        var reopened = _app.Document!;
        bool same = !ReferenceEquals(reopened, doc) && reopened.FrameCount == before.Count
            && Enumerable.Range(0, before.Count).All(f => before[f].AsSpan().SequenceEqual(CompositeFrame(reopened, f)));
        GD.Print($"roundtrip: saved {saved} (clean after save {cleanAfterSave}, {new System.IO.FileInfo(path).Length / 1024} KiB, {saveMs:0} ms) · " +
                 $"opened {opened} ({loadMs:0} ms) · {before.Count} frames identical: {same} · title '{GetWindow().Title}'" +
                 (folded.Count == 0 ? "" : $" · {folded.Count} folded group(s) still folded {reopened.AllLayers.OfType<Gopaint.Core.Model.GroupLayer>().Count(g => _app.IsCollapsed(g)) == folded.Count}"));
    }

    /// <summary>
    /// Flattens the first group through the menu action (after <c>--demo-groups</c>: Group 1 is pass-through with only
    /// Normal members, so the picture must stay within rounding), then undoes it.
    /// </summary>
    private void DemoFlatten()
    {
        var doc = _app.Document!;
        if (doc.AllLayers.OfType<Gopaint.Core.Model.GroupLayer>().FirstOrDefault() is not { } group) { GD.Print("flatten: no group"); return; }
        var before = CompositeFrame(doc, _app.CurrentFrame);
        int undo = _app.History.UndoCount;
        _app.SetActiveLayer(group);
        bool ran = ActionRegistry.Run(Shortcuts.LayerFlattenGroup);
        var after = CompositeFrame(doc, _app.CurrentFrame);
        int maxDiff = 0;
        for (int i = 0; i < before.Length; i++)
            for (int sh = 0; sh < 32; sh += 8)
                maxDiff = Math.Max(maxDiff, Math.Abs((int)((before[i] >> sh) & 0xFF) - (int)((after[i] >> sh) & 0xFF)));
        string tree = string.Join(",", doc.Layers.Select(l => l.Name + (l is Gopaint.Core.Model.GroupLayer ? "[…]" : "")));
        bool active = _app.ActiveLayer is Gopaint.Core.Model.RasterLayer { Name: var n } && n == group.Name;
        int steps = _app.History.UndoCount - undo;
        _app.Undo();
        bool restored = doc.Contains(group) && CompositeFrame(doc, _app.CurrentFrame).AsSpan().SequenceEqual(before);
        _app.Redo();
        GD.Print($"flatten: ran {ran} → {tree} · flat layer active {active} · max channel diff {maxDiff} · +{steps} undo step ('{_app.History.NextUndoName}') · undo restores group {restored}");
    }

    private static uint[] CompositeFrame(Gopaint.Core.Model.Document doc, int frame)
    {
        var coords = doc.CanvasTiles.ToArray();
        var all = new uint[coords.Length * Gopaint.Core.Imaging.Tile.PixelCount];
        for (int i = 0; i < coords.Length; i++)
            Gopaint.Core.Model.FrameCompositor.CompositeTile(doc, frame, coords[i],
                all.AsSpan(i * Gopaint.Core.Imaging.Tile.PixelCount, Gopaint.Core.Imaging.Tile.PixelCount));
        return all;
    }

    /// <summary>
    /// File → New on a document with unsaved changes: the "save changes?" prompt must appear; "Don't save" then opens
    /// the New dialog, which is left open for the screenshot.
    /// </summary>
    private async Task DemoNew()
    {
        _app.AddLayer(); // unsaved change
        ActionRegistry.Run(Shortcuts.FileNew);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        bool prompted = _files.UnsavedDialog.Visible;
        _files.UnsavedDialog.EmitSignal(AcceptDialog.SignalName.CustomAction, "discard");
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GD.Print($"new: unsaved prompt shown {prompted} · New dialog shown after Don't save {_files.NewDialog.Visible}");
    }

    /// <summary>
    /// Crash recovery with a scratch <c>--recovery-dir</c>: an unsaved change is autosaved, the app "restarts" (a fresh
    /// document), the restore prompt must appear, and restoring must bring the change back as an unsaved document.
    /// </summary>
    private async Task DemoRecovery()
    {
        _app.AddLayer();
        _app.SetLayerProperties(_app.ActiveLayer!, p => p with { Name = "Recovered layer" });
        var names = string.Join(",", _app.Document!.Layers.Select(l => l.Name));
        bool wrote = await _files.AutosaveNow();
        bool again = await _files.AutosaveNow(); // nothing new since: must not write again
        _app.OpenDocument(new NewDocumentSettings().Build()); // as if the app started again
        bool offered = _files.OfferRecovery();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        bool shown = _files.RestoreDialog.Visible;
        bool restored = await _files.RestoreRecoveryAsync();
        var after = string.Join(",", _app.Document!.Layers.Select(l => l.Name));
        GD.Print($"recovery: autosaved {wrote} (second time {again}) · prompt offered {offered} shown {shown} · restored {restored} · " +
                 $"layers match {after == names} ({after}) · unsaved {_app.History.IsDirty}");
    }

    /// <summary>
    /// Groups through the real paths: Shapes + Ink grouped with Ctrl+G; a stroke on Ink inside the group; the group
    /// faded to 50% (pass-through); a new layer stepped out above the group (Ctrl+]), clipped to it and painted with a
    /// wide yellow band, which must show only where the group has pixels; then another new layer dragged onto the
    /// group's row (real drag-and-drop), which must land on top inside the group.
    /// </summary>
    private async Task DemoGroups()
    {
        var origin = _canvas.GetGlobalRect().Position;
        Vector2 Screen(float docX, float docY) => origin + _canvas.ViewTransform * new Vector2(docX, docY);
        static string Tree(System.Collections.Generic.IReadOnlyList<Gopaint.Core.Model.Layer> layers) =>
            string.Join(",", layers.Select(l => l is Gopaint.Core.Model.GroupLayer g ? $"{g.Name}[{Tree(g.Children)}]" : l.Name));

        var doc = _app.Document!;
        var shapes = doc.Layers[1];
        var ink = (Gopaint.Core.Model.RasterLayer)doc.Layers[2];
        _app.SetSelection(new[] { shapes, ink }, ink);
        ActionRegistry.Run(Shortcuts.LayerGroup);
        var group = (Gopaint.Core.Model.GroupLayer)_app.ActiveLayer!;
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        _app.SetActiveLayer(ink);
        _app.UpdateCurrentBrush(b => b with { Diameter = 50f, Hardness = 0.8f, Color = Gopaint.Core.Imaging.Rgba.Pack(30, 30, 60, 255) });
        await Stroke(t => Screen(250 + t * 1400, 250 + MathF.Sin(t * MathF.Tau) * 120), _ => 1f);

        _app.SetLayerProperties(group, p => p with { Opacity = 0.5f });

        _app.AddLayer();                 // above Ink, inside the group…
        ActionRegistry.Run(Shortcuts.LayerMoveUp); // …Ctrl+] at the top of the group steps out above it
        var band = _app.ActiveLayer!;
        _app.ToggleActiveClip();         // clipped to the group: masked by its content
        _app.UpdateCurrentBrush(b => b with { Diameter = 260f, Hardness = 0.7f, Color = Gopaint.Core.Imaging.Rgba.Pack(255, 210, 0, 255) });
        await Stroke(t => Screen(100 + t * 1700, 820 - t * 300), _ => 1f);
        _app.UpdateCurrentBrush(b => b with { Diameter = 40f });

        // Under the band: (120, 815) is bare paper (no group pixels), (672, 719) is inside the red disc.
        uint Sample(int x, int y) => Gopaint.Core.Model.FrameCompositor.SamplePixel(doc, 0, x, y);
        uint outsideOn = Sample(120, 815), insideOn = Sample(672, 719);
        _app.SetLayerProperties(band, p => p with { Visible = false });
        bool clippedOut = Sample(120, 815) == outsideOn, yellowIn = Sample(672, 719) != insideOn;
        _app.Undo();

        _app.AddLayer();
        var loose = _app.ActiveLayer!;
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var panel = (LayersPanel)_shell.Panels["layers"];
        await DragMouse(panel.RowGlobalRect(loose).GetCenter(), () => panel.RowGlobalRect(group).GetCenter());
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        GD.Print($"groups: {Tree(doc.Layers)} · band parent {band.Parent?.Name ?? "top"}, clipped {band.ClipToBelow} · " +
                 $"band outside group pixels hidden {clippedOut}, inside shown {yellowIn} · dragged layer in group {ReferenceEquals(loose.Parent, group)} · " +
                 $"undo: {_app.History.NextUndoName}");
    }

    /// <summary>
    /// Exports the open document through the real export path (frozen snapshot, worker thread), skipping the
    /// dialogs: a PNG sequence, the current frame as PNG at 50%, a GIF, and an MP4 when ffmpeg is found. The PNGs are
    /// read back with Godot's loader and compared with the renderer.
    /// </summary>
    private async Task DemoExport(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        var doc = _app.Document!;
        int last = doc.FrameCount - 1;
        var seq = await _exports.RunAsync(new Gopaint.Core.Export.ExportOptions(Gopaint.Core.Export.ExportFormat.PngSequence, 0, last),
            System.IO.Path.Combine(dir, "anim.png"), showErrors: false);
        bool identical = seq is not null;
        var renderer = new Gopaint.Core.Export.FrameRenderer(doc, new Gopaint.Core.Export.ExportOptions(Gopaint.Core.Export.ExportFormat.PngSequence, 0, last));
        for (int f = 0; seq is not null && f <= last; f++)
        {
            var expected = renderer.Render(f, out _);
            var image = Image.LoadFromFile(seq[f]);
            image.Convert(Image.Format.Rgba8);
            var bytes = image.GetData();
            for (int i = 0; i < expected.Length && identical; i++)
                identical = BitConverter.ToUInt32(bytes, i * 4) == expected[i];
        }
        var still = await _exports.RunAsync(new Gopaint.Core.Export.ExportOptions(Gopaint.Core.Export.ExportFormat.Png, _app.CurrentFrame, _app.CurrentFrame, Scale: 0.5f),
            System.IO.Path.Combine(dir, "still.png"), showErrors: false);
        var stillImage = still is null ? null : Image.LoadFromFile(still[0]);
        var gif = await _exports.RunAsync(new Gopaint.Core.Export.ExportOptions(Gopaint.Core.Export.ExportFormat.Gif, 0, last),
            System.IO.Path.Combine(dir, "anim.gif"), showErrors: false);
        long gifBytes = gif is null ? 0 : new System.IO.FileInfo(gif[0]).Length;
        var dithered = await _exports.RunAsync(new Gopaint.Core.Export.ExportOptions(Gopaint.Core.Export.ExportFormat.Gif, 0, last,
            Dither: Gopaint.Core.Export.GifDither.Pattern), System.IO.Path.Combine(dir, "anim_dither.gif"), showErrors: false);
        var apng = await _exports.RunAsync(new Gopaint.Core.Export.ExportOptions(Gopaint.Core.Export.ExportFormat.Apng, 0, last, Transparent: true),
            System.IO.Path.Combine(dir, "anim_apng.png"), showErrors: false);
        string Size(List<string>? files) => files is null ? "FAILED" : $"{new System.IO.FileInfo(files[0]).Length / 1024} KiB";
        string videos;
        if (FfmpegRunner.Find(_app.Settings.FfmpegPath) is null) videos = "mp4 skipped: ffmpeg not found";
        else
        {
            var parts = new List<string>();
            foreach (var (format, transparent, name) in new[]
            {
                (Gopaint.Core.Export.ExportFormat.Mp4, false, "anim.mp4"),
                (Gopaint.Core.Export.ExportFormat.WebM, true, "anim.webm"),
                (Gopaint.Core.Export.ExportFormat.ProRes, true, "anim.mov"),
                (Gopaint.Core.Export.ExportFormat.WebP, true, "anim.webp"),
            })
            {
                var video = await _exports.RunAsync(new Gopaint.Core.Export.ExportOptions(format, 0, last, Transparent: transparent),
                    System.IO.Path.Combine(dir, name), showErrors: false);
                parts.Add($"{format.ToString().ToLowerInvariant()} {Size(video)}");
            }
            videos = string.Join(" · ", parts);
        }
        GD.Print($"export: png {seq?.Count ?? 0} frames identical {identical} · frame png {stillImage?.GetWidth()}×{stillImage?.GetHeight()} · " +
                 $"gif {gifBytes / 1024} KiB · dithered gif {Size(dithered)} · apng {Size(apng)} · {videos}");
        GD.Print(await DemoSpriteSheet(dir, last));
    }

    /// <summary>
    /// Exports a padded, trimmed, transparent sprite sheet with JSON, reads it back with Godot's loader and checks every
    /// frame's cell against <see cref="Gopaint.Core.Export.FrameRenderer"/> (cropped to the JSON offset).
    /// </summary>
    private async Task<string> DemoSpriteSheet(string dir, int last)
    {
        var doc = _app.Document!;
        var options = new Gopaint.Core.Export.ExportOptions(Gopaint.Core.Export.ExportFormat.SpriteSheet, 0, last, Scale: 0.5f, Transparent: true,
            Sheet: new Gopaint.Core.Export.SpriteSheetOptions(Padding: 2, Trim: true));
        var files = await _exports.RunAsync(options, System.IO.Path.Combine(dir, "sheet.png"), showErrors: false);
        if (files is not { Count: 2 }) return $"sheet: FAILED ({files?.Count ?? 0} files)";
        var image = Image.LoadFromFile(files[0]);
        image.Convert(Image.Format.Rgba8);
        var bytes = image.GetData();
        int sw = image.GetWidth();
        using var json = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(files[1]));
        var root = json.RootElement;
        int ox = root.GetProperty("offset").GetProperty("x").GetInt32(), oy = root.GetProperty("offset").GetProperty("y").GetInt32();
        var renderer = new Gopaint.Core.Export.FrameRenderer(doc, options);
        int frame = 0, durations = 0;
        bool same = true;
        foreach (var run in root.GetProperty("frames").EnumerateArray())
        {
            var cell = root.GetProperty("cells")[run.GetProperty("cell").GetInt32()];
            int cx = cell.GetProperty("x").GetInt32(), cy = cell.GetProperty("y").GetInt32();
            int cw = cell.GetProperty("w").GetInt32(), ch = cell.GetProperty("h").GetInt32();
            for (int k = 0; k < run.GetProperty("frames").GetInt32(); k++, frame++)
            {
                var expected = renderer.Render(frame, out _);
                for (int y = 0; y < ch && same; y++)
                    for (int x = 0; x < cw && same; x++)
                        same = BitConverter.ToUInt32(bytes, ((cy + y) * sw + cx + x) * 4) == expected[(oy + y) * renderer.Width + ox + x];
            }
            durations += run.GetProperty("frames").GetInt32();
        }
        return $"sheet: {root.GetProperty("columns").GetInt32()}×{root.GetProperty("rows").GetInt32()} grid · " +
               $"{root.GetProperty("cells").GetArrayLength()} cells for {last + 1} frames · {sw}×{image.GetHeight()} px · " +
               $"json runs {root.GetProperty("frames").GetArrayLength()} · durations sum {durations} · cells match frames {same}";
    }

    /// <summary>
    /// Drops files through the real <c>files_dropped</c> handler: a PNG + a WAV + an unsupported file with the OS cursor
    /// over the timeline's frame-5 column (they must start there), then the PNG again over the canvas (current frame).
    /// </summary>
    private async Task DemoDrop(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        var doc = _app.Document!;
        if (doc.FrameCount < 8) _app.SetTiming(doc.Fps, 8);
        string png = System.IO.Path.Combine(dir, "sticker.png"), wav = System.IO.Path.Combine(dir, "tone.wav"), txt = System.IO.Path.Combine(dir, "notes.txt");
        var img = Image.CreateEmpty(240, 140, false, Image.Format.Rgba8);
        img.FillRect(new Rect2I(20, 20, 200, 100), new Color(1f, 0.55f, 0.1f));
        img.SavePng(png);
        const int rate = 48000;
        var samples = new float[rate / 2];
        for (int i = 0; i < samples.Length; i++) samples[i] = 0.4f * MathF.Sin(MathF.Tau * 660f * i / rate);
        System.IO.File.WriteAllBytes(wav, Gopaint.Core.Media.WavWriter.Write(new Gopaint.Core.Media.Pcm(samples, rate, 1)));
        System.IO.File.WriteAllText(txt, "not media");

        async Task Drop(Vector2 at, params string[] paths)
        {
            Input.WarpMouse(at);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            int before = _app.History.UndoCount;
            GetWindow().EmitSignal(Window.SignalName.FilesDropped, paths);
            int expected = paths.Count(p => !p.EndsWith(".txt"));
            for (int i = 0; i < 600 && (_media.IsBusy || _app.History.UndoCount < before + expected); i++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        var grid = ((Gopaint.App.Timeline.TimelinePanel)_shell.Panels["timeline"]).Grid;
        grid.ScrollX = 0;
        var overFrame5 = grid.GetGlobalRect().Position
            + new Vector2(Gopaint.App.Timeline.TimelineGrid.NameWidth + 4.5f * Gopaint.App.Timeline.TimelineGrid.CellWidth, Gopaint.App.Timeline.TimelineGrid.RulerHeight + 8);
        int undoBefore = _app.History.UndoCount;
        await Drop(overFrame5, png, wav, txt);
        var layer = _app.ActiveLayer as Gopaint.Core.Model.RasterLayer;
        bool imageAt5 = layer?.Name == "sticker" && layer.Track.KeyFrames.Contains(4);
        var sound = doc.AudioClips.LastOrDefault();
        bool soundAt5 = sound?.Name == "tone" && sound.StartFrame == 4;
        string message = _drops.Message ?? "";
        int steps = _app.History.UndoCount - undoBefore;

        _app.SetCurrentFrame(2);
        await Drop(_canvas.GetGlobalRect().GetCenter(), png);
        var second = _app.ActiveLayer as Gopaint.Core.Model.RasterLayer;
        bool canvasAtCurrent = second is not null && !ReferenceEquals(second, layer) && second.Track.KeyFrames.Contains(2);
        GD.Print($"drop: image layer at frame 5 {imageAt5} · sound at frame 5 {soundAt5} · {steps} undo steps · " +
                 $"unsupported reported {message.Contains("notes.txt")} · canvas drop at current frame {canvasAtCurrent} · '{message}'");
    }

    /// <summary>Multi-select Shapes + Ink (as Ctrl+click would), hide/show them, then merge them with the menu action.</summary>
    private async Task DemoMulti()
    {
        var doc = _app.Document!;
        var shapes = (Gopaint.Core.Model.RasterLayer)doc.Layers[1];
        var ink = (Gopaint.Core.Model.RasterLayer)doc.Layers[2];
        _app.SetSelection(new[] { shapes, ink }, ink);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        ActionRegistry.Run(Shortcuts.LayerToggleVisible);
        bool hidden = !shapes.Visible && !ink.Visible;
        ActionRegistry.Run(Shortcuts.LayerToggleVisible);
        bool merged = ActionRegistry.Run(Shortcuts.LayerMergeSelected);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GD.Print($"multi: hide both → {hidden}, shown again → {shapes.Visible && ink.Visible} · merge ran {merged} → layers " +
                 string.Join(",", doc.Layers.Select(l => l.Name)) + $" · active {_app.ActiveLayer?.Name} · undo: {_app.History.NextUndoName}");
    }

    /// <summary>
    /// Presses at <paramref name="from"/>, moves to <paramref name="to"/> in steps and releases, through Godot's GUI
    /// drag-and-drop. Godot takes drop positions from the real cursor, so this also warps the OS mouse.
    /// </summary>
    private Task DragMouse(Vector2 from, Vector2 to) => DragMouse(from, () => to);

    /// <summary>As above, with the target re-measured on every step (it may only appear once the drag has started).</summary>
    private async Task DragMouse(Vector2 from, Func<Vector2> target)
    {
        var to = target();
        Input.WarpMouse(from);
        Input.ParseInputEvent(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left, Pressed = true, ButtonMask = MouseButtonMask.Left, Position = from, GlobalPosition = from,
        });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var last = from;
        for (int i = 1; i <= 12; i++)
        {
            to = target();
            Vector2 p = from.Lerp(to, i / 12f), step = p - last; // the drag threshold counts Relative
            last = p;
            Input.WarpMouse(p);
            Input.ParseInputEvent(new InputEventMouseMotion { Position = p, GlobalPosition = p, Relative = step, ButtonMask = MouseButtonMask.Left });
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = to, GlobalPosition = to });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    /// <summary>
    /// A bouncing-ball flipbook on "Ink" through the real paths: a ring painted on frame 1, F7 (new drawing → next
    /// frame) and another ring, four times; a stroke on a blank frame (auto-key); "+ Frame" lengthens drawing 2's
    /// hold. Ends on frame 3 so the onion skin shows two red drawings behind and two green ahead. Prints the keys.
    /// </summary>
    private async Task DrawDemoTimeline()
    {
        var origin = _canvas.GetGlobalRect().Position;
        Vector2 Screen(float docX, float docY) => origin + _canvas.ViewTransform * new Vector2(docX, docY);
        var doc = _app.Document!;
        var ink = (Gopaint.Core.Model.RasterLayer)doc.Layers[2];
        _app.SetActiveLayer(ink);
        _app.SetTiming(12, 8);
        _app.UpdateCurrentBrush(b => b with { Diameter = 14f, Hardness = 0.9f, Color = Gopaint.Core.Imaging.Rgba.Pack(25, 25, 35, 255) });

        float[] xs = { 360, 640, 920, 1200, 1480 };
        float[] ys = { 260, 620, 820, 620, 260 };
        for (int i = 0; i < xs.Length; i++)
        {
            if (i > 0) _app.NewDrawing(duplicate: false);
            float cx = xs[i], cy = ys[i];
            await Stroke(t => Screen(cx + MathF.Cos(t * MathF.Tau) * 110, cy + MathF.Sin(t * MathF.Tau) * 110), _ => 1f, steps: 60);
        }
        // A layer with no keys: a stroke on frame 3 must create a drawing there (one undo step), frames 1–2 stay empty.
        _app.SetCurrentFrame(0);
        _app.AddLayer();
        var marks = _app.ActiveRaster!;
        _app.RemoveKey(); // its only key → the layer shows nothing anywhere
        _app.SetCurrentFrame(2);
        int undoBefore = _app.History.UndoCount;
        _app.UpdateCurrentBrush(b => b with { Color = Gopaint.Core.Imaging.Rgba.Pack(230, 150, 0, 255) });
        await Stroke(t => Screen(900 + t * 200, 980), _ => 1f, steps: 20);
        GD.Print($"blank-frame stroke on '{marks.Name}': keys " + string.Join(" ", marks.Track.KeyFrames.Select(f => f + 1)) +
                 $" · +{_app.History.UndoCount - undoBefore} undo step ('{_app.History.NextUndoName}')");
        _app.SetActiveLayer(ink);
        _app.SetCurrentFrame(4);
        _app.UpdateCurrentBrush(b => b with { Color = Gopaint.Core.Imaging.Rgba.Pack(200, 40, 40, 255) });
        await Stroke(t => Screen(1480 - 60 + t * 120, 260), _ => 1f, steps: 20); // a red mark on drawing 5
        _app.SetCurrentFrame(1);
        _app.InsertFrame(); // drawing 2 holds two frames
        _app.SetCurrentFrame(3); // drawing 3 (frames 4)
        GD.Print("timeline: " + string.Join(" ", ink.Track.Keys.Select(k => $"{k.Key + 1}:{(k.Value is { } c ? c.ToString() : "blank")}")) +
                 $" · length {doc.FrameCount} @ {doc.Fps} fps · undo: {_app.History.NextUndoName} ({_app.History.UndoCount})");
    }

    /// <summary>
    /// Auto-key through the real input path: a held drawing on a new layer, then a stroke on a held frame in
    /// Duplicate mode (copy keeps the held pixels), one in Blank mode (new cel holds only the stroke) and one with
    /// auto-key off (edits the held drawing, no new key). Prints the keys and undo steps.
    /// </summary>
    private async Task DemoAutoKey()
    {
        var doc = _app.Document!;
        var origin = _canvas.GetGlobalRect().Position;
        Vector2 Screen(float docX, float docY) => origin + _canvas.ViewTransform * new Vector2(docX, docY);
        static bool Painted(Gopaint.Core.Model.RasterCel? cel, int x, int y) => cel is not null && Gopaint.Core.Imaging.Rgba.A(cel.Grid.GetPixel(x, y)) > 0;

        _app.StopPlayback();
        if (doc.FrameCount < 8) _app.SetTiming(doc.Fps, 8);
        _app.SetCurrentFrame(0);
        _app.SetTool(ToolKind.Brush); // --demo-fill leaves the fill bucket selected
        _app.AddLayer(); // keyed at frame 1 with an empty drawing that holds to the end
        var layer = _app.ActiveRaster!;
        string Keys() => string.Join(",", layer.Track.KeyFrames.Select(f => f + 1));
        _app.UpdateCurrentBrush(b => b with { Diameter = 18f, Hardness = 0.9f, Color = Gopaint.Core.Imaging.Rgba.Pack(40, 120, 220, 255) });
        _app.SetAutoKey(AutoKeyMode.Off);
        await Stroke(t => Screen(200 + t * 500, 120), _ => 1f, steps: 30); // the held drawing: a line at y 120
        var held = layer.Track.CelAt(0)!;

        _app.SetAutoKey(AutoKeyMode.Duplicate);
        _app.SetCurrentFrame(3);
        int u0 = _app.History.UndoCount;
        await Stroke(t => Screen(200 + t * 500, 200), _ => 1f, steps: 30);
        var dup = layer.Track.CelAt(3);
        int dupSteps = _app.History.UndoCount - u0;
        bool dupOk = dup is not null && !ReferenceEquals(dup, held) && Painted(dup, 450, 120) && Painted(dup, 450, 200) && !Painted(held, 450, 200);
        string dupKeys = Keys();

        _app.SetAutoKey(AutoKeyMode.Blank);
        _app.SetCurrentFrame(6);
        int u1 = _app.History.UndoCount;
        await Stroke(t => Screen(200 + t * 500, 280), _ => 1f, steps: 30);
        var blank = layer.Track.CelAt(6);
        int blankSteps = _app.History.UndoCount - u1;
        bool blankOk = blank is not null && !ReferenceEquals(blank, dup) && Painted(blank, 450, 280) && !Painted(blank, 450, 120) && !Painted(blank, 450, 200);
        string blankKeys = Keys();

        _app.SetAutoKey(AutoKeyMode.Off);
        _app.SetCurrentFrame(7);
        await Stroke(t => Screen(200 + t * 500, 360), _ => 1f, steps: 30);
        bool offOk = Keys() == blankKeys && Painted(blank, 450, 360);

        _app.SetAutoKey(AutoKeyMode.Duplicate); // leave it on so the screenshot shows the control set
        _app.SetCurrentFrame(3); // the duplicate: its copied line (y 120) must keep its blue under the red onion of drawing 1
        GD.Print($"autokey: duplicate keys {dupKeys} · copy keeps held pixels {dupOk} · +{dupSteps} undo step · " +
                 $"blank keys {blankKeys} · blank cel only stroke {blankOk} · +{blankSteps} undo step · off keys unchanged {offOk}");
    }

    /// <summary>
    /// Worst case for frame switching: every layer (full-canvas Paper included) gets a different drawing on every
    /// frame, so each step re-composites the whole canvas. Prints the frame.show timings.
    /// </summary>
    private async Task RunPerfPlayback()
    {
        var doc = _app.Document!;
        int frames = 24;
        foreach (var layer in doc.Layers)
        {
            _app.SetActiveLayer((Gopaint.Core.Model.RasterLayer)layer);
            _app.SetCurrentFrame(0);
            for (int f = 1; f < frames; f++) _app.NewDrawing(duplicate: true); // copies share tiles but are distinct grids
        }
        _app.SetCurrentFrame(0);
        for (int i = 0; i < 10; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Dev.DevStats.Reset();
        Dev.DevStats.Enabled = true;
        for (int f = 1; f < frames; f++)
        {
            _app.SetCurrentFrame(f);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        Dev.DevStats.Enabled = false;
        GD.Print($"perf-play ({doc.Width}×{doc.Height}, {doc.Layers.Count} layers all changing every frame, budget {1000.0 / doc.Fps:0.0} ms):\n" + Dev.DevStats.Report());
    }

    /// <summary>
    /// Fill + eyedropper through the real input path. Ink gets a closed ring (left) and a ring with a ~6 px gap
    /// (right); a new "Colour" layer under Ink is filled from the visible picture: yellow inside the left ring, then
    /// blue in the right ring without gap closing (must leak, then undone) and with close gaps = 12 (must not).
    /// Finally Alt+click on the yellow picks it. Prints what happened.
    /// </summary>
    private async Task DemoFill()
    {
        var origin = _canvas.GetGlobalRect().Position;
        Vector2 Screen(float docX, float docY) => origin + _canvas.ViewTransform * new Vector2(docX, docY);
        var doc = _app.Document!;
        _app.SetActiveLayer((Gopaint.Core.Model.RasterLayer)doc.Layers[2]); // Ink
        _app.SetTool(ToolKind.Brush);
        _app.UpdateCurrentBrush(b => b with { Diameter = 10f, Hardness = 0.8f, PressureSize = false, Color = Gopaint.Core.Imaging.Rgba.Pack(20, 20, 30, 255) });
        const float r = 150f, gap = 0.12f; // rad: 18 px between the end dabs' centres, ≈ 9 px open after their soft edges
        await Stroke(t => Screen(420 + MathF.Cos(t * MathF.Tau) * r, 820 + MathF.Sin(t * MathF.Tau) * r), _ => 1f, steps: 160);
        await Stroke(t => { float a = -MathF.PI / 2 + gap / 2 + t * (MathF.Tau - gap); return Screen(1500 + MathF.Cos(a) * r, 820 + MathF.Sin(a) * r); },
            _ => 1f, steps: 160);

        _app.SetActiveLayer((Gopaint.Core.Model.RasterLayer)doc.Layers[1]); // Shapes → new layer goes between Shapes and Ink
        _app.AddLayer();
        _app.SetLayerProperties(_app.ActiveLayer!, p => p with { Name = "Colour" });
        var colour = _app.ActiveRaster!;
        _app.SetTool(ToolKind.Fill);
        _app.UpdateFill(f => f with { Source = Gopaint.Core.Painting.FillSource.Picture, Expand = 1, CloseGaps = 0 });

        _app.SetForeground(Gopaint.Core.Imaging.Rgba.Pack(255, 205, 40, 255));
        await Click(Screen(420, 820));
        _app.SetForeground(Gopaint.Core.Imaging.Rgba.Pack(70, 140, 255, 255));
        await Click(Screen(1500, 820));
        bool leaked = colour.Track.CelAt(0)!.Grid.GetPixel(1500, 600) != 0; // just outside the top of the ring
        _app.Undo();
        _app.UpdateFill(f => f with { CloseGaps = 12 });
        await Click(Screen(1500, 820));
        var grid = colour.Track.CelAt(0)!.Grid;
        bool leakedClosed = grid.GetPixel(1500, 600) != 0, filled = grid.GetPixel(1500, 820) != 0;

        Input.ParseInputEvent(new InputEventKey { Keycode = Key.Alt, Pressed = true });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await Click(Screen(420, 820));
        Input.ParseInputEvent(new InputEventKey { Keycode = Key.Alt, Pressed = false });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        uint fg = _app.Foreground;
        // The pen's lower barrel button arrives as a right click: by default it picks too.
        var blueAt = Screen(1500, 820);
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = true, ButtonMask = MouseButtonMask.Right, Position = blueAt, GlobalPosition = blueAt });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = false, Position = blueAt, GlobalPosition = blueAt });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        uint pen = _app.Foreground;
        static string Hex(uint c) => $"#{Gopaint.Core.Imaging.Rgba.R(c):X2}{Gopaint.Core.Imaging.Rgba.G(c):X2}{Gopaint.Core.Imaging.Rgba.B(c):X2}";
        GD.Print($"fill: gap leaks without closing: {leaked} · with close gaps 12: leaks {leakedClosed}, inside filled {filled} · " +
                 $"Alt-pick → {Hex(fg)} · pen-button pick → {Hex(pen)} · undo: {_app.History.NextUndoName} ({_app.History.UndoCount})");
    }

    /// <summary>
    /// Media import through the real paths, without ffmpeg: writes an 8-image numbered PNG sequence (a different colour
    /// per image, a white square moving across) and a 1.5 s WAV of beeps into <paramref name="dir"/>; imports the
    /// sequence above Paper on twos from frame 2 (lengthening the animation), and the sound at frame 3. Checks what the
    /// canvas shows, the waveform, one undo step per import, a real drag of the video clip on the timeline (it then
    /// starts on frame 4), and that the sound plays during playback. Ends on frame 6 for the screenshot.
    /// </summary>
    private async Task DemoMedia(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        const int fw = 320, fh = 180, count = 8;
        static Color FrameColor(int i) => Color.FromHsv(i / (float)count, 0.55f, 0.85f);
        for (int i = 0; i < count; i++)
        {
            var image = Image.CreateEmpty(fw, fh, false, Image.Format.Rgba8);
            image.Fill(FrameColor(i));
            image.FillRect(new Rect2I(20 + i * 30, 70, 40, 40), Colors.White);
            image.SavePng(System.IO.Path.Combine(dir, $"clip_{i + 1:D4}.png"));
        }
        const int rate = 48000;
        var samples = new float[rate * 3 / 2];
        for (int s = 0; s < samples.Length; s++)
            samples[s] = (s / (rate / 4)) % 2 == 0 ? 0.6f * MathF.Sin(MathF.Tau * 440f * s / rate) : 0f; // beep every half second
        string wavPath = System.IO.Path.Combine(dir, "beep.wav");
        System.IO.File.WriteAllBytes(wavPath, Gopaint.Core.Media.WavWriter.Write(new Gopaint.Core.Media.Pcm(samples, rate, 1)));

        var doc = _app.Document!;
        _app.SetActiveLayer(doc.Layers[0]); // Paper: the footage goes right above it
        _app.SetCurrentFrame(0);
        int undo0 = _app.History.UndoCount;
        bool prepared = await _media.PrepareVideoAsync(System.IO.Path.Combine(dir, "clip_0003.png"));
        bool imported = await _media.ImportPreparedAsync(new Gopaint.App.Media.VideoImportOptions(Step: 2, StartFrame: 1, Extend: true));
        var video = _app.ActiveLayer as Gopaint.Core.Model.VideoLayer;
        static bool Near(uint premul, Color c) =>
            Math.Abs(Gopaint.Core.Imaging.Rgba.R(premul) - c.R8) <= 10 && Math.Abs(Gopaint.Core.Imaging.Rgba.G(premul) - c.G8) <= 10 &&
            Math.Abs(Gopaint.Core.Imaging.Rgba.B(premul) - c.B8) <= 10;
        uint Corner(int frame) => Gopaint.Core.Model.FrameCompositor.SamplePixel(doc, frame, 60, 60);
        bool shows = video is not null && Near(Corner(1), FrameColor(0)) && Near(Corner(2), FrameColor(0)) && Near(Corner(3), FrameColor(1))
            && !Near(Corner(0), FrameColor(0));

        _app.SetCurrentFrame(2);
        bool sound = await _media.ImportAudioAsync(wavPath);
        var clip = doc.AudioClips.LastOrDefault();
        int steps = _app.History.UndoCount - undo0;

        // Drag the clip bar two frames right on the timeline (a real drag through the grid's input).
        var timeline = (Gopaint.App.Timeline.TimelinePanel)_shell.Panels["timeline"];
        var grid = timeline.Grid;
        int row = _app.LayerRows().IndexOf(video!);
        timeline.ScrollTo(row, 5);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        int stepsBeforeDrag = _app.History.UndoCount;
        await DragMouse(grid.CellGlobalCenter(row, 4), grid.CellGlobalCenter(row, 6));
        string dragged = $"start {video!.StartFrame + 1}, +{_app.History.UndoCount - stepsBeforeDrag} undo step ('{_app.History.NextUndoName}')";

        _app.SetCurrentFrame(2);
        _app.StartPlayback();
        int voices = 0;
        for (int i = 0; i < 20; i++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            voices = Math.Max(voices, _audio.PlayingCount);
        }
        _app.StopPlayback();

        // With ffmpeg: a generated 2 s test video with a tone goes through probe → frames + sound extraction.
        string videoResult = "video file skipped: ffmpeg not found";
        if (FfmpegRunner.Find(_app.Settings.FfmpegPath) is { } ffmpeg)
        {
            string mp4 = System.IO.Path.Combine(dir, "test.mp4");
            var gen = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ffmpeg)
            {
                ArgumentList = { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=640x360:rate=30:duration=2",
                    "-f", "lavfi", "-i", "sine=frequency=330:duration=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", mp4 },
                UseShellExecute = false, CreateNoWindow = true,
            })!;
            await Task.Run(gen.WaitForExit);
            _app.SetActiveLayer(doc.Layers[0]);
            _app.SetCurrentFrame(0);
            int before = doc.AudioClips.Count;
            bool ok = gen.ExitCode == 0 && await _media.PrepareVideoAsync(mp4)
                && await _media.ImportPreparedAsync(new Gopaint.App.Media.VideoImportOptions(Step: 1, StartFrame: 0, Audio: true, Extend: true));
            var v = _app.ActiveLayer as Gopaint.Core.Model.VideoLayer;
            var a = doc.AudioClips.Count > before ? doc.AudioClips[^1] : null;
            videoResult = $"video file: imported {ok} · {v?.Clip.FrameCount} frames {v?.Clip.FrameWidth}×{v?.Clip.FrameHeight} (source {v?.Clip.SourceFps:0.##} fps) · " +
                          $"sound {a?.DurationSeconds:0.00} s, waveform {a?.Peaks?.Length > 0}";
        }
        _app.SetCurrentFrame(5);
        GD.Print(videoResult);
        GD.Print($"media: prepared {prepared} imported {imported} · '{video?.Name}' {video?.Clip.FrameCount} frames on {video?.Clip.Step}s, " +
                 $"{video?.Clip.FrameWidth}×{video?.Clip.FrameHeight} · canvas shows the right footage frames {shows} · " +
                 $"sound {sound} '{clip?.Name}' at frame {clip?.StartFrame + 1}, {clip?.DurationSeconds:0.00} s, waveform {clip?.Peaks?.Length > 0} · " +
                 $"length {doc.FrameCount} · {steps} undo steps · drag: {dragged} · voices during playback {voices}");
    }

    private async Task Click(Vector2 at)
    {
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, ButtonMask = MouseButtonMask.Left, Position = at, GlobalPosition = at });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = at, GlobalPosition = at });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    /// <summary>
    /// Big brush + big eraser strokes with paint-loop timings (the "lag with large brushes" case). With
    /// <paramref name="inGroup"/> (<c>--perf-group</c>) the strokes go on a layer two groups deep: everything above the
    /// paper in a pass-through group, the active layer in an isolated 80% group inside it (the preview's slowest path).
    /// </summary>
    private async Task RunPerfStrokes(bool inGroup)
    {
        var doc = _app.Document!;
        var shapes = doc.AllLayers.FirstOrDefault(l => l.Name == "Shapes") ?? doc.Layers[Math.Min(1, doc.Layers.Count - 1)];
        string setup = "top level";
        if (inGroup && _app.ActiveLayer is { } target)
        {
            _app.SetSelection(doc.Layers.Skip(1).ToList(), target);
            _app.GroupSelected();
            _app.SetActiveLayer(target);
            _app.GroupSelected();
            if (_app.ActiveLayer is Gopaint.Core.Model.GroupLayer inner)
                _app.SetLayerProperties(inner, p => p with { BlendMode = Gopaint.Core.Imaging.BlendMode.Normal, Opacity = 0.8f });
            _app.SetActiveLayer(target);
            setup = $"in groups, depth {target.Depth}";
        }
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
        for (int i = 0; i < 4; i++)
        {
            _app.SetLayerProperties(shapes, p => p with { Opacity = 0.2f + i * 0.2f });
            _app.SetLayerProperties(shapes, p => p with { ClipToBelow = !p.ClipToBelow });
        }

        GetTree().ProcessFrame -= OnFrame;
        Dev.DevStats.Enabled = false;
        GD.Print($"perf ({size}px brush + {size}px eraser, 4 samples/frame, first strokes of the session, {setup}):\n" + Dev.DevStats.Report());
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
