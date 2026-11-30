using System;
using System.Text;
using Godot;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.App.Layers;

/// <summary>
/// Temporary layer panel (until the M6 dock shell): active-layer settings on top, the stack (top layer first)
/// below, and add / duplicate / move / delete buttons. Every change goes through <see cref="AppState"/> as a
/// command. Built from containers in code.
/// <para>
/// Nothing here takes keyboard focus except the name field: in a pen app the canvas keeps the keyboard, so
/// Space / B / E / [ ] never land on a panel button that was clicked last.
/// </para>
/// </summary>
public partial class LayerPanel : PanelContainer
{
    private static readonly Color ActiveRowColor = new(0.26f, 0.38f, 0.58f);
    private static readonly Color RowColor = new(0.2f, 0.2f, 0.23f);
    private static readonly Color DimText = new(0.7f, 0.7f, 0.75f);

    private AppState _app = null!;
    private LineEdit _name = null!;
    private OptionButton _blend = null!;
    private HSlider _opacity = null!;
    private Label _opacityValue = null!;
    private CheckBox _alphaLock = null!;
    private CheckBox _clip = null!;
    private VBoxContainer _rows = null!;
    private Button _delete = null!, _up = null!, _down = null!;

    private bool _opacityDragging;
    private bool _opacityMerge;  // later values of one drag merge into its first undo step
    private string _rowsKey = ""; // what the rows were built from, to skip needless rebuilds

    public override void _Ready()
    {
        _app = AppState.Instance;
        CustomMinimumSize = new Vector2(250, 0);

        var margin = new MarginContainer();
        foreach (var side in new[] { "left", "right", "top", "bottom" }) margin.AddThemeConstantOverride("margin_" + side, 8);
        AddChild(margin);
        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 6);
        margin.AddChild(root);

        root.AddChild(new Label { Text = "Layers", ThemeTypeVariation = "HeaderSmall" });

        _name = new LineEdit { PlaceholderText = "Layer name", SelectAllOnFocus = true };
        _name.TextSubmitted += _ => { CommitName(); _name.ReleaseFocus(); };
        _name.FocusExited += CommitName;
        root.AddChild(_name);

        _blend = new OptionButton { FocusMode = FocusModeEnum.None, TooltipText = "Blend mode" };
        foreach (var mode in Enum.GetValues<BlendMode>())
            _blend.AddItem(mode == BlendMode.Add ? "Add (Linear Dodge)" : mode.ToString(), (int)mode);
        _blend.ItemSelected += i => _app.SetActiveBlendMode((BlendMode)_blend.GetItemId((int)i));
        root.AddChild(_blend);

        var opacityRow = new HBoxContainer();
        opacityRow.AddChild(new Label { Text = "Opacity" });
        _opacity = new HSlider
        {
            MinValue = 0, MaxValue = 100, Step = 1, FocusMode = FocusModeEnum.None,
            SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        _opacity.DragStarted += () => { _opacityDragging = true; _opacityMerge = false; };
        _opacity.DragEnded += _ => { _opacityDragging = false; _opacityMerge = false; };
        _opacity.ValueChanged += OnOpacityChanged;
        opacityRow.AddChild(_opacity);
        _opacityValue = new Label { CustomMinimumSize = new Vector2(40, 0), HorizontalAlignment = HorizontalAlignment.Right };
        opacityRow.AddChild(_opacityValue);
        root.AddChild(opacityRow);

        var toggles = new HBoxContainer();
        _alphaLock = new CheckBox { Text = "Alpha lock", FocusMode = FocusModeEnum.None, TooltipText = "Paint only where pixels exist  ( / )" };
        _alphaLock.Toggled += on => SetActive(p => p with { AlphaLock = on });
        _clip = new CheckBox { Text = "Clip to below", FocusMode = FocusModeEnum.None, TooltipText = "Show only inside the layer below  (Ctrl+Alt+G)" };
        _clip.Toggled += on => SetActive(p => p with { ClipToBelow = on });
        toggles.AddChild(_alphaLock);
        toggles.AddChild(_clip);
        root.AddChild(toggles);

        root.AddChild(new HSeparator());

        var scroll = new ScrollContainer
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            FocusMode = FocusModeEnum.None,
        };
        _rows = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _rows.AddThemeConstantOverride("separation", 2);
        scroll.AddChild(_rows);
        root.AddChild(scroll);

        var buttons = new HBoxContainer();
        buttons.AddChild(MakeButton("+", "New layer  (Ctrl+Shift+N)", _app.AddLayer));
        buttons.AddChild(MakeButton("Dup", "Duplicate layer  (Ctrl+J)", _app.DuplicateActiveLayer));
        _up = MakeButton("Up", "Move layer up  (Ctrl+])", () => _app.MoveActiveLayer(1));
        _down = MakeButton("Down", "Move layer down  (Ctrl+[)", () => _app.MoveActiveLayer(-1));
        _delete = MakeButton("Del", "Delete layer  (Shift+Delete)", _app.DeleteActiveLayer);
        buttons.AddChild(_up);
        buttons.AddChild(_down);
        buttons.AddChild(_delete);
        root.AddChild(buttons);

        _app.StateChanged += Refresh;
        _app.DocumentChanged += Refresh;
        Refresh();
    }

    public override void _ExitTree()
    {
        _app.StateChanged -= Refresh;
        _app.DocumentChanged -= Refresh;
    }

    private static Button MakeButton(string text, string tooltip, Action action)
    {
        var b = new Button { Text = text, TooltipText = tooltip, FocusMode = FocusModeEnum.None, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        b.Pressed += action;
        return b;
    }

    private void SetActive(Func<LayerProperties, LayerProperties> change, bool merge = false)
    {
        if (_app.ActiveLayer is { } layer) _app.SetLayerProperties(layer, change, merge);
    }

    private void OnOpacityChanged(double value)
    {
        _opacityValue.Text = $"{value:0}%";
        SetActive(p => p with { Opacity = (float)(value / 100.0) }, _opacityMerge);
        if (_opacityDragging) _opacityMerge = true;
    }

    private void CommitName()
    {
        string name = _name.Text.Trim();
        if (name.Length > 0) SetActive(p => p with { Name = name });
        else if (_app.ActiveLayer is { } l) _name.Text = l.Name;
    }

    // ---------------------------------------------------------------- view sync

    private void Refresh()
    {
        var doc = _app.Document;
        var active = _app.ActiveLayer;

        // Settings of the active layer — set without signals so syncing never creates commands.
        bool has = active is not null;
        foreach (var c in new Control[] { _name, _blend, _opacity, _alphaLock, _clip })
            if (c is BaseButton b) b.Disabled = !has;
            else if (c is Slider r) r.Editable = has;
            else if (c is LineEdit e) e.Editable = has;
        if (active is not null)
        {
            if (!_name.HasFocus()) _name.Text = active.Name;
            _blend.Select(_blend.GetItemIndex((int)active.BlendMode));
            if (!_opacityDragging) _opacity.SetValueNoSignal(Math.Round(active.Opacity * 100f));
            _opacityValue.Text = $"{active.Opacity * 100f:0}%";
            _alphaLock.SetPressedNoSignal(active.AlphaLock);
            _clip.SetPressedNoSignal(active.ClipToBelow);
        }
        int index = doc is null || active is null ? -1 : doc.IndexOf(active);
        _up.Disabled = doc is null || index < 0 || index >= doc.Layers.Count - 1;
        _down.Disabled = index <= 0;
        _delete.Disabled = doc is null || doc.Layers.Count <= 1;

        var key = RowsKey(doc, active);
        if (key == _rowsKey) return;
        _rowsKey = key;
        RebuildRows(doc, active);
    }

    private static string RowsKey(Document? doc, Layer? active)
    {
        if (doc is null) return "";
        var sb = new StringBuilder();
        foreach (var l in doc.Layers)
            sb.Append(l.Id.Value).Append(ReferenceEquals(l, active) ? '*' : '-').Append(l.Visible ? 'v' : 'h')
              .Append(l.ClipToBelow ? 'c' : '-').Append(l.AlphaLock ? 'a' : '-').Append((int)l.BlendMode)
              .Append(':').Append(l.Opacity.ToString("0.00")).Append(':').Append(l.Name).Append('\n');
        return sb.ToString();
    }

    private void RebuildRows(Document? doc, Layer? active)
    {
        foreach (var child in _rows.GetChildren()) child.QueueFree();
        if (doc is null) return;
        for (int i = doc.Layers.Count - 1; i >= 0; i--) _rows.AddChild(MakeRow(doc.Layers[i], ReferenceEquals(doc.Layers[i], active)));
    }

    private Control MakeRow(Layer layer, bool isActive)
    {
        var panel = new PanelContainer();
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = isActive ? ActiveRowColor : RowColor,
            ContentMarginLeft = 4, ContentMarginRight = 6, ContentMarginTop = 2, ContentMarginBottom = 2,
            CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3,
        });
        var row = new HBoxContainer();
        panel.AddChild(row);

        var visible = new CheckBox { ButtonPressed = layer.Visible, FocusMode = FocusModeEnum.None, TooltipText = "Visible" };
        visible.Toggled += on => _app.SetLayerProperties(layer, p => p with { Visible = on });
        row.AddChild(visible);

        if (layer.ClipToBelow) row.AddChild(new Label { Text = "↳", TooltipText = "Clipped to the layer below" });

        var name = new Button
        {
            Text = layer.Name + (layer.AlphaLock ? "  [α]" : ""),
            Flat = true, FocusMode = FocusModeEnum.None,
            Alignment = HorizontalAlignment.Left, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            SizeFlagsHorizontal = SizeFlags.ExpandFill, ClipText = true,
        };
        if (!layer.Visible) name.Modulate = new Color(1, 1, 1, 0.5f);
        if (layer is RasterLayer raster) name.Pressed += () => _app.SetActiveLayer(raster);
        row.AddChild(name);

        string detail = layer.BlendMode == BlendMode.Normal ? "" : layer.BlendMode.ToString();
        if (layer.Opacity < 1f) detail += (detail.Length > 0 ? " " : "") + $"{layer.Opacity * 100f:0}%";
        if (detail.Length > 0) row.AddChild(new Label { Text = detail, Modulate = DimText });
        return panel;
    }
}
