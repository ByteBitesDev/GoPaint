using System;
using Godot;
using Gopaint.Core.Model;

namespace Gopaint.App.Timeline;

/// <summary>
/// The layer × frame grid, drawn in one <see cref="_Draw"/> (no node per cell). Rows are the layer panel's rows
/// (<see cref="AppState.LayerRows"/>: top layer first, group members indented under their group, folded groups'
/// members left out; clicking a group's arrow folds it); columns are frames, numbered from 1 for the user. A cell shows a key with a drawing
/// (solid block), its hold (bar), a blank key (×) or nothing. Click or drag in the ruler or a row to scrub; clicking
/// a row also selects its layer. Scrolling is owned by <see cref="TimelinePanel"/> through <see cref="ScrollX"/> /
/// <see cref="ScrollY"/>.
/// </summary>
public partial class TimelineGrid : Control
{
    public const float NameWidth = 150f;
    public const float RulerHeight = 22f;
    public const float RowHeight = 24f;
    public const float CellWidth = 20f;
    /// <summary>Frames drawn past the end, so the end is visible as an edge.</summary>
    public const int TrailingFrames = 12;

    private static readonly Color Background = new(0.13f, 0.13f, 0.15f);
    private static readonly Color RulerColor = new(0.17f, 0.17f, 0.2f);
    private static readonly Color GridLine = new(1, 1, 1, 0.05f);
    private static readonly Color GridLineStrong = new(1, 1, 1, 0.12f);
    private static readonly Color NameColumn = new(0.18f, 0.18f, 0.21f);
    private static readonly Color ActiveRow = new(0.26f, 0.38f, 0.58f);
    private static readonly Color ActiveRowCells = new(0.26f, 0.38f, 0.58f, 0.18f);
    private static readonly Color Hold = new(0.45f, 0.55f, 0.7f, 0.55f);
    private static readonly Color HoldActive = new(0.55f, 0.7f, 0.95f, 0.7f);
    private static readonly Color Key = new(0.78f, 0.84f, 0.95f);
    private static readonly Color BlankKey = new(0.85f, 0.5f, 0.45f);
    private static readonly Color PastEnd = new(0, 0, 0, 0.35f);
    private static readonly Color Playhead = new(0.95f, 0.35f, 0.3f);
    private static readonly Color PlayheadColumn = new(0.95f, 0.35f, 0.3f, 0.16f);
    private static readonly Color Text = new(0.85f, 0.85f, 0.88f);
    private static readonly Color DimText = new(0.55f, 0.55f, 0.6f);
    private static readonly Color GroupRowCells = new(1f, 1f, 1f, 0.03f);
    private const float Indent = 12f;

    private AppState _app = null!;
    private float _scrollX, _scrollY;
    private bool _scrubbing;

    /// <summary>Raised after the mouse wheel scrolled the grid, so the panel can sync (and clamp) its scrollbars.</summary>
    public event Action? Scrolled;

    public float ScrollX { get => _scrollX; set { _scrollX = Math.Max(0, value); QueueRedraw(); } }
    public float ScrollY { get => _scrollY; set { _scrollY = Math.Max(0, value); QueueRedraw(); } }

    /// <summary>Width/height of everything scrollable (cells and rows).</summary>
    public Vector2 ContentSize
    {
        get
        {
            var doc = _app?.Document;
            if (doc is null) return Vector2.Zero;
            int frames = Math.Max(doc.FrameCount, LastKeyFrame(doc) + 1) + TrailingFrames;
            return new Vector2(frames * CellWidth, _app.LayerRows().Count * RowHeight);
        }
    }

    public Vector2 ViewSize => new(Math.Max(0, Size.X - NameWidth), Math.Max(0, Size.Y - RulerHeight));

    public override void _Ready()
    {
        _app = AppState.Instance;
        ClipContents = true;
        FocusMode = FocusModeEnum.None;
        MouseFilter = MouseFilterEnum.Stop;
        CustomMinimumSize = new Vector2(0, RulerHeight + RowHeight * 3);
    }

    private static int LastKeyFrame(Document doc)
    {
        int last = 0;
        foreach (var l in doc.AllLayers)
            if (l is RasterLayer r && r.Track.LastKeyFrame is { } f) last = Math.Max(last, f);
        return last;
    }

    // ---------------------------------------------------------------- drawing

    public override void _Draw()
    {
        DrawRect(new Rect2(Vector2.Zero, Size), Background);
        var doc = _app.Document;
        if (doc is null) return;

        var font = GetThemeDefaultFont();
        int fontSize = GetThemeDefaultFontSize() - 2;
        int firstFrame = Math.Max(0, (int)(_scrollX / CellWidth));
        int lastFrame = firstFrame + (int)(ViewSize.X / CellWidth) + 1;
        float X(int frame) => NameWidth + frame * CellWidth - _scrollX;
        var layerRows = _app.LayerRows();
        int rows = layerRows.Count;

        // Rows (top layer first).
        for (int row = 0; row < rows; row++)
        {
            float y = RulerHeight + row * RowHeight - _scrollY;
            if (y + RowHeight < RulerHeight || y > Size.Y) continue;
            var layer = layerRows[row];
            bool active = ReferenceEquals(layer, _app.ActiveLayer);
            if (layer is GroupLayer) DrawRect(new Rect2(NameWidth, y, Size.X - NameWidth, RowHeight), GroupRowCells);
            if (active) DrawRect(new Rect2(NameWidth, y, Size.X - NameWidth, RowHeight), ActiveRowCells);
            if (layer is RasterLayer raster) DrawTrack(raster, doc, y, firstFrame, lastFrame, active, X);
            DrawLine(new Vector2(NameWidth, y + RowHeight - 0.5f), new Vector2(Size.X, y + RowHeight - 0.5f), GridLine);
        }

        // Column lines, past-the-end shade, playhead column.
        for (int f = firstFrame; f <= lastFrame; f++)
        {
            float x = X(f);
            DrawLine(new Vector2(x, RulerHeight), new Vector2(x, Size.Y), (f % 5 == 0) ? GridLineStrong : GridLine);
        }
        float endX = X(doc.FrameCount);
        if (endX < Size.X) DrawRect(new Rect2(Math.Max(endX, NameWidth), RulerHeight, Size.X - Math.Max(endX, NameWidth), Size.Y), PastEnd);
        float px = X(_app.CurrentFrame);
        DrawRect(new Rect2(px, RulerHeight, CellWidth, Size.Y), PlayheadColumn);

        // Ruler.
        DrawRect(new Rect2(0, 0, Size.X, RulerHeight), RulerColor);
        for (int f = firstFrame; f <= lastFrame; f++)
        {
            int shown = f + 1; // users count frames from 1
            if (shown != 1 && shown % 5 != 0) continue;
            var color = f < doc.FrameCount ? Text : DimText;
            DrawString(font, new Vector2(X(f) + 2, RulerHeight - 6), shown.ToString(), HorizontalAlignment.Left, -1, fontSize, color);
        }
        DrawRect(new Rect2(px, 0, CellWidth, RulerHeight), Playhead);
        DrawString(font, new Vector2(px, RulerHeight - 6), (_app.CurrentFrame + 1).ToString(), HorizontalAlignment.Center,
            CellWidth, fontSize, Colors.White);

        // Name column on top of everything that scrolled under it.
        DrawRect(new Rect2(0, 0, NameWidth, Size.Y), NameColumn);
        for (int row = 0; row < rows; row++)
        {
            float y = RulerHeight + row * RowHeight - _scrollY;
            if (y + RowHeight < RulerHeight || y > Size.Y) continue;
            var layer = layerRows[row];
            if (ReferenceEquals(layer, _app.ActiveLayer)) DrawRect(new Rect2(0, y, NameWidth, RowHeight), ActiveRow);
            float x = 8 + layer.Depth * Indent;
            var color = layer.IsVisibleInTree ? Text : DimText;
            if (layer is GroupLayer group)
            {
                // Fold arrow: ▸ folded, ▾ open.
                var c = new Vector2(x + 4, y + RowHeight / 2);
                var arrow = _app.IsCollapsed(group)
                    ? new[] { c + new Vector2(-3, -5), c + new Vector2(4, 0), c + new Vector2(-3, 5) }
                    : new[] { c + new Vector2(-5, -3), c + new Vector2(5, -3), c + new Vector2(0, 4) };
                DrawColoredPolygon(arrow, color);
                x += Indent;
            }
            DrawString(font, new Vector2(x, y + RowHeight - 7), layer.Name, HorizontalAlignment.Left, Math.Max(1, NameWidth - x - 4),
                fontSize + 1, color);
        }
        DrawRect(new Rect2(0, 0, NameWidth, RulerHeight), RulerColor); // keep the ruler corner clean when rows scroll
        DrawString(font, new Vector2(8, RulerHeight - 6), $"{doc.Fps} fps", HorizontalAlignment.Left, NameWidth - 12, fontSize, DimText);
        DrawLine(new Vector2(NameWidth, 0), new Vector2(NameWidth, Size.Y), GridLineStrong);
    }

    private void DrawTrack(RasterLayer layer, Document doc, float y, int firstFrame, int lastFrame, bool active, Func<int, float> X)
    {
        var keys = layer.Track.Keys;
        for (int i = 0; i < keys.Count; i++)
        {
            int start = keys[i].Key;
            // Exclusive; the last exposure holds to the end of the animation (a key past the end shows one cell).
            int stop = i + 1 < keys.Count ? keys[i + 1].Key : Math.Max(doc.FrameCount, start + 1);
            if (stop <= firstFrame || start > lastFrame) continue;
            float x0 = X(start), x1 = X(stop);
            if (keys[i].Value is null)
            {
                // Blank key: a small × in its cell; the "hold" of nothing stays empty.
                var c = new Vector2(x0 + CellWidth / 2, y + RowHeight / 2);
                DrawLine(c + new Vector2(-4, -4), c + new Vector2(4, 4), BlankKey, 2f);
                DrawLine(c + new Vector2(-4, 4), c + new Vector2(4, -4), BlankKey, 2f);
                continue;
            }
            // Hold bar across the exposure, then the key block at its start.
            DrawRect(new Rect2(x0 + 2, y + 7, x1 - x0 - 4, RowHeight - 14), active ? HoldActive : Hold);
            DrawRect(new Rect2(x0 + 2, y + 4, CellWidth - 4, RowHeight - 8), Key);
        }
    }

    // ---------------------------------------------------------------- input

    public override void _GuiInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventMouseButton { ButtonIndex: MouseButton.Left } mb:
                _scrubbing = mb.Pressed;
                if (mb.Pressed) PickAt(mb.Position, selectLayer: true);
                AcceptEvent();
                break;
            case InputEventMouseButton { Pressed: true } wb when wb.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown
                or MouseButton.WheelLeft or MouseButton.WheelRight:
                float step = CellWidth * 3 * Math.Max(wb.Factor, 1f) * (wb.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelLeft ? -1 : 1);
                bool horizontal = wb.ShiftPressed || wb.ButtonIndex is MouseButton.WheelLeft or MouseButton.WheelRight
                    || ContentSize.Y <= ViewSize.Y;
                if (horizontal) ScrollX += step;
                else ScrollY += step;
                Scrolled?.Invoke();
                AcceptEvent();
                break;
            case InputEventMouseMotion mm when _scrubbing:
                PickAt(mm.Position, selectLayer: false);
                AcceptEvent();
                break;
        }
    }

    private void PickAt(Vector2 pos, bool selectLayer)
    {
        var doc = _app.Document;
        if (doc is null) return;
        if (selectLayer && pos.Y >= RulerHeight)
        {
            int row = (int)((pos.Y - RulerHeight + _scrollY) / RowHeight);
            var layerRows = _app.LayerRows();
            if (row >= 0 && row < layerRows.Count)
            {
                var layer = layerRows[row];
                float arrowX = 8 + layer.Depth * Indent;
                if (layer is GroupLayer group && pos.X >= arrowX - 4 && pos.X < arrowX + Indent)
                {
                    _app.SetCollapsed(group, !_app.IsCollapsed(group)); // the fold arrow only folds
                    return;
                }
                _app.SetActiveLayer(layer);
            }
        }
        if (pos.X < NameWidth && selectLayer) return; // pressing on a name only selects the layer
        int frame = (int)Math.Floor((Math.Max(pos.X, NameWidth) - NameWidth + _scrollX) / CellWidth);
        _app.StopPlayback();
        _app.SetCurrentFrame(frame);
    }
}
