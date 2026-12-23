namespace ReaderDeck.App;

/// <summary>
/// Undo and redo steps of one document. Each state has a number, so the document knows when undoing
/// brought it back to what is saved on disk.
/// </summary>
public sealed class UndoHistory<T>(Func<T, long> size, int maxSteps = 50, long maxBytes = 256L << 20)
{
    /// <summary>A step between two states: its name, and the state on the other side of it.</summary>
    private sealed record Step(string Name, T State, int StateId);

    private readonly List<Step> _undo = [], _redo = [];
    private int _lastId;

    /// <summary>The number of the current state (0: as opened).</summary>
    public int StateId { get; private set; }
    public int SavedId { get; private set; }
    public bool IsSaved => StateId == SavedId;
    public string? UndoName => _undo.Count > 0 ? _undo[^1].Name : null;
    public string? RedoName => _redo.Count > 0 ? _redo[^1].Name : null;

    /// <summary>An edit was made; <paramref name="before"/> is the state it started from.</summary>
    public void Record(string name, T before)
    {
        _redo.Clear();
        _undo.Add(new Step(name, before, StateId));
        StateId = ++_lastId;
        while (_undo.Count > maxSteps || (_undo.Count > 1 && _undo.Sum(s => size(s.State)) > maxBytes)) _undo.RemoveAt(0);
    }

    /// <summary>The state to go to. Nothing changes until <see cref="Moved"/>, so a failed restore loses no step.</summary>
    public T? Peek(bool redo) => (redo ? _redo : _undo) is { Count: > 0 } l ? l[^1].State : default;

    /// <summary>The document went to the state from <see cref="Peek"/>; <paramref name="left"/> is the state it was in.</summary>
    public string Moved(bool redo, T left)
    {
        var (from, to) = redo ? (_redo, _undo) : (_undo, _redo);
        var step = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(new Step(step.Name, left, StateId));
        StateId = step.StateId;
        return step.Name;
    }

    public void MarkSaved() => SavedId = StateId;

    /// <summary>An edit was made that cannot be undone: the steps before it are of no use any more.</summary>
    public void Forget()
    {
        _undo.Clear(); _redo.Clear();
        StateId = ++_lastId;
    }

    /// <summary>A document was opened.</summary>
    public void Clear()
    {
        _undo.Clear(); _redo.Clear();
        StateId = SavedId = _lastId = 0;
    }
}
