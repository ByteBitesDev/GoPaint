using System;
using Godot;

namespace Gopaint.App.Media;

/// <summary>How to bring footage in. <see cref="StartFrame"/> is 0-based; <see cref="TrimEnd"/> null = to the end.</summary>
public sealed record VideoImportOptions(int Step = 1, int Divisor = 1, int StartFrame = 0, double TrimStart = 0, double? TrimEnd = null,
    bool Audio = true, bool Extend = true);

/// <summary>
/// File → Import video…: what the source is (size, frame rate, length, sound), then timing (on ones / twos),
/// resolution (full, ½, ¼ of the size that fits the canvas), the start frame, an optional trim, whether to bring the
/// sound in and whether to lengthen the animation to fit.
/// </summary>
public partial class ImportVideoDialog : ConfirmationDialog
{
    private Label _info = null!, _size = null!, _trimLabel = null!;
    private OptionButton _timing = null!, _resolution = null!;
    private SpinBox _start = null!, _trimFrom = null!, _trimTo = null!;
    private CheckBox _audio = null!, _extend = null!;
    private HBoxContainer _trimRow = null!;
    private int _fitW, _fitH, _srcW, _srcH;

    public event Action<VideoImportOptions>? Accepted;

    public override void _Ready()
    {
        Title = "Import video";
        OkButtonText = "Import";
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 8);
        AddChild(box);
        _info = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0), Modulate = new Color(0.8f, 0.85f, 0.95f) };
        box.AddChild(_info);
        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 12);
        grid.AddThemeConstantOverride("v_separation", 8);
        box.AddChild(grid);

        _timing = new OptionButton();
        _timing.AddItem("On ones (a new image every frame)");
        _timing.AddItem("On twos (each image held 2 frames)");
        Row(grid, "Timing", _timing);

        _resolution = new OptionButton();
        _resolution.AddItem("Full");
        _resolution.AddItem("Half");
        _resolution.AddItem("Quarter");
        _resolution.ItemSelected += _ => UpdateSize();
        var resRow = new HBoxContainer();
        resRow.AddChild(_resolution);
        _size = new Label { Modulate = new Color(0.75f, 0.75f, 0.8f) };
        resRow.AddChild(_size);
        Row(grid, "Resolution", resRow);

        _start = new SpinBox { MinValue = 1, MaxValue = 100000, Step = 1, Rounded = true, SelectAllOnFocus = true };
        Row(grid, "Start at frame", _start);

        _trimFrom = new SpinBox { MinValue = 0, Step = 0.1, Suffix = "s", SelectAllOnFocus = true };
        _trimTo = new SpinBox { MinValue = 0, Step = 0.1, Suffix = "s", SelectAllOnFocus = true };
        _trimRow = new HBoxContainer();
        _trimRow.AddChild(_trimFrom);
        _trimRow.AddChild(new Label { Text = "to" });
        _trimRow.AddChild(_trimTo);
        _trimLabel = Row(grid, "Use", _trimRow);

        _audio = new CheckBox { Text = "Import its sound" };
        Row(grid, "", _audio);
        _extend = new CheckBox { Text = "Lengthen the animation to fit", ButtonPressed = true };
        Row(grid, "", _extend);

        Confirmed += () => Accepted?.Invoke(Options);
    }

    private static Label Row(GridContainer grid, string label, Control field)
    {
        var l = new Label { Text = label };
        grid.AddChild(l);
        grid.AddChild(field);
        return l;
    }

    /// <summary>
    /// Shows the dialog. <paramref name="duration"/> null = an image sequence (no trim); <paramref name="canTakeAudio"/>
    /// = the source has sound and ffmpeg can extract it.
    /// </summary>
    public void Open(string info, int srcW, int srcH, int canvasW, int canvasH, double? duration, bool canTakeAudio, int currentFrame)
    {
        _info.Text = info;
        (_srcW, _srcH) = (srcW, srcH);
        double scale = Math.Min(1.0, Math.Min((double)canvasW / srcW, (double)canvasH / srcH)); // never upscale on import
        (_fitW, _fitH) = (Math.Max(1, (int)Math.Round(srcW * scale)), Math.Max(1, (int)Math.Round(srcH * scale)));
        _start.Value = currentFrame + 1;
        _trimRow.Visible = _trimLabel.Visible = duration is not null;
        if (duration is { } d)
        {
            _trimFrom.MaxValue = _trimTo.MaxValue = Math.Max(0.1, d);
            _trimFrom.Value = 0;
            _trimTo.Value = d;
        }
        _audio.Disabled = !canTakeAudio;
        _audio.ButtonPressed = canTakeAudio;
        UpdateSize();
        PopupCentered(new Vector2I(520, 0));
    }

    /// <summary>Stored frame size for the chosen resolution.</summary>
    public (int W, int H) FrameSize
    {
        get
        {
            int div = 1 << Math.Max(0, _resolution.Selected);
            return (Math.Max(1, _fitW / div), Math.Max(1, _fitH / div));
        }
    }

    public VideoImportOptions Options => new(
        _timing.Selected + 1, 1 << Math.Max(0, _resolution.Selected), (int)_start.Value - 1,
        _trimRow.Visible ? _trimFrom.Value : 0,
        _trimRow.Visible && _trimTo.Value < _trimTo.MaxValue - 0.001 ? _trimTo.Value : null,
        _audio.ButtonPressed && !_audio.Disabled, _extend.ButtonPressed);

    private void UpdateSize()
    {
        var (w, h) = FrameSize;
        _size.Text = $"  {w} × {h} px  (source {_srcW} × {_srcH})";
        ResetSize();
    }
}
