namespace Gopaint.App.Tools;

/// <summary>
/// A modal edit that is shown before it becomes an undo step (Transform, Crop): it waits in
/// <see cref="AppState.PendingEdit"/> until it is applied (Enter, the Apply button, or anything else that edits the
/// document, changes frame / layer / tool, saves or exports) or cancelled (Esc, Undo, opening another document).
/// </summary>
public interface IEditSession
{
    /// <summary>Whether applying would change anything (Undo cancels such a session instead of undoing).</summary>
    bool HasChanges { get; }

    /// <summary>Executes the edit as one command (nothing when there are no changes) and clears its preview.</summary>
    void Apply();

    /// <summary>Drops the edit and its preview.</summary>
    void Cancel();
}
