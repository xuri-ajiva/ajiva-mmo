namespace Engine.Editor.Workspace;

/// <summary>A reversible editor action recorded on an <see cref="UndoStack"/>.</summary>
public interface IEditorCommand
{
    string Label { get; }
    void Execute();
    void Undo();

    /// <summary>
    /// Attempts to fold <paramref name="newer"/> into this command (for continuous slider/gizmo drags so releasing
    /// leaves one undo entry instead of one per frame).
    /// </summary>
    bool TryMerge(IEditorCommand newer) => false;
}

/// <summary>Simple reversible command backed by delegates, with optional merge key for drag coalescing.</summary>
public sealed class DelegateCommand(string label, Action execute, Action undo, string? mergeKey = null) : IEditorCommand
{
    private Action _execute = execute;

    public string Label { get; } = label;
    public string? MergeKey { get; } = mergeKey;

    public void Execute() => _execute();
    public void Undo() => undo();

    public bool TryMerge(IEditorCommand newer)
    {
        if (MergeKey is null || newer is not DelegateCommand other || other.MergeKey != MergeKey)
            return false;
        _execute = other._execute;
        return true;
    }
}

/// <summary>Per-document bounded undo/redo stack with optional continuous-drag coalescing.</summary>
public sealed class UndoStack(i32 maxDepth = 200)
{
    private readonly List<IEditorCommand> _undo = [];
    private readonly List<IEditorCommand> _redo = [];

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public i32 UndoCount => _undo.Count;
    public i32 RedoCount => _redo.Count;
    public string? UndoLabel => _undo.Count > 0 ? _undo[^1].Label : null;
    public string? RedoLabel => _redo.Count > 0 ? _redo[^1].Label : null;

    public event Action? Changed;

    /// <summary>Executes <paramref name="command"/> and pushes it onto the undo stack.</summary>
    public void Push(IEditorCommand command, bool alreadyExecuted = false)
    {
        if (!alreadyExecuted) command.Execute();
        _redo.Clear();

        if (_undo.Count > 0 && _undo[^1].TryMerge(command))
        {
            Changed?.Invoke();
            return;
        }

        _undo.Add(command);
        if (_undo.Count > maxDepth)
            _undo.RemoveAt(0);
        Changed?.Invoke();
    }

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        var cmd = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        cmd.Undo();
        _redo.Add(cmd);
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        var cmd = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        cmd.Execute();
        _undo.Add(cmd);
        Changed?.Invoke();
        return true;
    }

    public void Clear()
    {
        if (_undo.Count == 0 && _redo.Count == 0) return;
        _undo.Clear();
        _redo.Clear();
        Changed?.Invoke();
    }
}
