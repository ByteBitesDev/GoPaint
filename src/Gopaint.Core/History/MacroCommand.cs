namespace Gopaint.Core.History;

/// <summary>
/// Several commands that undo and redo as one step. Built by <b>applying</b> the steps one after another
/// (<see cref="Apply"/>), because a later step is usually built from the document state an earlier one leaves
/// (e.g. merge-downs after moves). The macro is therefore already applied when it is handed to
/// <see cref="CommandHistory.Execute(ICommand, bool)"/>, so its first <see cref="Do"/> does nothing.
/// </summary>
public sealed class MacroCommand : ICommand
{
    private readonly List<ICommand> _steps = new();
    private bool _applied;

    public MacroCommand(string name) => Name = name;

    public string Name { get; }
    public long MemoryBytes => _steps.Sum(s => s.MemoryBytes);
    public int StepCount => _steps.Count;

    /// <summary>Does <paramref name="step"/> now and records it.</summary>
    public void Apply(ICommand step)
    {
        step.Do();
        _steps.Add(step);
        _applied = true;
    }

    /// <summary>Undoes every applied step, newest first — for a build that has to give up half-way.</summary>
    public void Abort()
    {
        for (int i = _steps.Count - 1; i >= 0; i--) _steps[i].Undo();
        _steps.Clear();
        _applied = false;
    }

    public void Do()
    {
        if (_applied)
        {
            _applied = false; // built already applied: the history's first Do is a no-op
            return;
        }
        foreach (var s in _steps) s.Do();
    }

    public void Undo()
    {
        _applied = false;
        for (int i = _steps.Count - 1; i >= 0; i--) _steps[i].Undo();
    }
}
