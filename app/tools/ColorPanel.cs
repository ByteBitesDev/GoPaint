using Godot;
using Gopaint.Core.Imaging;

namespace Gopaint.App.Tools;

/// <summary>
/// Foreground colour picker (until the M6 dock shell): Godot's built-in <see cref="ColorPicker"/> as an HSV wheel
/// with hex field and swatches. Alpha is off — brush opacity is a brush setting — and the screen sampler is hidden
/// because the eyedropper (I / Alt) picks from the canvas.
/// </summary>
public partial class ColorPanel : PanelContainer
{
    private AppState _app = null!;
    private ColorPicker _picker = null!;
    private bool _syncing;

    public override void _Ready()
    {
        _app = AppState.Instance;
        var margin = new MarginContainer();
        foreach (var side in new[] { "left", "right", "top", "bottom" }) margin.AddThemeConstantOverride("margin_" + side, 8);
        AddChild(margin);
        var root = new VBoxContainer();
        margin.AddChild(root);

        _picker = new ColorPicker
        {
            EditAlpha = false,
            PickerShape = ColorPicker.PickerShapeType.HsvWheel,
            SamplerVisible = false,
            ColorModesVisible = false,
            SlidersVisible = false,
            HexVisible = true,
            PresetsVisible = true,
            CanAddSwatches = true,
        };
        // A smaller wheel than the default 256 px, so the layer list keeps room in a 900 px tall window.
        _picker.AddThemeConstantOverride("sv_width", 150);
        _picker.AddThemeConstantOverride("sv_height", 150);
        _picker.ColorChanged += c =>
        {
            if (_syncing) return;
            _app.SetForeground(Rgba.Pack((byte)c.R8, (byte)c.G8, (byte)c.B8, 255));
        };
        root.AddChild(_picker);

        _app.StateChanged += Refresh;
        Refresh();
    }

    // Panels are reparented when docked elsewhere: unsubscribe only when actually freed, not on every tree exit.
    public override void _Notification(int what)
    {
        if (what == NotificationPredelete && _app is not null) _app.StateChanged -= Refresh;
    }

    private void Refresh()
    {
        uint fg = _app.Foreground;
        var color = Color.Color8(Rgba.R(fg), Rgba.G(fg), Rgba.B(fg));
        if (_picker.Color.ToRgba32() == color.ToRgba32()) return; // don't disturb the picker's own hue while dragging greys
        _syncing = true;
        try { _picker.Color = color; }
        finally { _syncing = false; }
    }
}
