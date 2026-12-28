using WinPdf.Core.Models;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Viewport-only bitmap cache with an explicit byte budget and LRU eviction.
/// Keeps only visible pages (+ configurable prefetch margin) in RAM and immediately
/// disposes off-screen pages back to the buffer pool.
/// </summary>
public sealed class ViewportPageCache : IDisposable
{
    public const int RenderWidthTolerancePx = 128;
    public const long DefaultMaxCacheBytes = 64L * 1024 * 1024;
    public const long EfficiencyMaxCacheBytes = 24L * 1024 * 1024;

    private readonly IPdfDocumentSession _session;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, CacheEntry> _cached = [];
    private readonly Dictionary<int, CancellationTokenSource> _inFlight = [];
    private int _prefetchMargin;
    private long _maxCacheBytes;
    private long _accessTick;
    private long _cachedBytes;
    private int _lastFirstVisible;
    private int _lastLastVisible;
    private bool _disposed;

    private sealed class CacheEntry(RenderedPageBitmap bitmap, long lastUsedTick)
    {
        public RenderedPageBitmap Bitmap { get; } = bitmap;
        public long LastUsedTick { get; set; } = lastUsedTick;
    }

    public ViewportPageCache(
        IPdfDocumentSession session,
        int prefetchMargin = 1,
        long maxCacheBytes = DefaultMaxCacheBytes)
    {
        _session = session;
        _prefetchMargin = Math.Max(0, prefetchMargin);
        _maxCacheBytes = Math.Max(0, maxCacheBytes);
    }

    public int PrefetchMargin
    {
        get { lock (_gate) return _prefetchMargin; }
        set { lock (_gate) _prefetchMargin = Math.Max(0, value); }
    }

    public event Action<int>? PageEvicted;

    public long MaxCacheBytes
    {
        get { lock (_gate) return _maxCacheBytes; }
        set
        {
            List<int>? evicted = null;
            lock (_gate)
            {
                _maxCacheBytes = Math.Max(0, value);
                EnforceByteBudgetLocked(_lastFirstVisible, _lastLastVisible, evicted = []);
            }
            NotifyEvicted(evicted);
        }
    }

    public int MaxRenderWidthPx { get; set; } = 2560;
    public double MaxRenderMegapixels { get; set; } = 8.0;

    public int CachedPageCount
    {
        get
        {
            lock (_gate) return _cached.Count;
        }
    }

    public long CachedBytes
    {
        get
        {
            lock (_gate) return _cachedBytes;
        }
    }

    public IReadOnlyList<int> TrimToViewport(int firstVisible, int lastVisible)
    {
        var evicted = new List<int>();
        List<CancellationTokenSource>? toCancel = null;

        lock (_gate)
        {
            _lastFirstVisible = firstVisible;
            _lastLastVisible = lastVisible;

            var minKeep = Math.Max(0, firstVisible - _prefetchMargin);
            var maxKeep = Math.Min(_session.PageCount - 1, lastVisible + _prefetchMargin);

            foreach (var key in _cached.Keys.ToArray())
            {
                if (key < minKeep || key > maxKeep)
                {
                    RemoveEntryLocked(key);
                    evicted.Add(key);
                }
            }

            EnforceByteBudgetLocked(firstVisible, lastVisible, evicted);

            foreach (var key in _inFlight.Keys.ToArray())
            {
                if (key < minKeep || key > maxKeep)
                {
                    toCancel ??= [];
                    toCancel.Add(_inFlight[key]);
                    _inFlight.Remove(key);
                }
            }
        }

        if (toCancel is not null)
        {
            foreach (var cts in toCancel)
                TryCancel(cts);
        }

        return evicted;
    }

    public bool TryGetCached(
        int pageIndex,
        int targetWidthPx,
        ReadingTheme theme,
        int rotationSteps,
        ReadingColorPalette customPalette,
        bool cropMargins,
        bool hideAnnotations,
        out RenderedPageBitmap? bitmap)
    {
        lock (_gate)
        {
            if (_cached.TryGetValue(pageIndex, out var entry) &&
                entry.Bitmap.HasPixels &&
                Math.Abs(entry.Bitmap.PixelWidth - targetWidthPx) <= RenderWidthTolerancePx &&
                entry.Bitmap.Theme == theme &&
                entry.Bitmap.RotationSteps == ((rotationSteps % 4) + 4) % 4 &&
                entry.Bitmap.CropMargins == cropMargins &&
                entry.Bitmap.HideAnnotations == hideAnnotations &&
                (theme != ReadingTheme.Custom || entry.Bitmap.CustomPalette == customPalette))
            {
                entry.LastUsedTick = ++_accessTick;
                bitmap = entry.Bitmap;
                return true;
            }
        }

        bitmap = null;
        return false;
    }

    public async Task<RenderedPageBitmap?> GetOrRenderAsync(
        int pageIndex,
        int targetWidthPx,
        ReadingTheme theme,
        int rotationSteps = 0,
        CancellationToken externalCt = default,
        ReadingColorPalette? customPalette = null,
        bool cropMargins = false,
        bool hideAnnotations = false,
        bool computeLuminanceGrid = true)
    {
        var palette = customPalette ?? ReadingColorPalette.DefaultCustom;
        if (TryGetCached(pageIndex, targetWidthPx, theme, rotationSteps, palette, cropMargins, hideAnnotations, out var hit))
            return hit;

        CancellationTokenSource linkedCts;
        CancellationToken linkedToken;
        CancellationTokenSource? replacedCts = null;
        int maxWidthPx;
        double maxMegapixels;
        lock (_gate)
        {
            if (_disposed) return null;

            if (_inFlight.TryGetValue(pageIndex, out var oldCts))
            {
                replacedCts = oldCts;
                _inFlight.Remove(pageIndex);
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            linkedToken = linkedCts.Token;
            _inFlight[pageIndex] = linkedCts;
            maxWidthPx = MaxRenderWidthPx;
            maxMegapixels = MaxRenderMegapixels;
        }

        if (replacedCts is not null)
            TryCancel(replacedCts);

        try
        {
            var rendered = await _session
                .RenderPageAsync(
                    pageIndex,
                    targetWidthPx,
                    theme,
                    rotationSteps,
                    linkedToken,
                    palette,
                    cropMargins,
                    hideAnnotations,
                    computeLuminanceGrid: computeLuminanceGrid,
                    maxWidthPx: maxWidthPx,
                    maxMegapixels: maxMegapixels)
                .ConfigureAwait(false);

            List<int>? evicted = null;
            lock (_gate)
            {
                if (_disposed || linkedToken.IsCancellationRequested)
                {
                    rendered.Dispose();
                    return null;
                }

                if (_cached.TryGetValue(pageIndex, out var previous))
                {
                    _cachedBytes = Math.Max(0, _cachedBytes - previous.Bitmap.ByteLength);
                    previous.Bitmap.Dispose();
                }

                _cached[pageIndex] = new CacheEntry(rendered, ++_accessTick);
                _cachedBytes += rendered.ByteLength;
                evicted = [];
                EnforceByteBudgetLocked(_lastFirstVisible, _lastLastVisible, evicted, protectedPage: pageIndex);

                if (_inFlight.TryGetValue(pageIndex, out var active) && ReferenceEquals(active, linkedCts))
                {
                    _inFlight.Remove(pageIndex);
                }
            }

            NotifyEvicted(evicted);
            return rendered;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            lock (_gate)
            {
                if (_inFlight.TryGetValue(pageIndex, out var active) && ReferenceEquals(active, linkedCts))
                {
                    _inFlight.Remove(pageIndex);
                }
            }

            linkedCts.Dispose();
        }
    }

    /// <summary>
    /// Releases the CPU-side BGRA buffer for a cached page after it has been uploaded to a UI surface,
    /// avoiding duplicate pixel storage in the UI process while preserving metadata and byte accounting.
    /// </summary>
    public void ReleasePagePixelBuffer(int pageIndex, RenderedPageBitmap expectedBitmap)
    {
        lock (_gate)
        {
            if (_cached.TryGetValue(pageIndex, out var entry) && ReferenceEquals(entry.Bitmap, expectedBitmap))
            {
                var freed = entry.Bitmap.ReleasePixelBuffer();
                if (freed > 0)
                    _cachedBytes = Math.Max(0, _cachedBytes - freed);
            }
        }
    }

    public void InvalidateAll()
    {
        CancellationTokenSource[] toCancel;
        lock (_gate)
        {
            toCancel = _inFlight.Values.ToArray();
            _inFlight.Clear();

            foreach (var entry in _cached.Values)
            {
                entry.Bitmap.Dispose();
            }
            _cached.Clear();
            _cachedBytes = 0;
        }

        foreach (var cts in toCancel)
            TryCancel(cts);
    }

    private void RemoveEntryLocked(int pageIndex)
    {
        if (_cached.Remove(pageIndex, out var entry))
        {
            _cachedBytes = Math.Max(0, _cachedBytes - entry.Bitmap.ByteLength);
            entry.Bitmap.Dispose();
        }
    }

    private void EnforceByteBudgetLocked(int firstVisible, int lastVisible, List<int>? evicted, int protectedPage = -1)
    {
        if (_maxCacheBytes <= 0 || _cachedBytes <= _maxCacheBytes || _cached.Count <= 1)
            return;

        // First evict least-recently-used pages outside the visible range, then oldest remaining if still over budget.
        var candidates = _cached
            .Where(kv => kv.Key != protectedPage)
            .OrderBy(kv => kv.Key >= firstVisible && kv.Key <= lastVisible ? 1 : 0)
            .ThenBy(kv => kv.Value.LastUsedTick)
            .Select(kv => kv.Key)
            .ToArray();

        foreach (var key in candidates)
        {
            if (_cachedBytes <= _maxCacheBytes || _cached.Count <= 1)
                break;

            RemoveEntryLocked(key);
            evicted?.Add(key);
        }
    }

    private void NotifyEvicted(List<int>? evicted)
    {
        if (evicted is null || evicted.Count == 0) return;
        var handler = PageEvicted;
        if (handler is null) return;
        foreach (var pageIdx in evicted)
            handler(pageIdx);
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            InvalidateAll();
        }
    }
}
