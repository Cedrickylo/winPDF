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
        if (removed.IsFromPdf) _hasPdfItemDeleted = true;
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

    public void NotifyItemMutated(AnnotationItem? item = null)
    {
        if (item is not null)
        {
            if (item.IsFromPdf) item.IsModified = true;
        }
        else
        {
            foreach (var a in _items)
                if (a.IsFromPdf) a.IsModified = true;
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Loads existing editable annotations from the opened PDF silently (does not mark document dirty or push Undo entries).
    /// </summary>
    public void LoadFromPdfSilent(IEnumerable<AnnotationItem> pdfItems)
    {
        // Keep locally-modified items restored from recovery; drop pristine ones (re-read from file)
        _items.RemoveAll(a => a.IsFromPdf && !a.IsModified);
        var keptKeys = _items.Where(a => a.IsFromPdf && a.SourceAnnotIndex.HasValue)
            .Select(a => (a.PageIndex, a.SourceAnnotIndex!.Value)).ToHashSet();
        var loaded = pdfItems
            .Where(i => !(i.SourceAnnotIndex.HasValue && keptKeys.Contains((i.PageIndex, i.SourceAnnotIndex.Value))))
            .ToList();
        if (loaded.Count > 0)
            _items.InsertRange(0, loaded);
    }

    /// <summary>True when there are items the user added or changed (excludes pristine annotations read from the file).</summary>
    public bool HasUserEdits => _items.Any(a => !a.IsFromPdf || a.IsModified) || _hasPdfItemDeleted;

    private bool _hasPdfItemDeleted;
    public IEnumerable<AnnotationItem> UserEditItems => _items.Where(a => !a.IsFromPdf || a.IsModified);
    public bool HasPdfBackedItems => _items.Any(a => a.IsFromPdf);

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
        _hasPdfItemDeleted = false;
        _items.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
    }
}
