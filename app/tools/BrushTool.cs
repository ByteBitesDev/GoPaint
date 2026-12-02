using Godot;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.App.Tools;

/// <summary>
/// Turns pointer events (already in document space) into a <see cref="StrokeSession"/> for the brush or eraser,
/// and hands the finished stroke to the history.
/// <para>
/// On a frame where the layer shows nothing — or, with auto-key on, a frame holding an earlier drawing — pen-down
/// first creates a drawing keyed at that frame (a history step, so the live preview sees it; see
/// <see cref="TrackEditCommand.DrawingForStroke"/>); the caller merges the stroke into that step, or rolls it back
/// if the stroke changed nothing (see <see cref="CreatedDrawing"/>).
/// </para>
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
    /// <summary>This stroke's pen-down created the drawing it paints on (the last history step).</summary>
    public bool CreatedDrawing { get; private set; }
    public StrokePreview? Preview => _session?.Preview;

    /// <summary>Starts a stroke; returns false if there is nothing to paint on.</summary>
    public bool Begin(Vector2 docPos, bool penInverted)
    {
        if (_app.Document is not { } doc || _app.ActiveRaster is not { IsVisibleInTree: true } layer) return false;
        _app.StopPlayback();
        CreatedDrawing = false;
        if (TrackEditCommand.DrawingForStroke(doc, layer, _app.CurrentFrame, _app.AutoKey) is { } newDrawing)
        {
            _app.Execute(newDrawing);
            CreatedDrawing = true;
        }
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
        CreatedDrawing = false;
        _pendingStart = null;
    }

    private static StrokeSample Sample(Vector2 p, float pressure, Vector2 tilt) =>
        new(p.X, p.Y, pressure, tilt.X, tilt.Y, Time.GetTicksUsec() / 1000.0);
}
