namespace Gopaint.Core.History;

/// <summary>An undoable edit. <see cref="Do"/> is called for the first execution and every redo.</summary>
public interface ICommand
{
    string Name { get; }
    /// <summary>Approximate memory this command keeps alive (for the history budget).</summary>
    long MemoryBytes { get; }
    void Do();
    void Undo();
}

/// <summary>
/// A command that can absorb a following command of the same kind into one undo step (e.g. every value of
/// an opacity-slider drag). See <see cref="CommandHistory.Execute(ICommand, bool)"/>.
/// </summary>
public interface IMergeableCommand : ICommand
{
    /// <summary>
    /// Called after <paramref name="next"/> has been done. Return true to take over its effect (so undoing
    /// this command also undoes <paramref name="next"/>), false to keep them as separate steps. After a merge,
    /// <see cref="ICommand.MemoryBytes"/> must include what <paramref name="next"/> keeps alive.
    /// </summary>
    bool TryMerge(ICommand next);
}

/// <summary>
/// Linear undo/redo stack with a step limit and a memory budget; the oldest entries are dropped first.
/// The only sanctioned way to mutate a live document.
/// </summary>
public sealed class CommandHistory
{
    private readonly LinkedList<ICommand> _undo = new();
    private readonly Stack<ICommand> _redo = new();
    private long _undoBytes;
    // Dirty tracking: every recorded step has a state id; the document state is the id of the newest undo step.
    private readonly Dictionary<ICommand, long> _stateIds = new(ReferenceEqualityComparer.Instance);
    private long _nextStateId = 1, _savedState;
    private long _baseState; // the state below the oldest undo step (changes when old steps are trimmed)

    public CommandHistory(int maxSteps = 200, long maxBytes = 1L << 30)
    {
        MaxSteps = maxSteps;
        MaxBytes = maxBytes;
    }

    public int MaxSteps { get; set; }
    public long MaxBytes { get; set; }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;
    public string? NextUndoName => _undo.Last?.Value.Name;

    private long CurrentState => _undo.Last is { } n ? _stateIds[n.Value] : _baseState;

    /// <summary>True when the document differs from the state recorded by <see cref="MarkSaved"/> (initially: the empty history).</summary>
    public bool IsDirty => CurrentState != _savedState;

    /// <summary>Records the current state as saved (after writing the file).</summary>
    public void MarkSaved() => MarkSaved(CurrentState);

    /// <summary>
    /// Identifies the current document state. Take it when capturing a snapshot for a background save and pass it to
    /// <see cref="MarkSaved(long)"/> when the save finishes, so edits made meanwhile still count as unsaved.
    /// </summary>
    public long StateToken => CurrentState;

    public void MarkSaved(long stateToken)
    {
        _savedState = stateToken;
        Changed?.Invoke();
    }

    /// <summary>Marks the document as differing from anything on disk (e.g. restored from a recovery copy).</summary>
    public void MarkUnsaved()
    {
        _savedState = -1;
        Changed?.Invoke();
    }
    public string? NextRedoName => _redo.Count > 0 ? _redo.Peek().Name : null;

    /// <summary>Raised after any execute / undo / redo / trim.</summary>
    public event Action? Changed;

    /// <summary>
    /// Does <paramref name="command"/> and records it. With <paramref name="mergeWithPrevious"/>, it is folded
    /// into the most recent step when that step is an <see cref="IMergeableCommand"/> that accepts it
    /// (and nothing has been undone since).
    /// </summary>
    public void Execute(ICommand command, bool mergeWithPrevious = false)
    {
        command.Do();
        if (mergeWithPrevious && _redo.Count == 0 && _undo.Last?.Value is IMergeableCommand last && last.TryMerge(command))
        {
            _stateIds[last] = _nextStateId++; // the step now ends in a different state
            _undoBytes += command.MemoryBytes;
            Trim();
            Changed?.Invoke();
            return;
        }
        foreach (var r in _redo) _stateIds.Remove(r);
        _redo.Clear();
        _undo.AddLast(command);
        _stateIds[command] = _nextStateId++;
        _undoBytes += command.MemoryBytes;
        Trim();
        Changed?.Invoke();
    }

    public bool Undo()
    {
        if (_undo.Last is not { } node) return false;
        _undo.RemoveLast();
        _undoBytes -= node.Value.MemoryBytes;
        node.Value.Undo();
        _redo.Push(node.Value);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Undoes the most recent step and forgets it (no redo): for a step that turned out to be pointless, such as
    /// the drawing a stroke created on a blank frame when the stroke changed nothing.
    /// </summary>
    public bool Rollback()
    {
        if (!Undo()) return false;
        _stateIds.Remove(_redo.Pop());
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        var command = _redo.Pop();
        command.Do();
        _undo.AddLast(command);
        _undoBytes += command.MemoryBytes;
        Trim();
        Changed?.Invoke();
        return true;
    }

    public void Clear()
    {
        bool dirty = IsDirty; // the document itself doesn't change: keep clean/dirty as it was
        _undo.Clear();
        _redo.Clear();
        _stateIds.Clear();
        _baseState = _nextStateId++;
        _savedState = dirty ? -1 : _baseState;
        _undoBytes = 0;
        Changed?.Invoke();
    }

    private void Trim()
    {
        // Always keep the most recent step, even if it alone exceeds the budget.
        while (_undo.Count > 1 && (_undo.Count > MaxSteps || _undoBytes > MaxBytes))
        {
            _undoBytes -= _undo.First!.Value.MemoryBytes;
            _baseState = _stateIds[_undo.First.Value]; // undoing everything left now ends here, not at the start
            _stateIds.Remove(_undo.First.Value);
            _undo.RemoveFirst();
        }
    }
}
