namespace WinPdf.Core.Annotations;

/// <summary>
/// Per-document annotation store supporting full Undo/Redo and fast per-page queries.
/// </summary>
public sealed class AnnotationStore
{
    private readonly List<AnnotationItem> _items = [];
    private readonly Stack<UndoRecord> _undoStack = new();
    private readonly Stack<UndoRecord> _redoStack = new();

    private sealed record UndoRecord(bool WasAdd, AnnotationItem Item, int Index);

    public IReadOnlyList<AnnotationItem> Items => _items;
    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public int Count => _items.Count;

    public event Action? Changed;

    public IReadOnlyList<AnnotationItem> GetForPage(int pageIndex)
    {
        return _items.Where(a => a.PageIndex == pageIndex).ToList();
    }

    public void Add(AnnotationItem item)
    {
        _items.Add(item);
        _undoStack.Push(new UndoRecord(true, item, _items.Count - 1));
        _redoStack.Clear();
        Changed?.Invoke();
    }

    public bool RemoveById(string id)
    {
        var idx = _items.FindIndex(a => string.Equals(a.Id, id, StringComparison.Ordinal));
        if (idx < 0) return false;

        var removed = _items[idx];
        _items.RemoveAt(idx);
        _undoStack.Push(new UndoRecord(false, removed, idx));
        _redoStack.Clear();
        Changed?.Invoke();
        return true;
    }

    public bool Undo()
    {
        if (_undoStack.Count == 0) return false;
        var rec = _undoStack.Pop();
        if (rec.WasAdd)
        {
            _items.Remove(rec.Item);
        }
        else
        {
            var insertIdx = Math.Clamp(rec.Index, 0, _items.Count);
            _items.Insert(insertIdx, rec.Item);
        }

        _redoStack.Push(rec);
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redoStack.Count == 0) return false;
        var rec = _redoStack.Pop();
        if (rec.WasAdd)
        {
            var insertIdx = Math.Clamp(rec.Index, 0, _items.Count);
            _items.Insert(insertIdx, rec.Item);
        }
        else
        {
            _items.Remove(rec.Item);
        }

        _undoStack.Push(rec);
        Changed?.Invoke();
        return true;
    }

    public void NotifyItemMutated()
    {
        Changed?.Invoke();
    }

    public void RestoreItems(IEnumerable<AnnotationItem> items)
    {
        _items.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
        foreach (var item in items)
        {
            _items.Add(item);
            _undoStack.Push(new UndoRecord(true, item, _items.Count - 1));
        }
    }

    public void Clear()
    {
        _items.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
        Changed?.Invoke();
    }

    public void ClearSilent()
    {
        _items.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
    }
}
