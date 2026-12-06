using System;
using Godot;
using Gopaint.Core.Export;
using Gopaint.Core.Imaging;

namespace Gopaint.App.Files;

/// <summary>
/// File → Export animation / Export image: format (PNG sequence, GIF, APNG, sprite sheet, or through ffmpeg MP4 /
/// WebM / ProRes / WebP; a single PNG for an image), frame range (shown 1-based), scale, transparent background or a
/// background colour, GIF dithering, video quality and encoder speed, the sprite sheet layout, and — for the ffmpeg
/// formats — whether ffmpeg was found.
/// Rows that don't apply to the chosen format are hidden. "Export…" raises <see cref="Accepted"/>; the controller then
/// asks where to save.
/// </summary>
public partial class ExportDialog : ConfirmationDialog
{
    private static readonly (ExportFormat Format, string Label)[] AnimationFormats =
    {
        (ExportFormat.PngSequence, "PNG sequence"),
        (ExportFormat.Gif, "GIF animation"),
        (ExportFormat.Apng, "Animated PNG (APNG)"),
        (ExportFormat.SpriteSheet, "Sprite sheet (PNG grid)"),
        (ExportFormat.Mp4, "MP4 video (H.264, ffmpeg)"),
        (ExportFormat.WebM, "WebM video (VP9, ffmpeg)"),
        (ExportFormat.ProRes, "ProRes 4444 .mov (ffmpeg)"),
        (ExportFormat.WebP, "Animated WebP (ffmpeg)"),
    };

    private OptionButton _format = null!, _range = null!, _scale = null!, _dither = null!, _quality = null!, _speed = null!;
    private Label _ditherLabel = null!, _qualityLabel = null!, _speedLabel = null!;
    private SpinBox _from = null!, _to = null!;
    private CheckBox _transparent = null!;
    private ColorPickerButton _background = null!;
    private Label _size = null!, _ffmpeg = null!, _rangeLabel = null!, _formatLabel = null!, _ffmpegLabel = null!;
    private Button _locate = null!;
    private HBoxContainer _rangeRow = null!, _ffmpegRow = null!;
    private Control[] _sheetRows = null!;
    private CheckBox _sheetAuto = null!, _sheetSkipHolds = null!, _sheetTrim = null!, _sheetJson = null!;
    private SpinBox _sheetColumns = null!, _sheetPadding = null!;
    private int _docW, _docH, _frameCount, _frame;
    private bool _image;

    /// <summary>Raised with the options when the user presses Export….</summary>
    public event Action<ExportOptions>? Accepted;
    /// <summary>"Set up ffmpeg…" was pressed.</summary>
    public event Action? SetUpFfmpeg;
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
        foreach (var (format, label) in AnimationFormats) _format.AddItem(label, (int)format);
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

        _dither = new OptionButton
        {
            TooltipText = "For colours the GIF palette (255 colours) lacks: soft shading and gradients.\n" +
                          "Pattern stays still from frame to frame; Diffusion is smoother but shimmers where frames change.\n" +
                          "Ignored when the animation has 255 colours or fewer.",
        };
        _dither.AddItem("None", (int)GifDither.None);
        _dither.AddItem("Pattern (ordered)", (int)GifDither.Pattern);
        _dither.AddItem("Diffusion (Floyd–Steinberg)", (int)GifDither.Diffusion);
        _ditherLabel = Row(grid, "Dithering", _dither);

        _quality = new OptionButton();
        _quality.AddItem("Best", (int)VideoQuality.Best);
        _quality.AddItem("High", (int)VideoQuality.High);
        _quality.AddItem("Medium", (int)VideoQuality.Medium);
        _quality.AddItem("Small file", (int)VideoQuality.Small);
        _qualityLabel = Row(grid, "Quality", _quality);
        _speed = new OptionButton { TooltipText = "Slower encoding makes a smaller file at the same quality." };
        _speed.AddItem("Fast", (int)EncodeSpeed.Fast);
        _speed.AddItem("Medium", (int)EncodeSpeed.Medium);
        _speed.AddItem("Slow (smaller)", (int)EncodeSpeed.Slow);
        _speedLabel = Row(grid, "Encoding", _speed);

        _sheetAuto = new CheckBox { Text = "Auto", ButtonPressed = true, TooltipText = "A grid as close to square as possible" };
        _sheetColumns = new SpinBox { MinValue = 1, MaxValue = SpriteSheetOptions.MaxColumns, Step = 1, Rounded = true, Value = 8, SelectAllOnFocus = true,
            TooltipText = "1 = one column (vertical strip); as many as there are frames = one row" };
        _sheetAuto.Toggled += _ => UpdateControls();
        _sheetColumns.ValueChanged += _ => UpdateControls();
        var columnsRow = new HBoxContainer();
        columnsRow.AddChild(_sheetAuto);
        columnsRow.AddChild(_sheetColumns);
        var columnsLabel = Row(grid, "Columns", columnsRow);
        _sheetPadding = new SpinBox { MinValue = 0, MaxValue = 64, Step = 1, Rounded = true, Suffix = "px", SelectAllOnFocus = true,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin,
            TooltipText = "Empty pixels between cells and around the edge, so neighbouring frames don't bleed when the sheet is filtered" };
        _sheetPadding.ValueChanged += _ => UpdateControls();
        var paddingLabel = Row(grid, "Padding", _sheetPadding);
        _sheetSkipHolds = new CheckBox { Text = "One cell per drawing (skip held frames)", ButtonPressed = true,
            TooltipText = "Held frames and drawings that come back (cycles) share a cell; the JSON says how long each is shown.\nOff: one cell per frame." };
        _sheetSkipHolds.Toggled += _ => UpdateControls();
        var skipLabel = Row(grid, "", _sheetSkipHolds);
        _sheetTrim = new CheckBox { Text = "Trim to content" };
        var trimLabel = Row(grid, "", _sheetTrim);
        _sheetJson = new CheckBox { Text = "Write JSON data (cells, frame order, timing)", ButtonPressed = true };
        var jsonLabel = Row(grid, "", _sheetJson);
        _sheetRows = new Control[]
        {
            columnsLabel, columnsRow, paddingLabel, _sheetPadding,
            skipLabel, _sheetSkipHolds, trimLabel, _sheetTrim, jsonLabel, _sheetJson,
        };

        _ffmpeg = new Label { MouseFilter = Control.MouseFilterEnum.Stop, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(260, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _locate = new Button { Text = "Set up ffmpeg…", SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        _locate.Pressed += () => SetUpFfmpeg?.Invoke();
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
        if (Enum.TryParse<ExportFormat>(prefs.Format, out var f) && Array.Exists(AnimationFormats, a => a.Format == f))
            _format.Select(_format.GetItemIndex((int)f));
        _dither.Select(_dither.GetItemIndex((int)(Enum.TryParse<GifDither>(prefs.Dither, out var d) ? d : GifDither.None)));
        _quality.Select(_quality.GetItemIndex((int)(Enum.TryParse<VideoQuality>(prefs.Quality, out var q) ? q : VideoQuality.High)));
        _speed.Select(_speed.GetItemIndex((int)(Enum.TryParse<EncodeSpeed>(prefs.Speed, out var sp) ? sp : EncodeSpeed.Medium)));
        _range.Select(0);
        _from.MaxValue = _to.MaxValue = frameCount;
        _from.Value = 1;
        _to.Value = frameCount;
        int scale = Array.IndexOf(ExportOptions.ScalePresets, prefs.Scale);
        _scale.Select(scale >= 0 ? scale : Array.IndexOf(ExportOptions.ScalePresets, 1f));
        _transparent.ButtonPressed = prefs.Transparent;
        _sheetAuto.ButtonPressed = prefs.SheetColumns <= 0;
        if (prefs.SheetColumns > 0) _sheetColumns.Value = prefs.SheetColumns;
        _sheetPadding.Value = prefs.SheetPadding;
        _sheetSkipHolds.ButtonPressed = prefs.SheetSkipHolds;
        _sheetTrim.ButtonPressed = prefs.SheetTrim;
        _sheetJson.ButtonPressed = prefs.SheetJson;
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
                _transparent.ButtonPressed && Format.SupportsTransparency(), bg,
                (GifDither)_dither.GetSelectedId(), (VideoQuality)_quality.GetSelectedId(), (EncodeSpeed)_speed.GetSelectedId(),
                Format == ExportFormat.SpriteSheet ? Sheet : null);
        }
    }

    private SpriteSheetOptions Sheet => new(
        _sheetAuto.ButtonPressed ? 0 : (int)_sheetColumns.Value, (int)_sheetPadding.Value,
        _sheetSkipHolds.ButtonPressed, _sheetTrim.ButtonPressed, _sheetJson.ButtonPressed);

    /// <summary>The choices to remember.</summary>
    public ExportPrefs Prefs(ExportPrefs previous) => new()
    {
        Format = _image ? previous.Format : Format.ToString(),
        Scale = ExportOptions.ScalePresets[Math.Max(0, _scale.Selected)],
        Transparent = _transparent.ButtonPressed,
        Background = _background.Color.ToHtml(false).ToUpperInvariant(),
        Dither = ((GifDither)_dither.GetSelectedId()).ToString(),
        Quality = ((VideoQuality)_quality.GetSelectedId()).ToString(),
        Speed = ((EncodeSpeed)_speed.GetSelectedId()).ToString(),
        SheetColumns = _sheetAuto.ButtonPressed ? 0 : (int)_sheetColumns.Value,
        SheetPadding = (int)_sheetPadding.Value,
        SheetSkipHolds = _sheetSkipHolds.ButtonPressed,
        SheetTrim = _sheetTrim.ButtonPressed,
        SheetJson = _sheetJson.ButtonPressed,
        Folder = previous.Folder,
    };

    /// <summary>The last three parts of a path (…/ffmpeg-9.1-full_build/bin/ffmpeg.exe): the full one is the tooltip.</summary>
    private static string ShortPath(string path)
    {
        var parts = path.Split(new[] { System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length <= 3 ? path : "…" + System.IO.Path.DirectorySeparatorChar + string.Join(System.IO.Path.DirectorySeparatorChar, parts[^3..]);
    }

    public void UpdateControls()
    {
        var format = Format;
        bool alpha = format.SupportsTransparency(), ffmpegFormat = format.UsesFfmpeg();
        _format.Visible = _formatLabel.Visible = !_image;
        _rangeRow.Visible = _rangeLabel.Visible = !_image;
        _from.Editable = _to.Editable = _range.Selected == 1;
        _transparent.Disabled = !alpha;
        _transparent.TooltipText = alpha ? "" : "MP4 has no transparency: it always uses the background colour (WebM, ProRes and WebP keep it)";
        _background.Disabled = _transparent.ButtonPressed && alpha;
        _dither.Visible = _ditherLabel.Visible = format == ExportFormat.Gif;
        _quality.Visible = _qualityLabel.Visible = format.HasQuality();
        _speed.Visible = _speedLabel.Visible = format.HasQuality();
        _quality.TooltipText = format == ExportFormat.WebP ? "Best is lossless" : "";
        var options = Options;
        var (w, h) = options.OutputSize(_docW, _docH);
        _size.Text = $"  {w} × {h} px";
        bool sheet = format == ExportFormat.SpriteSheet;
        foreach (var c in _sheetRows) c.Visible = sheet;
        _sheetColumns.Editable = !_sheetAuto.ButtonPressed;
        _sheetTrim.Disabled = !(_transparent.ButtonPressed && alpha);
        _sheetTrim.TooltipText = _sheetTrim.Disabled
            ? "Needs a transparent background: with a background colour every pixel is opaque"
            : "Crop every cell to the area any frame draws on; the JSON \"offset\" says where that area sits in the frame";
        if (sheet)
        {
            // Without rendering, the number of distinct drawings isn't known: show the most it can be.
            var l = SpriteSheet.Layout(options.FrameCount, w, h, options.SheetOrDefault.Columns, options.SheetOrDefault.Padding);
            string most = options.SheetOrDefault.SkipHolds || _sheetTrim.ButtonPressed && !_sheetTrim.Disabled ? "up to " : "";
            _size.Text += $"  ·  sheet {most}{l.Columns} × {l.Rows} cells, {l.WidthLong} × {l.HeightLong} px";
            _size.Modulate = l.TooLarge ? new Color(1f, 0.7f, 0.5f) : new Color(0.75f, 0.75f, 0.8f);
            _size.TooltipText = l.TooLarge ? $"Over {SpriteSheet.MaxSide} px on a side is too large unless held frames or trimming make it smaller." : "";
        }
        else
        {
            _size.Modulate = new Color(0.75f, 0.75f, 0.8f);
            _size.TooltipText = "";
        }

        _ffmpegRow.Visible = _ffmpegLabel.Visible = ffmpegFormat;
        string? ffmpeg = ffmpegFormat ? FfmpegPath() : null;
        _ffmpeg.Text = ffmpeg is not null ? $"Found: {ShortPath(ffmpeg)}" : "Not found: this format needs ffmpeg.";
        _ffmpeg.TooltipText = ffmpeg ?? "";
        _ffmpeg.Modulate = ffmpeg is not null ? new Color(0.75f, 0.9f, 0.75f) : new Color(1f, 0.7f, 0.5f);
        _locate.Text = ffmpeg is null ? "Set up ffmpeg…" : "Change…";
        GetOkButton().Disabled = ffmpegFormat && ffmpeg is null;
        ResetSize();
    }
}
