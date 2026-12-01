using System;
using Godot;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.App.Files;

/// <summary>What File → New creates.</summary>
public sealed record NewDocumentSettings(int Width = 1920, int Height = 1080, int Fps = 24, int FrameCount = 24, bool WhitePaper = true)
{
    /// <summary>A "Paper" layer (white, or none for a transparent canvas) under an empty "Layer 1", which becomes active.</summary>
    public Document Build()
    {
        var b = new DocumentBuilder(Width, Height, Fps, FrameCount);
        if (WhitePaper)
        {
            var paper = new uint[Width * Height];
            Array.Fill(paper, Rgba.Pack(255, 255, 255, 255));
            b.AddRasterLayer("Paper", 1f, paper);
        }
        return b.AddRasterLayer("Layer 1").Build();
    }
}

/// <summary>File → New: size preset or custom size, frame rate, length, background.</summary>
public partial class NewDocumentDialog : ConfirmationDialog
{
    private static readonly (string Name, int W, int H)[] Presets =
    {
        ("HD 1920 × 1080", 1920, 1080),
        ("HD 1280 × 720", 1280, 720),
        ("4K 3840 × 2160", 3840, 2160),
        ("Square 1080 × 1080", 1080, 1080),
        ("Custom", 0, 0),
    };
    private const int MaxSide = 8192;

    private OptionButton _preset = null!, _background = null!;
    private SpinBox _width = null!, _height = null!, _fps = null!, _length = null!;
    private bool _syncing;

    /// <summary>Raised with the chosen settings when the user presses Create.</summary>
    public event Action<NewDocumentSettings>? Accepted;

    public override void _Ready()
    {
        Title = "New document";
        OkButtonText = "Create";
        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 12);
        grid.AddThemeConstantOverride("v_separation", 8);
        AddChild(grid);

        _preset = new OptionButton();
        foreach (var p in Presets) _preset.AddItem(p.Name);
        _preset.ItemSelected += i => ApplyPreset((int)i);
        Row(grid, "Size", _preset);
        _width = Spin(1, MaxSide, 1920, "px");
        _height = Spin(1, MaxSide, 1080, "px");
        _width.ValueChanged += _ => SizeEdited();
        _height.ValueChanged += _ => SizeEdited();
        Row(grid, "Width", _width);
        Row(grid, "Height", _height);
        _fps = Spin(1, 120, 24, "fps");
        _length = Spin(1, 100000, 24, "frames");
        Row(grid, "Frame rate", _fps);
        Row(grid, "Length", _length);
        _background = new OptionButton();
        _background.AddItem("White paper layer");
        _background.AddItem("Transparent");
        Row(grid, "Background", _background);

        Confirmed += () => Accepted?.Invoke(new NewDocumentSettings(
            (int)_width.Value, (int)_height.Value, (int)_fps.Value, (int)_length.Value, _background.Selected == 0));
    }

    private static void Row(GridContainer grid, string label, Control field)
    {
        grid.AddChild(new Label { Text = label });
        field.CustomMinimumSize = new Vector2(220, 0);
        grid.AddChild(field);
    }

    private static SpinBox Spin(int min, int max, int value, string suffix) =>
        new() { MinValue = min, MaxValue = max, Value = value, Step = 1, Rounded = true, Suffix = suffix, SelectAllOnFocus = true };

    private void ApplyPreset(int i)
    {
        if (Presets[i].W == 0) return;
        _syncing = true;
        _width.Value = Presets[i].W;
        _height.Value = Presets[i].H;
        _syncing = false;
    }

    private void SizeEdited()
    {
        if (_syncing) return;
        int match = Array.FindIndex(Presets, p => p.W == (int)_width.Value && p.H == (int)_height.Value);
        _preset.Select(match >= 0 ? match : Presets.Length - 1);
    }
}
