using System;
using System.Collections.Generic;
using Godot;
using Gopaint.Core.Media;
using Gopaint.Core.Model;

namespace Gopaint.App.Timeline;

/// <summary>
/// The layer × frame grid, drawn in one <see cref="_Draw"/> (no node per cell). Rows are the layer panel's rows
/// (<see cref="AppState.LayerRows"/>: top layer first, group members indented under their group, folded groups'
/// members left out; clicking a group's arrow folds it); columns are frames, numbered from 1 for the user. A cell shows a key with a drawing
/// (solid block), its hold (bar), a blank key (×) or nothing. Click or drag in the ruler or a row to scrub; clicking
/// a row also selects its layer. Scrolling is owned by <see cref="TimelinePanel"/> through <see cref="ScrollX"/> /
/// <see cref="ScrollY"/>.
/// <para>
/// A video layer's row shows its clip as a bar (a tick where each footage frame starts); the document's sounds get
/// rows of their own under the layers, with their waveform. Dragging a clip or a sound sideways moves it (one undo
/// step per drag; a click without moving scrubs as usual); right-clicking a sound offers mute, volume and delete.
/// </para>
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
    private static readonly Color VideoBar = new(0.42f, 0.36f, 0.62f, 0.8f);
    private static readonly Color VideoBarActive = new(0.55f, 0.47f, 0.82f, 0.9f);
    private static readonly Color VideoTick = new(0.12f, 0.1f, 0.2f, 0.6f);
    private static readonly Color AudioRowCells = new(0.3f, 0.75f, 0.6f, 0.06f);
    private static readonly Color AudioBar = new(0.2f, 0.42f, 0.36f, 0.75f);
    private static readonly Color Wave = new(0.55f, 0.9f, 0.75f);
    private static readonly Color MutedWave = new(0.5f, 0.55f, 0.55f);
    private const float Indent = 12f;
    private const float DragThreshold = 4f;

    /// <summary>A clip being pressed / dragged: a video layer or a sound.</summary>
    private sealed class ClipDrag
    {
        public required object Target;
        public required int OriginStart;
        public required float PressX;
        public bool Moving;
        public int? Applied; // last start sent to the history (null: none yet, so the next one starts a new undo step)
    }

    private ClipDrag? _drag;
    private PopupMenu _audioMenu = null!;
    private AudioClip? _menuClip;
    private const int MenuMute = 0, MenuDelete = 9, MenuVolumeBase = 100;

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
            int frames = Math.Max(doc.FrameCount, LastUsedFrame(doc) + 1) + TrailingFrames;
            return new Vector2(frames * CellWidth, (_app.LayerRows().Count + doc.AudioClips.Count) * RowHeight);
        }
    }

    public Vector2 ViewSize => new(Math.Max(0, Size.X - NameWidth), Math.Max(0, Size.Y - RulerHeight));

    /// <summary>
    /// The frame column under <paramref name="viewportPos"/> (a position in the window's viewport, like
    /// <see cref="Viewport.GetMousePosition"/>), or null outside the grid or over the layer names (e.g. where files were dropped).
    /// </summary>
    public int? FrameAtViewport(Vector2 viewportPos)
    {
        if (!IsVisibleInTree()) return null;
        var local = GetGlobalTransformWithCanvas().AffineInverse() * viewportPos;
        if (!new Rect2(Vector2.Zero, Size).HasPoint(local) || local.X < NameWidth) return null;
        return Math.Max(0, (int)((local.X - NameWidth + _scrollX) / CellWidth));
    }

    public override void _Ready()
    {
        _app = AppState.Instance;
        ClipContents = true;
        FocusMode = FocusModeEnum.None;
        MouseFilter = MouseFilterEnum.Stop;
        CustomMinimumSize = new Vector2(0, RulerHeight + RowHeight * 3);

        _audioMenu = new PopupMenu();
        _audioMenu.IdPressed += OnAudioMenu;
        AddChild(_audioMenu);
    }

    /// <summary>The last frame anything is on: a key, the end of a video clip or of a sound.</summary>
    private static int LastUsedFrame(Document doc)
    {
        int last = 0;
        foreach (var l in doc.AllLayers)
        {
            if (l is RasterLayer r && r.Track.LastKeyFrame is { } f) last = Math.Max(last, f);
            else if (l is VideoLayer v) last = Math.Max(last, v.EndFrame - 1);
        }
        foreach (var a in doc.AudioClips) last = Math.Max(last, a.StartFrame + a.FrameSpan(doc.Fps) - 1);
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
            else if (layer is VideoLayer video) DrawVideo(video, y, firstFrame, lastFrame, active, X);
            DrawLine(new Vector2(NameWidth, y + RowHeight - 0.5f), new Vector2(Size.X, y + RowHeight - 0.5f), GridLine);
        }
        for (int i = 0; i < doc.AudioClips.Count; i++)
        {
            float y = RulerHeight + (rows + i) * RowHeight - _scrollY;
            if (y + RowHeight < RulerHeight || y > Size.Y) continue;
            DrawRect(new Rect2(NameWidth, y, Size.X - NameWidth, RowHeight), AudioRowCells);
            DrawAudio(doc.AudioClips[i], doc, y, X);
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
            string label = layer is VideoLayer ? "▶ " + layer.Name : layer.Name;
            DrawString(font, new Vector2(x, y + RowHeight - 7), label, HorizontalAlignment.Left, Math.Max(1, NameWidth - x - 4),
                fontSize + 1, color);
        }
        for (int i = 0; i < doc.AudioClips.Count; i++)
        {
            float y = RulerHeight + (rows + i) * RowHeight - _scrollY;
            if (y + RowHeight < RulerHeight || y > Size.Y) continue;
            var clip = doc.AudioClips[i];
            string label = "♪ " + clip.Name + (clip.Muted ? "  (muted)" : Math.Abs(clip.Volume - 1f) > 0.001f ? $"  {clip.Volume * 100:0}%" : "");
            DrawString(font, new Vector2(8, y + RowHeight - 7), label, HorizontalAlignment.Left, NameWidth - 12, fontSize + 1,
                clip.Muted ? DimText : Text);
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

    private void DrawVideo(VideoLayer layer, float y, int firstFrame, int lastFrame, bool active, Func<int, float> X)
    {
        int start = layer.StartFrame, stop = layer.EndFrame;
        if (stop <= firstFrame || start > lastFrame) return;
        DrawRect(new Rect2(X(start) + 1, y + 4, X(stop) - X(start) - 2, RowHeight - 8), active ? VideoBarActive : VideoBar);
        int step = layer.Clip.Step;
        int from = start + step * Math.Max(1, (firstFrame - start) / step);
        for (int f = from; f < stop && f <= lastFrame; f += step)
            DrawLine(new Vector2(X(f), y + 6), new Vector2(X(f), y + RowHeight - 6), VideoTick);
    }

    /// <summary>The sound's span as a bar with its waveform (one line per pixel column, mirrored around the middle).</summary>
    private void DrawAudio(AudioClip clip, Document doc, float y, Func<int, float> X)
    {
        float start = X(clip.StartFrame), end = start + (float)(clip.DurationSeconds * doc.Fps * CellWidth);
        float x0 = Math.Max(start, NameWidth), x1 = Math.Min(end, Size.X);
        if (x1 <= x0) return;
        DrawRect(new Rect2(x0, y + 3, x1 - x0, RowHeight - 6), AudioBar);
        if (clip.Peaks is not { Length: > 0 } peaks) return;
        double secondsPerPixel = 1.0 / (doc.Fps * CellWidth);
        float mid = y + RowHeight / 2f, half = RowHeight / 2f - 4;
        var lines = new List<Vector2>();
        for (float x = MathF.Floor(x0); x < x1; x++)
        {
            double t0 = (x - start) * secondsPerPixel;
            int a = (int)(t0 * AudioClip.PeaksPerSecond), b = Math.Max(a + 1, (int)((t0 + secondsPerPixel) * AudioClip.PeaksPerSecond));
            byte peak = 0;
            for (int i = Math.Max(0, a); i < Math.Min(b, peaks.Length); i++) peak = Math.Max(peak, peaks[i]);
            float h = Math.Max(0.5f, peak / 255f * half);
            lines.Add(new Vector2(x + 0.5f, mid - h));
            lines.Add(new Vector2(x + 0.5f, mid + h));
        }
        if (lines.Count > 0) DrawMultiline(lines.ToArray(), clip.Muted ? MutedWave : Wave);
    }

    // ---------------------------------------------------------------- input

    public override void _GuiInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventMouseButton { ButtonIndex: MouseButton.Left } mb:
                if (mb.Pressed && ClipAt(mb.Position) is { } press)
                {
                    _drag = press;
                    if (press.Target is VideoLayer v) _app.SetActiveLayer(v);
                }
                else if (!mb.Pressed && _drag is { } done)
                {
                    _drag = null;
                    if (!done.Moving) PickAt(new Vector2(done.PressX, mb.Position.Y), selectLayer: false); // a click: scrub
                }
                else
                {
                    _scrubbing = mb.Pressed;
                    if (mb.Pressed) PickAt(mb.Position, selectLayer: true);
                }
                AcceptEvent();
                break;
            case InputEventMouseButton { ButtonIndex: MouseButton.Right, Pressed: true } rb when AudioRowAt(rb.Position) is { } clip:
                ShowAudioMenu(clip, rb.Position);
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
            case InputEventMouseMotion mm when _drag is { } drag:
                DragClip(drag, mm.Position.X);
                AcceptEvent();
                break;
            case InputEventMouseMotion mm when _scrubbing:
                PickAt(mm.Position, selectLayer: false);
                AcceptEvent();
                break;
        }
    }

    /// <summary>Screen position of the middle of the cell at row <paramref name="row"/> (layer rows, then sounds), frame <paramref name="frame"/> (dev automation).</summary>
    internal Vector2 CellGlobalCenter(int row, int frame) =>
        GetGlobalRect().Position + new Vector2(NameWidth + (frame + 0.5f) * CellWidth - _scrollX, RulerHeight + (row + 0.5f) * RowHeight - _scrollY);

    private int FrameAt(float x) => (int)Math.Floor((Math.Max(x, NameWidth) - NameWidth + _scrollX) / CellWidth);

    /// <summary>The row under <paramref name="y"/>: an index into the layer rows, then the sounds (-1 in the ruler).</summary>
    private int RowAt(float y) => y < RulerHeight ? -1 : (int)((y - RulerHeight + _scrollY) / RowHeight);

    private AudioClip? AudioRowAt(Vector2 pos)
    {
        if (_app.Document is not { } doc) return null;
        int i = RowAt(pos.Y) - _app.LayerRows().Count;
        return i >= 0 && i < doc.AudioClips.Count ? doc.AudioClips[i] : null;
    }

    /// <summary>A press on a video clip's bar or a sound's span starts a (possible) drag.</summary>
    private ClipDrag? ClipAt(Vector2 pos)
    {
        if (_app.Document is not { } doc || pos.X < NameWidth || RowAt(pos.Y) < 0) return null;
        int frame = FrameAt(pos.X), row = RowAt(pos.Y);
        var rows = _app.LayerRows();
        if (row < rows.Count && rows[row] is VideoLayer v && frame >= v.StartFrame && frame < v.EndFrame)
            return new ClipDrag { Target = v, OriginStart = v.StartFrame, PressX = pos.X };
        if (AudioRowAt(pos) is { } a && frame >= a.StartFrame && frame < a.StartFrame + a.FrameSpan(doc.Fps))
            return new ClipDrag { Target = a, OriginStart = a.StartFrame, PressX = pos.X };
        return null;
    }

    private void DragClip(ClipDrag drag, float x)
    {
        if (!drag.Moving && Math.Abs(x - drag.PressX) < DragThreshold) return;
        drag.Moving = true;
        int start = Math.Max(0, drag.OriginStart + (int)MathF.Round((x - drag.PressX) / CellWidth));
        if (start == (drag.Applied ?? drag.OriginStart)) return;
        bool merge = drag.Applied is not null;
        if (drag.Target is VideoLayer v) _app.MoveVideo(v, start, merge);
        else if (drag.Target is AudioClip a) _app.SetAudio(a, s => s with { StartFrame = start }, merge);
        drag.Applied = start;
    }

    private void ShowAudioMenu(AudioClip clip, Vector2 at)
    {
        _menuClip = clip;
        _audioMenu.Clear();
        _audioMenu.AddCheckItem("Mute", MenuMute);
        _audioMenu.SetItemChecked(0, clip.Muted);
        _audioMenu.AddSeparator();
        foreach (int percent in new[] { 150, 100, 75, 50, 25 })
        {
            _audioMenu.AddRadioCheckItem($"Volume {percent}%", MenuVolumeBase + percent);
            _audioMenu.SetItemChecked(_audioMenu.ItemCount - 1, Math.Abs(clip.Volume * 100 - percent) < 0.5f);
        }
        _audioMenu.AddSeparator();
        _audioMenu.AddItem("Delete sound", MenuDelete);
        _audioMenu.Position = (Vector2I)(GetScreenTransform() * at);
        _audioMenu.ResetSize();
        _audioMenu.Popup();
    }

    private void OnAudioMenu(long id)
    {
        if (_menuClip is not { } clip) return;
        if (id == MenuMute) _app.SetAudio(clip, s => s with { Muted = !s.Muted });
        else if (id == MenuDelete) _app.RemoveAudio(clip);
        else if (id >= MenuVolumeBase) _app.SetAudio(clip, s => s with { Volume = (id - MenuVolumeBase) / 100f });
        _menuClip = null;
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
        int frame = FrameAt(pos.X);
        _app.StopPlayback();
        _app.SetCurrentFrame(frame);
    }
}
