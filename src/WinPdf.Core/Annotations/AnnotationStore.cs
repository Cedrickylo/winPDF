using WinPdf.Core.Models;

namespace WinPdf.Core.Annotations;

/// <summary>
/// Immutable snapshot of all mutable properties on an <see cref="AnnotationItem"/> for Undo/Redo.
/// </summary>
public sealed record AnnotationSnapshot(
    PdfNormalizedRect Bounds,
    uint ColorArgb,
    double StrokeWidth,
    double Opacity,
    double FontSize,
    string Text,
    string Author,
    string? ImagePath,
    string? AttachmentFilePath,
    string? LinkUrl,
    int? LinkPageIndex,
    string? LinkDisplayText,
    string? FormMarkSymbol,
    uint? BackgroundCoverArgb,
    double RotationDegrees,
    bool IsModified,
    IReadOnlyList<IReadOnlyList<NormalizedPoint>> Strokes,
    IReadOnlyList<PdfNormalizedRect> TextRects)
{
    public static AnnotationSnapshot Capture(AnnotationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var strokesCopy = item.Strokes.Count == 0
            ? (IReadOnlyList<IReadOnlyList<NormalizedPoint>>)[]
            : item.Strokes.Select(s => (IReadOnlyList<NormalizedPoint>)s.ToArray()).ToArray();
        var textRectsCopy = item.TextRects.Count == 0
            ? (IReadOnlyList<PdfNormalizedRect>)[]
            : item.TextRects.ToArray();

        return new AnnotationSnapshot(
            item.Bounds,
            item.ColorArgb,
            item.StrokeWidth,
            item.Opacity,
            item.FontSize,
            item.Text,
            item.Author,
            item.ImagePath,
            item.AttachmentFilePath,
            item.LinkUrl,
            item.LinkPageIndex,
            item.LinkDisplayText,
            item.FormMarkSymbol,
            item.BackgroundCoverArgb,
            item.RotationDegrees,
            item.IsModified,
            strokesCopy,
            textRectsCopy);
    }

    public void ApplyTo(AnnotationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        item.Bounds = Bounds;
        item.ColorArgb = ColorArgb;
        item.StrokeWidth = StrokeWidth;
        item.Opacity = Opacity;
        item.FontSize = FontSize;
        item.Text = Text;
        item.Author = Author;
        item.ImagePath = ImagePath;
        item.AttachmentFilePath = AttachmentFilePath;
        item.LinkUrl = LinkUrl;
        item.LinkPageIndex = LinkPageIndex;
        item.LinkDisplayText = LinkDisplayText;
        item.FormMarkSymbol = FormMarkSymbol;
        item.BackgroundCoverArgb = BackgroundCoverArgb;
        item.RotationDegrees = RotationDegrees;
        item.IsModified = IsModified;

        item.Strokes.Clear();
        foreach (var stroke in Strokes)
            item.Strokes.Add([.. stroke]);

        item.TextRects.Clear();
        foreach (var tr in TextRects)
            item.TextRects.Add(tr);
    }

    public bool HasSameState(AnnotationSnapshot other)
    {
        if (Bounds != other.Bounds ||
            ColorArgb != other.ColorArgb ||
            Math.Abs(StrokeWidth - other.StrokeWidth) > 0.0001 ||
            Math.Abs(Opacity - other.Opacity) > 0.0001 ||
            Math.Abs(FontSize - other.FontSize) > 0.0001 ||
            !string.Equals(Text, other.Text, StringComparison.Ordinal) ||
            !string.Equals(Author, other.Author, StringComparison.Ordinal) ||
            !string.Equals(ImagePath, other.ImagePath, StringComparison.Ordinal) ||
            !string.Equals(AttachmentFilePath, other.AttachmentFilePath, StringComparison.Ordinal) ||
            !string.Equals(LinkUrl, other.LinkUrl, StringComparison.Ordinal) ||
            LinkPageIndex != other.LinkPageIndex ||
            !string.Equals(LinkDisplayText, other.LinkDisplayText, StringComparison.Ordinal) ||
            !string.Equals(FormMarkSymbol, other.FormMarkSymbol, StringComparison.Ordinal) ||
            BackgroundCoverArgb != other.BackgroundCoverArgb ||
            Math.Abs(RotationDegrees - other.RotationDegrees) > 0.01 ||
            Strokes.Count != other.Strokes.Count ||
            TextRects.Count != other.TextRects.Count)
        {
            return false;
        }

        for (var i = 0; i < TextRects.Count; i++)
        {
            if (TextRects[i] != other.TextRects[i]) return false;
        }

        for (var s = 0; s < Strokes.Count; s++)
        {
            var a = Strokes[s];
            var b = other.Strokes[s];
            if (a.Count != b.Count) return false;
            for (var p = 0; p < a.Count; p++)
            {
                if (a[p] != b[p]) return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Per-document annotation store supporting full Undo/Redo (add, remove, move, resize, edit, and batch) and fast per-page queries.
/// </summary>
public sealed class AnnotationStore
{
    private const int MaxUndoDepth = 200;

    private readonly List<AnnotationItem> _items = [];
    private readonly Stack<UndoRecord> _undoStack = new();
    private readonly Stack<UndoRecord> _redoStack = new();
    private List<UndoRecord>? _activeBatch;
    private string? _activeBatchLabel;
    private bool _hasPdfItemDeleted;

    private enum UndoKind
    {
        Add,
        Remove,
        Mutate,
        Batch
    }

    private sealed record UndoRecord(
        UndoKind Kind,
        AnnotationItem? Item,
        int Index,
        AnnotationSnapshot? Before,
        AnnotationSnapshot? After,
        bool PrevHasPdfItemDeleted,
        bool NextHasPdfItemDeleted,
        string Label,
        string? CoalesceKey = null,
        DateTimeOffset TimestampUtc = default,
        IReadOnlyList<UndoRecord>? BatchItems = null);

    public IReadOnlyList<AnnotationItem> Items => _items;
    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public string? UndoDescription => _undoStack.Count > 0 ? _undoStack.Peek().Label : null;
    public string? RedoDescription => _redoStack.Count > 0 ? _redoStack.Peek().Label : null;
    public int Count => _items.Count;

    public event Action? Changed;

    /// <summary>Fired whenever a new user action is pushed onto the undo stack (excluding undo/redo replays and coalesced updates).</summary>
    public event Action? ActionRecorded;

    public static AnnotationSnapshot CaptureSnapshot(AnnotationItem item) => AnnotationSnapshot.Capture(item);

    public IReadOnlyList<AnnotationItem> GetForPage(int pageIndex)
    {
        return _items.Where(a => a.PageIndex == pageIndex).ToList();
    }

    public void BeginBatch(string label = "Edit")
    {
        if (_activeBatch is not null)
            CommitBatch();
        _activeBatch = [];
        _activeBatchLabel = string.IsNullOrWhiteSpace(label) ? "Edit" : label;
    }

    public void CommitBatch()
    {
        if (_activeBatch is null) return;
        var batch = _activeBatch;
        var label = _activeBatchLabel ?? "Edit";
        _activeBatch = null;
        _activeBatchLabel = null;

        if (batch.Count == 0) return;

        var record = batch.Count == 1
            ? batch[0]
            : new UndoRecord(
                UndoKind.Batch,
                Item: null,
                Index: -1,
                Before: null,
                After: null,
                PrevHasPdfItemDeleted: batch[0].PrevHasPdfItemDeleted,
                NextHasPdfItemDeleted: batch[^1].NextHasPdfItemDeleted,
                Label: label,
                TimestampUtc: DateTimeOffset.UtcNow,
                BatchItems: batch);

        PushUndoRecord(record);
    }

    public void CancelBatch()
    {
        if (_activeBatch is null) return;
        var batch = _activeBatch;
        _activeBatch = null;
        _activeBatchLabel = null;

        for (var i = batch.Count - 1; i >= 0; i--)
            RevertRecord(batch[i]);

        if (batch.Count > 0)
            Changed?.Invoke();
    }

    public void Add(AnnotationItem item, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        _items.Add(item);
        var actionLabel = label ?? $"Add {item.DisplayKind}";
        var rec = new UndoRecord(
            UndoKind.Add,
            item,
            _items.Count - 1,
            Before: null,
            After: null,
            PrevHasPdfItemDeleted: _hasPdfItemDeleted,
            NextHasPdfItemDeleted: _hasPdfItemDeleted,
            Label: actionLabel,
            TimestampUtc: DateTimeOffset.UtcNow);

        RecordOrBatch(rec);
        Changed?.Invoke();
    }

    public bool RemoveById(string id, string? label = null)
    {
        var idx = _items.FindIndex(a => string.Equals(a.Id, id, StringComparison.Ordinal));
        if (idx < 0) return false;

        var removed = _items[idx];
        var prevDeleted = _hasPdfItemDeleted;
        if (removed.IsFromPdf) _hasPdfItemDeleted = true;
        _items.RemoveAt(idx);

        var actionLabel = label ?? $"Delete {removed.DisplayKind}";
        var rec = new UndoRecord(
            UndoKind.Remove,
            removed,
            idx,
            Before: null,
            After: null,
            PrevHasPdfItemDeleted: prevDeleted,
            NextHasPdfItemDeleted: _hasPdfItemDeleted,
            Label: actionLabel,
            TimestampUtc: DateTimeOffset.UtcNow);

        RecordOrBatch(rec);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Records an in-place mutation (move, resize, recolor, text edit, opacity/stroke/font change, etc.) on the undo stack.
    /// Returns false if no effective state changed.
    /// </summary>
    public bool RecordMutation(
        AnnotationItem item,
        AnnotationSnapshot before,
        string label = "Edit Annotation",
        string? coalesceKey = null,
        TimeSpan? coalesceWindow = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(before);

        var afterCheck = AnnotationSnapshot.Capture(item);
        if (before.HasSameState(afterCheck))
            return false;

        if (item.IsFromPdf)
            item.IsModified = true;

        var after = afterCheck with { IsModified = item.IsModified };
        var now = DateTimeOffset.UtcNow;

        if (_activeBatch is null &&
            !string.IsNullOrEmpty(coalesceKey) &&
            _undoStack.Count > 0 &&
            _undoStack.Peek() is { Kind: UndoKind.Mutate } top &&
            ReferenceEquals(top.Item, item) &&
            string.Equals(top.CoalesceKey, coalesceKey, StringComparison.Ordinal) &&
            (now - top.TimestampUtc) <= (coalesceWindow ?? TimeSpan.FromMilliseconds(1200)))
        {
            _undoStack.Pop();
            _undoStack.Push(top with { After = after, TimestampUtc = now, Label = label });
            _redoStack.Clear();
            Changed?.Invoke();
            return true;
        }

        var rec = new UndoRecord(
            UndoKind.Mutate,
            item,
            Index: -1,
            Before: before,
            After: after,
            PrevHasPdfItemDeleted: _hasPdfItemDeleted,
            NextHasPdfItemDeleted: _hasPdfItemDeleted,
            Label: label,
            CoalesceKey: coalesceKey,
            TimestampUtc: now);

        RecordOrBatch(rec);
        Changed?.Invoke();
        return true;
    }

    public bool Undo()
    {
        if (_activeBatch is not null)
            CommitBatch();

        if (_undoStack.Count == 0) return false;
        var rec = _undoStack.Pop();
        RevertRecord(rec);
        _redoStack.Push(rec);
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_activeBatch is not null)
            CommitBatch();

        if (_redoStack.Count == 0) return false;
        var rec = _redoStack.Pop();
        ApplyRecord(rec);
        _undoStack.Push(rec);
        Changed?.Invoke();
        return true;
    }

    private void RecordOrBatch(UndoRecord record)
    {
        if (_activeBatch is not null)
        {
            _activeBatch.Add(record);
            return;
        }

        PushUndoRecord(record);
    }

    private void PushUndoRecord(UndoRecord record)
    {
        _undoStack.Push(record);
        if (_undoStack.Count > MaxUndoDepth)
        {
            var items = _undoStack.ToArray(); // top-first
            _undoStack.Clear();
            for (var i = MaxUndoDepth - 1; i >= 0; i--)
                _undoStack.Push(items[i]);
        }

        _redoStack.Clear();
        ActionRecorded?.Invoke();
    }

    private void RevertRecord(UndoRecord rec)
    {
        switch (rec.Kind)
        {
            case UndoKind.Add:
                if (rec.Item is not null)
                    _items.Remove(rec.Item);
                _hasPdfItemDeleted = rec.PrevHasPdfItemDeleted;
                break;

            case UndoKind.Remove:
                if (rec.Item is not null)
                {
                    var insertIdx = Math.Clamp(rec.Index, 0, _items.Count);
                    _items.Insert(insertIdx, rec.Item);
                }
                _hasPdfItemDeleted = rec.PrevHasPdfItemDeleted;
                break;

            case UndoKind.Mutate:
                if (rec.Item is not null && rec.Before is not null)
                    rec.Before.ApplyTo(rec.Item);
                break;

            case UndoKind.Batch:
                if (rec.BatchItems is not null)
                {
                    for (var i = rec.BatchItems.Count - 1; i >= 0; i--)
                        RevertRecord(rec.BatchItems[i]);
                }
                break;
        }
    }

    private void ApplyRecord(UndoRecord rec)
    {
        switch (rec.Kind)
        {
            case UndoKind.Add:
                if (rec.Item is not null)
                {
                    var insertIdx = Math.Clamp(rec.Index, 0, _items.Count);
                    _items.Insert(insertIdx, rec.Item);
                }
                _hasPdfItemDeleted = rec.NextHasPdfItemDeleted;
                break;

            case UndoKind.Remove:
                if (rec.Item is not null)
                    _items.Remove(rec.Item);
                _hasPdfItemDeleted = rec.NextHasPdfItemDeleted;
                break;

            case UndoKind.Mutate:
                if (rec.Item is not null && rec.After is not null)
                    rec.After.ApplyTo(rec.Item);
                break;

            case UndoKind.Batch:
                if (rec.BatchItems is not null)
                {
                    for (var i = 0; i < rec.BatchItems.Count; i++)
                        ApplyRecord(rec.BatchItems[i]);
                }
                break;
        }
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

    public IEnumerable<AnnotationItem> UserEditItems => _items.Where(a => !a.IsFromPdf || a.IsModified);
    public bool HasPdfBackedItems => _items.Any(a => a.IsFromPdf);

    public void RestoreItems(IEnumerable<AnnotationItem> items)
    {
        _activeBatch = null;
        _activeBatchLabel = null;
        _items.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
        foreach (var item in items)
        {
            _items.Add(item);
            _undoStack.Push(new UndoRecord(
                UndoKind.Add,
                item,
                _items.Count - 1,
                Before: null,
                After: null,
                PrevHasPdfItemDeleted: false,
                NextHasPdfItemDeleted: false,
                Label: $"Add {item.DisplayKind}",
                TimestampUtc: DateTimeOffset.UtcNow));
        }
    }

    public void Clear()
    {
        _activeBatch = null;
        _activeBatchLabel = null;
        _items.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
        Changed?.Invoke();
    }

    public void ClearSilent()
    {
        _activeBatch = null;
        _activeBatchLabel = null;
        _hasPdfItemDeleted = false;
        _items.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
    }
}
