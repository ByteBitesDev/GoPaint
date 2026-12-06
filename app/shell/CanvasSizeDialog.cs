using System;
using Godot;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.App.Shell;

/// <summary>
/// Image → Canvas size…: a new width and height (optionally linked) and a 3×3 anchor saying which part of the
/// picture stays put — the canvas grows or shrinks around it without scaling anything. Raises <see cref="Accepted"/>
/// with the new canvas as a rectangle in current canvas pixels (for <see cref="AppState.ResizeCanvas"/>).
/// </summary>
public partial class CanvasSizeDialog : ConfirmationDialog
{
    private SpinBox _width = null!, _height = null!;
    private CheckBox _link = null!;
    private Label _summary = null!;
    private readonly Button[] _anchors = new Button[9];
    private int _anchor = 4; // centre
    private int _oldW = 1, _oldH = 1;
    private bool _syncing;

    public event Action<PixelRect>? Accepted;

    public override void _Ready()
    {
        Title = "Canvas size";
        OkButtonText = "Resize";
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 10);
        AddChild(box);

        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 12);
        grid.AddThemeConstantOverride("v_separation", 8);
        box.AddChild(grid);
        _width = Spin();
        _height = Spin();
        _width.ValueChanged += _ => Edited(widthChanged: true);
        _height.ValueChanged += _ => Edited(widthChanged: false);
        grid.AddChild(new Label { Text = "Width" });
        grid.AddChild(_width);
        grid.AddChild(new Label { Text = "Height" });
        grid.AddChild(_height);
        grid.AddChild(new Control());
        _link = new CheckBox { Text = "Keep proportions" };
        grid.AddChild(_link);

        grid.AddChild(new Label { Text = "Anchor", SizeFlagsVertical = Control.SizeFlags.ShrinkBegin });
        var anchors = new GridContainer { Columns = 3 };
        var group = new ButtonGroup();
        for (int i = 0; i < 9; i++)
        {
            int index = i;
            var b = new Button { ToggleMode = true, ButtonGroup = group, CustomMinimumSize = new Vector2(30, 30), TooltipText = "Keep this part in place" };
            b.Pressed += () => { _anchor = index; UpdateSummary(); };
            _anchors[i] = b;
            anchors.AddChild(b);
        }
        grid.AddChild(anchors);

        _summary = new Label { Modulate = new Color(1, 1, 1, 0.75f) };
        box.AddChild(_summary);

        Confirmed += () => Accepted?.Invoke(NewRect());
    }

    private static SpinBox Spin() => new()
    {
        MinValue = 1, MaxValue = ResizeCanvasCommand.MaxSide, Step = 1, Rounded = true, Suffix = "px", SelectAllOnFocus = true,
        CustomMinimumSize = new Vector2(160, 0),
    };

    /// <summary>Shows the dialog for a canvas of <paramref name="width"/> × <paramref name="height"/>.</summary>
    public void Open(int width, int height)
    {
        _oldW = width;
        _oldH = height;
        _syncing = true;
        _width.Value = width;
        _height.Value = height;
        _syncing = false;
        _anchors[_anchor].ButtonPressed = true;
        UpdateSummary();
        PopupCentered();
    }

    private void Edited(bool widthChanged)
    {
        if (_syncing) return;
        if (_link.ButtonPressed)
        {
            _syncing = true;
            if (widthChanged) _height.Value = Math.Max(1, Math.Round(_width.Value * _oldH / _oldW));
            else _width.Value = Math.Max(1, Math.Round(_height.Value * _oldW / _oldH));
            _syncing = false;
        }
        UpdateSummary();
    }

    /// <summary>The new canvas in current canvas pixels: the anchor's part keeps its place.</summary>
    private PixelRect NewRect()
    {
        int w = (int)_width.Value, h = (int)_height.Value;
        int col = _anchor % 3, row = _anchor / 3;
        int x = col == 0 ? 0 : col == 1 ? (_oldW - w) / 2 : _oldW - w;
        int y = row == 0 ? 0 : row == 1 ? (_oldH - h) / 2 : _oldH - h;
        return new PixelRect(x, y, w, h);
    }

    private void UpdateSummary()
    {
        var r = NewRect();
        string Change(int d) => d == 0 ? "unchanged" : d > 0 ? $"+{d} px" : $"{d} px";
        _summary.Text = $"{_oldW} × {_oldH}  →  {r.Width} × {r.Height}\nwidth {Change(r.Width - _oldW)}, height {Change(r.Height - _oldH)}";
    }
}
