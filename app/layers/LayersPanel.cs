using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Godot;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.App.Layers;

/// <summary>
/// Layers dock panel: active-layer name / blend mode / opacity on top, then a <see cref="Tree"/> with one row per
/// layer (top layer first, group members nested under their group, which folds): visibility check, thumbnail +
/// name, alpha-lock and clip checks. Ctrl/Shift-click multi-selects; the clicked row is the active layer (a group
/// row selects the group, which tools don't paint on). Dragging rows moves the whole selection as a block: between
/// rows, or onto a group row to put it on top inside that group. Every change goes through <see cref="AppState"/>
/// as one command.
/// <para>
/// Thumbnails show each layer's drawing at the current frame (a group: its members composited); they get one step
/// smaller per nesting level so names inside groups keep their room. A new row (a new layer, an opened file) gets
/// its thumbnail at once; after that they are re-rendered lazily (a short timer after edits, frame changes, or the
/// end of playback) so painting and playback never wait for them.
/// </para>
/// </summary>
public partial class LayersPanel : PanelContainer
{
    private const int ColVisible = 0, ColName = 1, ColAlpha = 2, ColClip = 3;
    private const int ThumbMaxW = 52, ThumbMaxH = 30, ThumbMinW = 28, ThumbStepW = 10;
    private const string DragKind = "gp_layers";
    private static readonly Color DimText = new(0.65f, 0.65f, 0.7f);

    private AppState _app = null!;
    private LineEdit _name = null!;
    private OptionButton _blend = null!;
    private HSlider _opacity = null!;
    private Label _opacityValue = null!, _message = null!;
    private Tree _tree = null!;
    private Button _merge = null!, _delete = null!;
    private int _passThroughIndex;
    private static readonly Color GroupRow = new(1f, 1f, 1f, 0.05f);

    private readonly Dictionary<Layer, TreeItem> _items = new();
    private readonly Dictionary<Layer, ImageTexture> _thumbs = new();
    private readonly HashSet<Layer> _dirtyThumbs = new();
    private bool _thumbTimerPending;
    private Document? _doc;
    private string _structureKey = "";
    private bool _syncing, _selectionSyncQueued, _opacityDragging, _opacityMerge;

    public override void _Ready()
    {
        _app = AppState.Instance;
        CustomMinimumSize = new Vector2(280, 0);
        var margin = new MarginContainer();
        foreach (var side in new[] { "left", "right", "top", "bottom" }) margin.AddThemeConstantOverride("margin_" + side, 6);
        AddChild(margin);
        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 5);
        margin.AddChild(root);

        _name = new LineEdit { PlaceholderText = "Layer name", SelectAllOnFocus = true };
        _name.TextSubmitted += _ => { CommitName(); _name.ReleaseFocus(); };
        _name.FocusExited += CommitName;
        root.AddChild(_name);

        var row = new HBoxContainer();
        _blend = new OptionButton { FocusMode = FocusModeEnum.None, TooltipText = "Blend mode", SizeFlagsHorizontal = SizeFlags.ExpandFill };
        foreach (var mode in Enum.GetValues<BlendMode>())
            _blend.AddItem(mode switch { BlendMode.Add => "Add (Linear Dodge)", BlendMode.PassThrough => "Pass through", _ => mode.ToString() }, (int)mode);
        _passThroughIndex = _blend.GetItemIndex((int)BlendMode.PassThrough);
        _blend.ItemSelected += i => { if (!_syncing) _app.SetActiveBlendMode((BlendMode)_blend.GetItemId((int)i)); };
        row.AddChild(_blend);
        root.AddChild(row);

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

        _tree = new Tree
        {
            Columns = 4, HideRoot = true, SelectMode = Tree.SelectModeEnum.Multi, FocusMode = FocusModeEnum.None,
            SizeFlagsVertical = SizeFlags.ExpandFill, AllowReselect = true, ScrollHorizontalEnabled = false,
            ColumnTitlesVisible = true,
        };
        _tree.AddThemeConstantOverride("item_margin", 12); // indent per nesting level (default 16)
        _tree.SetColumnTitle(ColVisible, "Vis");
        _tree.SetColumnTitle(ColName, "Layer");
        _tree.SetColumnTitle(ColAlpha, "α");
        _tree.SetColumnTitle(ColClip, "Clip");
        foreach (int c in new[] { ColVisible, ColAlpha, ColClip })
        {
            _tree.SetColumnExpand(c, false);
            _tree.SetColumnCustomMinimumWidth(c, 30);
        }
        _tree.SetColumnExpand(ColName, true);
        _tree.CreateItem(); // hidden root
        _tree.MultiSelected += (_, _, _) => QueueSelectionSync();
        _tree.ItemEdited += OnItemEdited;
        _tree.ItemCollapsed += item =>
        {
            if (!_syncing && LayerOf(item) is GroupLayer g) _app.SetCollapsed(g, item.Collapsed);
        };
        _tree.SetDragForwarding(Callable.From<Vector2, Variant>(GetDragData), Callable.From<Vector2, Variant, bool>(CanDrop),
            Callable.From<Vector2, Variant>(Drop));
        root.AddChild(_tree);

        var buttons = new HBoxContainer();
        buttons.AddChild(MakeButton("+", "New layer  (Ctrl+Shift+N)", _app.AddLayer));
        buttons.AddChild(MakeButton("Group", "Put the selected layers in a new group  (Ctrl+G)\nUngroup: Ctrl+Shift+G", _app.GroupSelected));
        buttons.AddChild(MakeButton("Dup", "Duplicate selected layers  (Ctrl+J)", _app.DuplicateSelected));
        _merge = MakeButton("Merge", "", OnMergePressed);
        buttons.AddChild(_merge);
        _delete = MakeButton("Del", "Delete selected layers  (Shift+Delete)", _app.DeleteSelected);
        buttons.AddChild(_delete);
        root.AddChild(buttons);
        _message = new Label { Modulate = new Color(1f, 0.75f, 0.5f), AutowrapMode = TextServer.AutowrapMode.WordSmart, Visible = false };
        root.AddChild(_message);

        _app.StateChanged += Refresh;
        _app.DocumentChanged += OnDocumentChanged;
        _app.FrameChanged += MarkAllThumbsDirty;
        OnDocumentChanged();
    }

    private void Unsubscribe()
    {
        _app.StateChanged -= Refresh;
        _app.DocumentChanged -= OnDocumentChanged;
        _app.FrameChanged -= MarkAllThumbsDirty;
        Subscribe(null);
    }

    private static Button MakeButton(string text, string tooltip, Action action)
    {
        var b = new Button { Text = text, TooltipText = tooltip, FocusMode = FocusModeEnum.None, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        b.Pressed += action;
        return b;
    }

    // ---------------------------------------------------------------- document events → thumbnails

    private void OnDocumentChanged()
    {
        Subscribe(_app.Document);
        _structureKey = "";
        Refresh();
        MarkAllThumbsDirty();
    }

    private void Subscribe(Document? doc)
    {
        if (_doc is not null)
        {
            _doc.TilesChanged -= OnTilesChanged;
            _doc.TimelineChanged -= OnTimelineChanged;
            _doc.CanvasResized -= OnCanvasResized;
        }
        _doc = doc;
        if (_doc is not null)
        {
            _doc.TilesChanged += OnTilesChanged;
            _doc.TimelineChanged += OnTimelineChanged;
            _doc.CanvasResized += OnCanvasResized;
        }
    }

    private void OnTilesChanged(TilesChangedEventArgs e) => MarkThumbDirty(e.Layer);

    private void OnTimelineChanged(TimelineChangedEventArgs e)
    {
        if (e.Layer is { } l) MarkThumbDirty(l);
        else MarkAllThumbsDirty();
    }

    private void OnCanvasResized(CanvasResizedEventArgs e) => MarkAllThumbsDirty();

    private void MarkAllThumbsDirty()
    {
        if (_app.Document is { } doc) foreach (var l in doc.AllLayers) MarkThumbDirty(l);
    }

    /// <summary>The layer's thumbnail and those of the groups it is in (they show its pixels too).</summary>
    private void MarkThumbDirty(Layer layer)
    {
        for (Layer? l = layer; l is not null; l = l.Parent) _dirtyThumbs.Add(l);
        if (_thumbTimerPending || !IsInsideTree()) return;
        _thumbTimerPending = true;
        GetTree().CreateTimer(0.15).Timeout += RenderDirtyThumbs;
    }

    private void RenderDirtyThumbs()
    {
        _thumbTimerPending = false;
        if (_app.Document is not { } doc) return;
        if (_app.IsPlaying || _app.IsStroking)
        {
            // Try again later; Refresh after playback / the stroke's commit re-arms the timer too.
            _thumbTimerPending = true;
            GetTree().CreateTimer(0.3).Timeout += RenderDirtyThumbs;
            return;
        }
        RenderThumbs(doc, _dirtyThumbs.ToList());
        _dirtyThumbs.Clear();
    }

    /// <summary>
    /// Renders the thumbnails of <paramref name="layers"/> that have a row (pixels in parallel, textures on the main
    /// thread) and sets them on their rows.
    /// </summary>
    private void RenderThumbs(Document doc, List<Layer> layers)
    {
        layers.RemoveAll(l => !doc.Contains(l) || !_items.ContainsKey(l));
        if (layers.Count == 0) return;
        long t = Dev.DevStats.Start();
        var (w, h) = Thumbnail.FitSize(doc.Width, doc.Height, ThumbMaxW, ThumbMaxH);
        int frame = _app.CurrentFrame;
        var pixels = new uint[layers.Count][];
        System.Threading.Tasks.Parallel.For(0, layers.Count, i =>
        {
            var grid = layers[i] switch
            {
                RasterLayer r => r.Track.CelAt(frame)?.Grid,
                VideoLayer v when v.ClipFrameAt(frame) is { } index => v.Clip.GridAt(index),
                GroupLayer g => FrameCompositor.GroupContent(doc, g, frame),
                _ => null,
            };
            pixels[i] = Thumbnail.Render(grid, doc.Width, doc.Height, w, h);
        });
        for (int i = 0; i < layers.Count; i++) _items[layers[i]].SetIcon(ColName, ThumbTexture(layers[i], pixels[i], w, h));
        Dev.DevStats.Stop("layers.thumbs", t);
    }

    private ImageTexture ThumbTexture(Layer layer, uint[] premul, int w, int h)
    {
        var bytes = new byte[w * h * 4];
        for (int i = 0; i < premul.Length; i++)
        {
            // Over a small checkerboard so transparent areas read as transparent.
            int x = i % w, y = i / w;
            uint bg = ((x / 4 + y / 4) & 1) == 0 ? 0xFFCCCCCCu : 0xFF9E9E9Eu;
            uint p = premul[i], inv = 255 - (p >> 24);
            for (int c = 0; c < 3; c++)
            {
                uint src = (p >> (8 * c)) & 0xFF, dst = (bg >> (8 * c)) & 0xFF;
                bytes[i * 4 + c] = (byte)Math.Min(255, src + (dst * inv + 127) / 255);
            }
            bytes[i * 4 + 3] = 255;
        }
        var image = Image.CreateFromData(w, h, false, Image.Format.Rgba8, bytes);
        if (_thumbs.TryGetValue(layer, out var tex) && tex.GetSize() == new Vector2(w, h)) tex.Update(image);
        else _thumbs[layer] = tex = ImageTexture.CreateFromImage(image);
        return tex;
    }

    // ---------------------------------------------------------------- view sync

    private void Refresh()
    {
        var doc = _app.Document;
        var active = _app.ActiveLayer;
        _syncing = true;
        try
        {
            bool has = active is not null;
            _name.Editable = has;
            _blend.Disabled = !has;
            _opacity.Editable = has;
            if (active is not null)
            {
                if (!_name.HasFocus()) _name.Text = active.Name;
                _blend.SetItemDisabled(_passThroughIndex, active is not GroupLayer);
                _blend.Select(_blend.GetItemIndex((int)active.BlendMode));
                if (!_opacityDragging) _opacity.SetValueNoSignal(Math.Round(active.Opacity * 100f));
                _opacityValue.Text = $"{active.Opacity * 100f:0}%";
            }
            _delete.Disabled = !_app.CanDeleteSelected;
            if (_app.SelectedLayers.Count >= 2)
            {
                _merge.Disabled = !_app.CanMergeSelected;
                _merge.TooltipText = "Merge the selected layers into the lowest  (Ctrl+Alt+E)";
            }
            else if (active is GroupLayer)
            {
                _merge.Disabled = false;
                _merge.TooltipText = "Flatten group: replace it with one layer of what it draws";
            }
            else
            {
                var blocker = _app.MergeDownBlocker;
                _merge.Disabled = blocker != MergeDownBlocker.None;
                _merge.TooltipText = "Merge down  (Ctrl+E)" + (blocker == MergeDownBlocker.None ? "" : "\n" + Describe(blocker));
            }

            if (doc is null) return;
            string key = StructureKey(doc.Layers);
            if (key != _structureKey)
            {
                _structureKey = key;
                RebuildItems(doc);
            }
            foreach (var (layer, item) in _items) UpdateItem(layer, item);
            foreach (var (layer, item) in _items)
            {
                bool selected = _app.SelectedLayers.Contains(layer);
                for (int c = 0; c < _tree.Columns; c++)
                    if (selected && !item.IsSelected(c)) item.Select(c);
                    else if (!selected && item.IsSelected(c)) item.Deselect(c);
            }
        }
        finally { _syncing = false; }
        if (_dirtyThumbs.Count > 0 && !_thumbTimerPending) MarkThumbDirty(_dirtyThumbs.First());
    }

    /// <summary>Ids in tree shape, e.g. "1,4[2,3]" — the tree is rebuilt only when this changes.</summary>
    private static string StructureKey(IReadOnlyList<Layer> layers) =>
        string.Join(",", layers.Select(l => l is GroupLayer g ? $"{g.Id.Value}[{StructureKey(g.Children)}]" : l.Id.Value.ToString()));

    private void RebuildItems(Document doc)
    {
        var root = _tree.GetRoot();
        foreach (var child in root.GetChildren()) child.Free(); // TreeItems aren't ref-counted: removing alone leaks them
        _items.Clear();
        foreach (var gone in _thumbs.Keys.Where(l => !doc.Contains(l)).ToList()) _thumbs.Remove(gone);
        AddItems(root, doc.Layers);
        // Rows without a thumbnail yet (new layers, a file just opened) get one now; the others keep theirs until the timer.
        var missing = _items.Keys.Where(l => !_thumbs.ContainsKey(l)).ToList();
        if (missing.Count > 0 && !_app.IsStroking)
        {
            RenderThumbs(doc, missing);
            _dirtyThumbs.ExceptWith(missing);
        }
    }

    /// <summary>Thumbnail width for a row nested <paramref name="depth"/> groups deep.</summary>
    private static int ThumbWidth(int depth) => Math.Max(ThumbMinW, ThumbMaxW - ThumbStepW * depth);

    private void AddItems(TreeItem parent, IReadOnlyList<Layer> layers)
    {
        for (int i = layers.Count - 1; i >= 0; i--) // rows are top first
        {
            var layer = layers[i];
            var item = _tree.CreateItem(parent);
            item.SetMetadata(ColName, layer.Id.Value);
            foreach (int c in new[] { ColVisible, ColAlpha, ColClip })
            {
                item.SetCellMode(c, TreeItem.TreeCellMode.Check);
                item.SetEditable(c, true);
            }
            item.SetTooltipText(ColVisible, "Visible");
            item.SetTooltipText(ColClip, "Clip to the layer below  (Ctrl+Alt+G)");
            _items[layer] = item;
            item.SetIconMaxWidth(ColName, ThumbWidth(layer.Depth));
            if (_thumbs.TryGetValue(layer, out var tex)) item.SetIcon(ColName, tex);
            _dirtyThumbs.Add(layer);
            if (layer is GroupLayer group)
            {
                item.SetCellMode(ColAlpha, TreeItem.TreeCellMode.String); // groups have no alpha lock
                item.SetEditable(ColAlpha, false);
                for (int c = 0; c < _tree.Columns; c++) item.SetCustomBgColor(c, GroupRow);
                AddItems(item, group.Children);
                item.Collapsed = _app.IsCollapsed(group);
                continue;
            }
            if (layer is VideoLayer)
            {
                item.SetCellMode(ColAlpha, TreeItem.TreeCellMode.String); // footage isn't painted on
                item.SetEditable(ColAlpha, false);
            }
            else item.SetTooltipText(ColAlpha, "Alpha lock: paint only where pixels exist  ( / )");
        }
    }

    private void UpdateItem(Layer layer, TreeItem item)
    {
        item.SetChecked(ColVisible, layer.Visible);
        if (layer is GroupLayer group)
        {
            if (item.Collapsed != _app.IsCollapsed(group)) item.Collapsed = _app.IsCollapsed(group);
        }
        else item.SetChecked(ColAlpha, layer.AlphaLock);
        item.SetChecked(ColClip, layer.ClipToBelow);
        var text = new StringBuilder();
        if (layer.ClipToBelow) text.Append("↳ ");
        if (layer is VideoLayer) text.Append("▶ ");
        text.Append(layer.Name);
        var detail = new List<string>();
        var defaultMode = layer is GroupLayer ? BlendMode.PassThrough : BlendMode.Normal;
        if (layer.BlendMode != defaultMode) detail.Add(layer.BlendMode.ToString());
        if (layer.Opacity < 1f) detail.Add($"{layer.Opacity * 100f:0}%");
        if (detail.Count > 0) text.Append(" · ").Append(string.Join(" ", detail));
        item.SetText(ColName, text.ToString());
        item.SetCustomColor(ColName, layer.IsVisibleInTree ? new Color(0.9f, 0.9f, 0.92f) : DimText);
        item.SetTooltipText(ColName, ReferenceEquals(layer, _app.ActiveLayer) ? $"{layer.Name} (active)" : layer.Name);
    }

    // ---------------------------------------------------------------- tree → app

    private Layer? LayerOf(TreeItem? item)
    {
        if (item is null || _app.Document is not { } doc) return null;
        return doc.FindLayer(new LayerId(item.GetMetadata(ColName).AsInt32()));
    }

    private void QueueSelectionSync()
    {
        if (_syncing || _selectionSyncQueued) return;
        _selectionSyncQueued = true;
        Callable.From(SyncSelectionFromTree).CallDeferred(); // one click emits several multi_selected signals
    }

    private void SyncSelectionFromTree()
    {
        _selectionSyncQueued = false;
        var selected = new List<Layer>();
        for (var it = _tree.GetNextSelected(null); it is not null; it = _tree.GetNextSelected(it))
            if (LayerOf(it) is { } l && !selected.Contains(l)) selected.Add(l);
        var cursor = LayerOf(_tree.GetSelected());
        var active = cursor is not null && selected.Contains(cursor) ? cursor : selected.LastOrDefault();
        if (active is null) { Refresh(); return; } // never leave nothing selected: re-show the app's selection
        _app.SetSelection(selected, active);
        Refresh();
    }

    private void OnItemEdited()
    {
        if (_syncing || _tree.GetEdited() is not { } item || LayerOf(item) is not { } layer) return;
        int col = _tree.GetEditedColumn();
        bool on = item.IsChecked(col);
        // A toggle on a selected row applies to the whole selection (one undo step).
        var targets = _app.SelectedLayers.Contains(layer) && _app.SelectedLayers.Count > 1 ? _app.SelectedLayers.ToList() : new List<Layer> { layer };
        Func<LayerProperties, LayerProperties> change = col switch
        {
            ColVisible => p => p with { Visible = on },
            ColAlpha => p => p with { AlphaLock = on },
            _ => p => p with { ClipToBelow = on },
        };
        if (targets.Count == 1) _app.SetLayerProperties(layer, change);
        else _app.SetPropertiesOf(targets, change, col == ColVisible ? (on ? "Show layers" : "Hide layers") : "Layer properties");
        Callable.From(Refresh).CallDeferred(); // re-sync if the edit was refused (e.g. while stroking)
    }

    private void OnOpacityChanged(double value)
    {
        _opacityValue.Text = $"{value:0}%";
        if (_syncing || _app.ActiveLayer is not { } layer) return;
        _app.SetLayerProperties(layer, p => p with { Opacity = (float)(value / 100.0) }, _opacityMerge);
        if (_opacityDragging) _opacityMerge = true;
    }

    private void CommitName()
    {
        string name = _name.Text.Trim();
        if (_app.ActiveLayer is not { } l) return;
        if (name.Length > 0) _app.SetLayerProperties(l, p => p with { Name = name });
        else _name.Text = l.Name;
    }

    private void OnMergePressed()
    {
        if (_app.SelectedLayers.Count >= 2)
        {
            _app.MergeSelected();
            if (_app.LastMergeBlocker != MergeDownBlocker.None) ShowMessage("Can't merge: " + Describe(_app.LastMergeBlocker));
        }
        else if (_app.ActiveLayer is GroupLayer) _app.FlattenActiveGroup();
        else _app.MergeDown();
    }

    private void ShowMessage(string text)
    {
        _message.Text = text;
        _message.Visible = true;
        GetTree().CreateTimer(4).Timeout += () => _message.Visible = false;
    }

    private static string Describe(MergeDownBlocker b) => b switch
    {
        MergeDownBlocker.BottomLayer => "nothing below to merge into",
        MergeDownBlocker.Hidden => "a layer involved is hidden",
        MergeDownBlocker.LowerClipped => "a clipped layer would be merged under an unclipped one",
        MergeDownBlocker.NotRaster => "only raster layers can be merged (flatten a group first)",
        MergeDownBlocker.DifferentGroups => "the layers are in different groups",
        _ => b.ToString(),
    };

    // ---------------------------------------------------------------- drag-reorder

    private enum DropKind { Above, Below, Into }

    private Variant GetDragData(Vector2 at)
    {
        if (_app.IsStroking || LayerOf(_tree.GetItemAtPosition(at)) is not { } layer) return default;
        if (!_app.SelectedLayers.Contains(layer)) _app.SetActiveLayer(layer);
        var dragged = _app.SelectedLayers.ToList();
        var preview = new Label { Text = dragged.Count == 1 ? dragged[0].Name : $"{dragged.Count} layers" };
        SetDragPreview(preview);
        _tree.DropModeFlags = (int)Tree.DropModeFlagsEnum.Inbetween;
        return new Godot.Collections.Dictionary
        {
            ["kind"] = DragKind,
            ["layers"] = new Godot.Collections.Array<int>(dragged.Select(l => l.Id.Value)),
        };
    }

    private bool CanDrop(Vector2 at, Variant data) => DropTarget(at, data) is not null;

    private void Drop(Vector2 at, Variant data)
    {
        if (DropTarget(at, data) is { } target)
        {
            if (target.Kind == DropKind.Into) _app.MoveSelectedInto((GroupLayer)target.Anchor);
            else _app.MoveSelectedNextTo(target.Anchor, target.Kind == DropKind.Above);
        }
        _tree.DropModeFlags = 0;
    }

    private (Layer Anchor, DropKind Kind)? DropTarget(Vector2 at, Variant data)
    {
        if (_app.IsStroking || data.VariantType != Variant.Type.Dictionary) return null;
        var dict = data.AsGodotDictionary();
        if (!dict.TryGetValue("kind", out var kind) || kind.AsString() != DragKind) return null;
        var item = _tree.GetItemAtPosition(at);
        if (LayerOf(item) is not { } anchor || _app.MovesWithSelection(anchor)) return null;
        // Group rows also take drops onto their middle ("into"); the flags are read per hovered row.
        _tree.DropModeFlags = (int)Tree.DropModeFlagsEnum.Inbetween | (anchor is GroupLayer ? (int)Tree.DropModeFlagsEnum.OnItem : 0);
        int section = _tree.GetDropSectionAtPosition(at);
        if (anchor is GroupLayer group && (section == 0 || (section == 1 && !item!.Collapsed && group.Children.Count > 0)))
            return (group, DropKind.Into); // below an unfolded group's row is the top of its members
        if (section is not (-1 or 1)) return null;
        return (anchor, section < 0 ? DropKind.Above : DropKind.Below); // rows are top-first: above a row = higher in the stack
    }

    // Panels are reparented when docked elsewhere: unsubscribe only when actually freed, not on every tree exit.
    public override void _Notification(int what)
    {
        if (what == NotificationDragEnd && _tree is not null) _tree.DropModeFlags = 0;
        if (what == NotificationPredelete && _app is not null) Unsubscribe();
    }

    /// <summary>Screen rectangle of the row of <paramref name="layer"/> (dev automation).</summary>
    internal Rect2 RowGlobalRect(Layer layer)
    {
        // Probe instead of GetItemAreaRect, which leaves out the column-title row.
        var item = _items[layer];
        float x = _tree.Size.X * 0.5f, top = -1, bottom = -1;
        for (float y = 0; y < _tree.Size.Y; y += 1)
            if (_tree.GetItemAtPosition(new Vector2(x, y)) == item) { if (top < 0) top = y; bottom = y; }
        return new Rect2(_tree.GetGlobalTransform() * new Vector2(0, Math.Max(top, 0)), new Vector2(_tree.Size.X, bottom - top + 1));
    }
}
