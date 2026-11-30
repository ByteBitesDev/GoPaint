using Godot;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.App.Tools;

/// <summary>
/// Turns pointer events (already in document space) into a <see cref="StrokeSession"/> for the brush or eraser,
/// and hands the finished stroke to the history.
/// <para>
/// Pen-down quirk: mouse-button events carry no pressure, so the press position is held back and emitted with
/// the pressure of the first motion event; a tap with no motion uses full pressure.
/// </para>
/// </summary>
public sealed class BrushTool
{
    private readonly AppState _app;
    private StrokeSession? _session;
    private Vector2? _pendingStart;

    public BrushTool(AppState app) => _app = app;

    public bool IsStroking => _session is not null;
    public StrokePreview? Preview => _session?.Preview;

    /// <summary>Starts a stroke; returns false if there is nothing to paint on.</summary>
    public bool Begin(Vector2 docPos, bool penInverted)
    {
        if (_app.Document is not { } doc || _app.ActiveLayer is not { Visible: true } layer) return false;
        if (layer.Track.CelAt(_app.CurrentFrame) is null) return false; // blank exposure: M4 adds "create drawing here"
        var mode = _app.Tool == ToolKind.Eraser || penInverted ? StrokeMode.Erase : StrokeMode.Paint;
        var brush = mode == StrokeMode.Erase ? _app.EraserBrush : _app.Brush;
        _session = new StrokeSession(doc, layer, _app.CurrentFrame, brush, mode);
        _pendingStart = docPos;
        return true;
    }

    public void Move(Vector2 docPos, float pressure, Vector2 tilt)
    {
        if (_session is null) return;
        if (_pendingStart is { } start)
        {
            _session.Add(Sample(start, pressure, tilt));
            _pendingStart = null;
        }
        _session.Add(Sample(docPos, pressure, tilt));
    }

    /// <summary>
    /// Finishes the stroke (trailing stabilizer dabs land in the preview buffer) and returns the command to
    /// execute, or null if nothing changed. <see cref="Preview"/> stays readable until <see cref="Reset"/>,
    /// so the caller can flush the last dirty regions before committing.
    /// </summary>
    public StrokeCommand? End()
    {
        if (_session is null) return null;
        if (_pendingStart is { } start) _session.Add(Sample(start, 1f, Vector2.Zero));
        _pendingStart = null;
        return _session.End();
    }

    public void Reset()
    {
        _session = null;
        _pendingStart = null;
    }

    private static StrokeSample Sample(Vector2 p, float pressure, Vector2 tilt) =>
        new(p.X, p.Y, pressure, tilt.X, tilt.Y, Time.GetTicksUsec() / 1000.0);
}
