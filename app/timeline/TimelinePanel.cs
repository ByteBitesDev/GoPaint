using System;
using Godot;
using Gopaint.Core.Model;

namespace Gopaint.App.Timeline;

/// <summary>
/// Bottom timeline panel (docked by M6): transport (first / previous / play / next / last), frame rate and length,
/// onion-skin toggle and range, drawing commands for the active layer, and the <see cref="TimelineGrid"/> with its
/// scrollbars. Built from containers in code; every edit goes through <see cref="AppState"/>. Buttons don't take
/// keyboard focus, so the canvas keeps its shortcuts; the spin boxes give it back after Enter.
/// </summary>
public partial class TimelinePanel : PanelContainer
{
    private AppState _app = null!;
    private TimelineGrid _grid = null!;
    private HScrollBar _hScroll = null!;
    private VScrollBar _vScroll = null!;
    private Button _play = null!, _duplicate = null!, _insert = null!, _delete = null!, _removeKey = null!;
    private Label _frameLabel = null!;
    private SpinBox _fps = null!, _length = null!, _onionBack = null!, _onionForward = null!;
    private CheckBox _onion = null!;
    private OptionButton _autoKey = null!;
    private bool _syncing; // set while pushing state into widgets, so their signals don't echo back as commands

    /// <summary>For dev automation.</summary>
    internal TimelineGrid Grid => _grid;

    /// <summary>Scrolls so that row <paramref name="row"/> (layer rows, then sounds) and <paramref name="frame"/> are in view (dev automation).</summary>
    internal void ScrollTo(int row, int frame)
    {
        _vScroll.Value = Math.Max(0, row * TimelineGrid.RowHeight - _grid.ViewSize.Y / 2);
        _hScroll.Value = Math.Max(0, frame * TimelineGrid.CellWidth - _grid.ViewSize.X / 2);
        _grid.ScrollX = (float)_hScroll.Value;
        _grid.ScrollY = (float)_vScroll.Value;
    }

    public override void _Ready()
    {
        _app = AppState.Instance;
        CustomMinimumSize = new Vector2(0, 150);

        var margin = new MarginContainer();
        foreach (var side in new[] { "left", "right", "top", "bottom" }) margin.AddThemeConstantOverride("margin_" + side, 4);
        AddChild(margin);
        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 4);
        margin.AddChild(root);

        // Toolbar.
        var bar = new HFlowContainer(); // wraps instead of forcing the dock area wider than the window
        bar.AddThemeConstantOverride("h_separation", 4);
        root.AddChild(bar);
        bar.AddChild(MakeButton("|<", "First frame", () => { _app.StopPlayback(); _app.SetCurrentFrame(0); }));
        bar.AddChild(MakeButton("<", "Previous frame  ( , )   ·   previous key  (Alt+,)", () => _app.StepFrame(-1)));
        _play = MakeButton("Play", "Play / stop  (Enter)", _app.TogglePlayback);
        _play.CustomMinimumSize = new Vector2(52, 0);
        bar.AddChild(_play);
        bar.AddChild(MakeButton(">", "Next frame  ( . )   ·   next key  (Alt+.)", () => _app.StepFrame(1)));
        bar.AddChild(MakeButton(">|", "Last frame", () => { _app.StopPlayback(); _app.SetCurrentFrame(int.MaxValue); }));
        _frameLabel = new Label { CustomMinimumSize = new Vector2(110, 0), HorizontalAlignment = HorizontalAlignment.Center };
        bar.AddChild(_frameLabel);

        bar.AddChild(new VSeparator());
        bar.AddChild(new Label { Text = "FPS" });
        _fps = MakeSpin(1, 120, "Frames per second", v => _app.SetTiming((int)v, _app.Document!.FrameCount));
        bar.AddChild(_fps);
        bar.AddChild(new Label { Text = "Length" });
        _length = MakeSpin(1, 100000, "Animation length in frames (playback loops over it)",
            v => _app.SetTiming(_app.Document!.Fps, (int)v));
        bar.AddChild(_length);

        bar.AddChild(new VSeparator());
        _onion = new CheckBox { Text = "Onion skin", FocusMode = FocusModeEnum.None, TooltipText = "Show neighbouring drawings of the active layer  (O)\nRed = earlier, green = later" };
        _onion.Toggled += on => { if (!_syncing) _app.SetOnion(enabled: on); };
        bar.AddChild(_onion);
        _onionBack = MakeSpin(0, 10, "Earlier drawings shown", v => _app.SetOnion(back: (int)v));
        _onionForward = MakeSpin(0, 10, "Later drawings shown", v => _app.SetOnion(forward: (int)v));
        bar.AddChild(new Label { Text = "back" });
        bar.AddChild(_onionBack);
        bar.AddChild(new Label { Text = "ahead" });
        bar.AddChild(_onionForward);

        bar.AddChild(new VSeparator());
        _autoKey = new OptionButton
        {
            FocusMode = FocusModeEnum.None,
            TooltipText = "Auto-key: what painting on a frame that holds an earlier drawing does  (K toggles)\n" +
                "Off: edits the held drawing (it changes everywhere it shows)\n" +
                "Blank: starts a new empty drawing on this frame\n" +
                "Duplicate: starts a copy of the held drawing on this frame",
        };
        _autoKey.AddItem("Auto-key: off", (int)AutoKeyMode.Off);
        _autoKey.AddItem("Auto-key: blank", (int)AutoKeyMode.Blank);
        _autoKey.AddItem("Auto-key: duplicate", (int)AutoKeyMode.Duplicate);
        _autoKey.ItemSelected += i => { if (!_syncing) _app.SetAutoKey((AutoKeyMode)_autoKey.GetItemId((int)i)); };
        bar.AddChild(_autoKey);

        bar.AddChild(new VSeparator());
        bar.AddChild(MakeButton("New drawing", "New empty drawing on the active layer  (F7)\n" +
            "On a held or blank frame it starts here; on a drawing's own frame it goes to the next frame.",
            () => _app.NewDrawing(duplicate: false)));
        _duplicate = MakeButton("Duplicate", "Copy of the drawing shown here, on the active layer  (F6)", () => _app.NewDrawing(duplicate: true));
        bar.AddChild(_duplicate);
        _insert = MakeButton("+ Frame", "Hold this frame one frame longer: later keys of the active layer move right  (=)", _app.InsertFrame);
        bar.AddChild(_insert);
        _delete = MakeButton("- Frame", "Remove this frame: later keys of the active layer move left  (-)", _app.DeleteFrame);
        bar.AddChild(_delete);
        _removeKey = MakeButton("Remove key", "Remove the key on this frame; the previous drawing holds over it  (Delete)", _app.RemoveKey);
        bar.AddChild(_removeKey);

        // Grid + scrollbars.
        var gridRow = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        gridRow.AddThemeConstantOverride("separation", 0);
        root.AddChild(gridRow);
        _grid = new TimelineGrid { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill };
        gridRow.AddChild(_grid);
        _vScroll = new VScrollBar { FocusMode = FocusModeEnum.None };
        _vScroll.ValueChanged += v => _grid.ScrollY = (float)v;
        gridRow.AddChild(_vScroll);
        _hScroll = new HScrollBar { FocusMode = FocusModeEnum.None };
        _hScroll.ValueChanged += v => _grid.ScrollX = (float)v;
        root.AddChild(_hScroll);

        _grid.Resized += UpdateScrollRanges;
        _grid.Scrolled += () =>
        {
            _hScroll.Value = _grid.ScrollX; // the bars clamp; push the clamped values back
            _vScroll.Value = _grid.ScrollY;
            _grid.ScrollX = (float)_hScroll.Value;
            _grid.ScrollY = (float)_vScroll.Value;
        };

        _app.StateChanged += Refresh;
        _app.DocumentChanged += Refresh;
        _app.FrameChanged += OnFrameChanged;
        Refresh();
    }

    // Panels are reparented when docked elsewhere: unsubscribe only when actually freed, not on every tree exit.
    public override void _Notification(int what)
    {
        if (what != NotificationPredelete || _app is null) return;
        _app.StateChanged -= Refresh;
        _app.DocumentChanged -= Refresh;
        _app.FrameChanged -= OnFrameChanged;
    }

    private static Button MakeButton(string text, string tooltip, Action action)
    {
        var b = new Button { Text = text, TooltipText = tooltip, FocusMode = FocusModeEnum.None };
        b.Pressed += action;
        return b;
    }

    private SpinBox MakeSpin(double min, double max, string tooltip, Action<double> changed)
    {
        var spin = new SpinBox { MinValue = min, MaxValue = max, Step = 1, Rounded = true, TooltipText = tooltip, SelectAllOnFocus = true };
        spin.ValueChanged += v => { if (!_syncing && _app.Document is not null) changed(v); };
        // Give the keyboard back to the canvas once a typed value is committed.
        spin.GetLineEdit().TextSubmitted += _ => spin.GetLineEdit().ReleaseFocus();
        return spin;
    }

    private void OnFrameChanged()
    {
        UpdateFrameLabel();
        KeepPlayheadVisible();
        _grid.QueueRedraw();
    }

    private void Refresh()
    {
        var doc = _app.Document;
        _syncing = true;
        try
        {
            _play.Text = _app.IsPlaying ? "Stop" : "Play";
            if (doc is not null)
            {
                if (!_fps.GetLineEdit().HasFocus()) _fps.Value = doc.Fps;
                if (!_length.GetLineEdit().HasFocus()) _length.Value = doc.FrameCount;
            }
            _onion.ButtonPressed = _app.OnionEnabled;
            _onionBack.Value = _app.OnionBack;
            _onionForward.Value = _app.OnionForward;
            _onionBack.Editable = _onionForward.Editable = _app.OnionEnabled;
            _autoKey.Select(_autoKey.GetItemIndex((int)_app.AutoKey));
        }
        finally { _syncing = false; }

        UpdateFrameLabel();
        UpdateScrollRanges();
        _grid.QueueRedraw();
    }

    private void UpdateFrameLabel()
    {
        var doc = _app.Document;
        _frameLabel.Text = doc is null ? "—" : $"Frame {_app.CurrentFrame + 1} / {doc.FrameCount}";

        // What the drawing buttons can do on this frame of the active layer.
        var layer = _app.ActiveRaster;
        int frame = _app.CurrentFrame;
        bool hasDoc = doc is not null && layer is not null;
        _duplicate.Disabled = !hasDoc || layer!.Track.CelAt(frame) is null;
        _removeKey.Disabled = !hasDoc || !layer!.Track.TryGetKey(frame, out _);
        _insert.Disabled = !hasDoc || layer!.Track.NextKeyFrame(frame) is null;
        _delete.Disabled = !hasDoc || TrackEditCommand.DeleteFrame(doc!, layer!, frame) is null;
    }

    private void UpdateScrollRanges()
    {
        var content = _grid.ContentSize;
        var view = _grid.ViewSize;
        _hScroll.MaxValue = content.X;
        _hScroll.Page = view.X;
        _vScroll.MaxValue = content.Y;
        _vScroll.Page = view.Y;
        _vScroll.Visible = content.Y > view.Y;
        _grid.ScrollX = (float)_hScroll.Value;
        _grid.ScrollY = (float)_vScroll.Value;
    }

    private void KeepPlayheadVisible()
    {
        float x = _app.CurrentFrame * TimelineGrid.CellWidth, view = _grid.ViewSize.X;
        if (view <= 0) return;
        if (x < _hScroll.Value) _hScroll.Value = x;
        else if (x + TimelineGrid.CellWidth > _hScroll.Value + view) _hScroll.Value = x + TimelineGrid.CellWidth - view;
    }
}
