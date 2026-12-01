using System;
using Godot;
using Gopaint.Core.Export;
using Gopaint.Core.Imaging;

namespace Gopaint.App.Files;

/// <summary>
/// File → Export animation / Export image: format (PNG sequence, GIF or MP4; a single PNG for an image), frame range
/// (shown 1-based), scale, transparent background or a background colour, and — for MP4 — where ffmpeg is.
/// "Export…" raises <see cref="Accepted"/>; the controller then asks where to save.
/// </summary>
public partial class ExportDialog : ConfirmationDialog
{
    private static readonly ExportFormat[] AnimationFormats = { ExportFormat.PngSequence, ExportFormat.Gif, ExportFormat.Mp4 };

    private OptionButton _format = null!, _range = null!, _scale = null!;
    private SpinBox _from = null!, _to = null!;
    private CheckBox _transparent = null!;
    private ColorPickerButton _background = null!;
    private Label _size = null!, _ffmpeg = null!, _rangeLabel = null!, _formatLabel = null!, _ffmpegLabel = null!;
    private Button _locate = null!;
    private HBoxContainer _rangeRow = null!, _ffmpegRow = null!;
    private int _docW, _docH, _frameCount, _frame;
    private bool _image;

    /// <summary>Raised with the options when the user presses Export….</summary>
    public event Action<ExportOptions>? Accepted;
    /// <summary>"Locate ffmpeg…" was pressed.</summary>
    public event Action? LocateFfmpeg;
    /// <summary>Where ffmpeg was found (null: not found); set by the controller before showing MP4.</summary>
    public Func<string?> FfmpegPath { get; set; } = () => null;

    public override void _Ready()
    {
        OkButtonText = "Export…";
        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 12);
        grid.AddThemeConstantOverride("v_separation", 8);
        AddChild(grid);

        _format = new OptionButton();
        _format.AddItem("PNG sequence", (int)ExportFormat.PngSequence);
        _format.AddItem("GIF animation", (int)ExportFormat.Gif);
        _format.AddItem("MP4 video (ffmpeg)", (int)ExportFormat.Mp4);
        _format.ItemSelected += _ => UpdateControls();
        _formatLabel = Row(grid, "Format", _format);

        _range = new OptionButton();
        _range.AddItem("All frames");
        _range.AddItem("Frames");
        _range.ItemSelected += _ => UpdateControls();
        _from = new SpinBox { MinValue = 1, Step = 1, Rounded = true, SelectAllOnFocus = true };
        _to = new SpinBox { MinValue = 1, Step = 1, Rounded = true, SelectAllOnFocus = true };
        _from.ValueChanged += v => { if (_to.Value < v) _to.Value = v; };
        _to.ValueChanged += v => { if (_from.Value > v) _from.Value = v; };
        _rangeRow = new HBoxContainer();
        _rangeRow.AddChild(_range);
        _rangeRow.AddChild(_from);
        _rangeRow.AddChild(new Label { Text = "to" });
        _rangeRow.AddChild(_to);
        _rangeLabel = Row(grid, "Range", _rangeRow);

        _scale = new OptionButton();
        foreach (var s in ExportOptions.ScalePresets) _scale.AddItem($"{s * 100:0}%");
        _scale.ItemSelected += _ => UpdateControls();
        var scaleRow = new HBoxContainer();
        scaleRow.AddChild(_scale);
        _size = new Label { Modulate = new Color(0.75f, 0.75f, 0.8f) };
        scaleRow.AddChild(_size);
        Row(grid, "Scale", scaleRow);

        _transparent = new CheckBox { Text = "Transparent background" };
        _transparent.Toggled += _ => UpdateControls();
        Row(grid, "", _transparent);
        _background = new ColorPickerButton { Color = Colors.White, EditAlpha = false, CustomMinimumSize = new Vector2(60, 0) };
        Row(grid, "Background", _background);

        _ffmpeg = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(260, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _locate = new Button { Text = "Locate ffmpeg…", SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        _locate.Pressed += () => LocateFfmpeg?.Invoke();
        _ffmpegRow = new HBoxContainer();
        _ffmpegRow.AddChild(_ffmpeg);
        _ffmpegRow.AddChild(_locate);
        _ffmpegLabel = Row(grid, "ffmpeg", _ffmpegRow);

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
    /// Shows the dialog for a whole animation (<paramref name="image"/> false) or the current frame as one PNG,
    /// starting from <paramref name="prefs"/>.
    /// </summary>
    public void Open(bool image, int docW, int docH, int frameCount, int currentFrame, ExportPrefs prefs)
    {
        _image = image;
        (_docW, _docH, _frameCount, _frame) = (docW, docH, frameCount, currentFrame);
        Title = image ? $"Export image (frame {currentFrame + 1})" : "Export animation";
        if (Enum.TryParse<ExportFormat>(prefs.Format, out var f) && Array.IndexOf(AnimationFormats, f) >= 0)
            _format.Select(_format.GetItemIndex((int)f));
        _range.Select(0);
        _from.MaxValue = _to.MaxValue = frameCount;
        _from.Value = 1;
        _to.Value = frameCount;
        int scale = Array.IndexOf(ExportOptions.ScalePresets, prefs.Scale);
        _scale.Select(scale >= 0 ? scale : Array.IndexOf(ExportOptions.ScalePresets, 1f));
        _transparent.ButtonPressed = prefs.Transparent;
        _background.Color = Color.FromHtml("#" + prefs.Background);
        UpdateControls();
        PopupCentered(new Vector2I(520, 0));
    }

    /// <summary>Picks a format as if chosen in the list (dev automation).</summary>
    public void SelectFormat(ExportFormat format)
    {
        _format.Select(_format.GetItemIndex((int)format));
        UpdateControls();
    }

    public ExportFormat Format => _image ? ExportFormat.Png : (ExportFormat)_format.GetSelectedId();

    public ExportOptions Options
    {
        get
        {
            bool all = _image || _range.Selected == 0;
            int first = _image ? _frame : all ? 0 : (int)_from.Value - 1;
            int last = _image ? _frame : all ? _frameCount - 1 : (int)_to.Value - 1;
            var c = _background.Color;
            uint bg = Rgba.Pack((byte)c.R8, (byte)c.G8, (byte)c.B8, 255);
            return new ExportOptions(Format, first, last, ExportOptions.ScalePresets[Math.Max(0, _scale.Selected)],
                _transparent.ButtonPressed && Format != ExportFormat.Mp4, bg);
        }
    }

    /// <summary>The choices to remember.</summary>
    public ExportPrefs Prefs(ExportPrefs previous) => new()
    {
        Format = _image ? previous.Format : Format.ToString(),
        Scale = ExportOptions.ScalePresets[Math.Max(0, _scale.Selected)],
        Transparent = _transparent.ButtonPressed,
        Background = _background.Color.ToHtml(false).ToUpperInvariant(),
        Folder = previous.Folder,
    };

    public void UpdateControls()
    {
        bool mp4 = Format == ExportFormat.Mp4;
        _format.Visible = _formatLabel.Visible = !_image;
        _rangeRow.Visible = _rangeLabel.Visible = !_image;
        _from.Editable = _to.Editable = _range.Selected == 1;
        _transparent.Disabled = mp4;
        _transparent.TooltipText = mp4 ? "MP4 has no transparency: it always uses the background colour" : "";
        _background.Disabled = _transparent.ButtonPressed && !mp4;
        var (w, h) = Options.OutputSize(_docW, _docH);
        _size.Text = $"  {w} × {h} px";

        _ffmpegRow.Visible = _ffmpegLabel.Visible = mp4;
        string? ffmpeg = mp4 ? FfmpegPath() : null;
        _ffmpeg.Text = ffmpeg is not null
            ? $"Found: {ffmpeg}"
            : "Not found. Install it (e.g. winget install Gyan.FFmpeg) or locate ffmpeg.exe.";
        _ffmpeg.Modulate = ffmpeg is not null ? new Color(0.75f, 0.9f, 0.75f) : new Color(1f, 0.7f, 0.5f);
        GetOkButton().Disabled = mp4 && ffmpeg is null;
        ResetSize();
    }
}
