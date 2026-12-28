using WinPdf.Core.Models;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Viewport-only bitmap cache. Keeps only visible pages (+ configurable prefetch margin)
/// in RAM and immediately disposes off-screen pages back to the buffer pool.
/// </summary>
public sealed class ViewportPageCache : IDisposable
{
    public const int RenderWidthTolerancePx = 48;

    private readonly PdfiumDocumentSession _session;
    private readonly int _prefetchMargin;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, RenderedPageBitmap> _cached = [];
    private readonly Dictionary<int, CancellationTokenSource> _inFlight = [];
    private bool _disposed;

    public ViewportPageCache(PdfiumDocumentSession session, int prefetchMargin = 1)
    {
        _session = session;
        _prefetchMargin = Math.Max(0, prefetchMargin);
    }

    public int CachedPageCount
    {
        get
        {
            lock (_gate) return _cached.Count;
        }
    }

    public IReadOnlyList<int> TrimToViewport(int firstVisible, int lastVisible)
    {
        var minKeep = Math.Max(0, firstVisible - _prefetchMargin);
        var maxKeep = Math.Min(_session.PageCount - 1, lastVisible + _prefetchMargin);
        var evicted = new List<int>();

        lock (_gate)
        {
            foreach (var key in _cached.Keys.ToArray())
            {
                if (key < minKeep || key > maxKeep)
                {
                    _cached[key].Dispose();
                    _cached.Remove(key);
                    evicted.Add(key);
                }
            }

            List<CancellationTokenSource>? toCancel = null;
            foreach (var key in _inFlight.Keys.ToArray())
            {
                if (key < minKeep || key > maxKeep)
                {
                    toCancel ??= [];
                    toCancel.Add(_inFlight[key]);
                    _inFlight.Remove(key);
                }
            }

            if (toCancel is not null)
            {
                foreach (var cts in toCancel)
                    TryCancel(cts);
            }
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
            if (_cached.TryGetValue(pageIndex, out var existing) &&
                !existing.IsDisposed &&
                Math.Abs(existing.PixelWidth - targetWidthPx) <= RenderWidthTolerancePx &&
                existing.Theme == theme &&
                existing.RotationSteps == ((rotationSteps % 4) + 4) % 4 &&
                existing.CropMargins == cropMargins &&
                existing.HideAnnotations == hideAnnotations &&
                (theme != ReadingTheme.Custom || existing.CustomPalette == customPalette))
            {
                bitmap = existing;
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
        bool hideAnnotations = false)
    {
        var palette = customPalette ?? ReadingColorPalette.DefaultCustom;
        if (TryGetCached(pageIndex, targetWidthPx, theme, rotationSteps, palette, cropMargins, hideAnnotations, out var hit))
            return hit;

        CancellationTokenSource linkedCts;
        CancellationToken linkedToken;
        CancellationTokenSource? replacedCts = null;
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
        }

        if (replacedCts is not null)
            TryCancel(replacedCts);

        try
        {
            var rendered = await _session
                .RenderPageAsync(pageIndex, targetWidthPx, theme, rotationSteps, linkedToken, palette, cropMargins, hideAnnotations)
                .ConfigureAwait(false);

            lock (_gate)
            {
                if (_disposed || linkedToken.IsCancellationRequested)
                {
                    rendered.Dispose();
                    return null;
                }

                if (_cached.TryGetValue(pageIndex, out var previous))
                {
                    previous.Dispose();
                }

                _cached[pageIndex] = rendered;
                if (_inFlight.TryGetValue(pageIndex, out var active) && ReferenceEquals(active, linkedCts))
                {
                    _inFlight.Remove(pageIndex);
                }

                return rendered;
            }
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

    public void InvalidateAll()
    {
        CancellationTokenSource[] toCancel;
        lock (_gate)
        {
            toCancel = _inFlight.Values.ToArray();
            _inFlight.Clear();

            foreach (var bmp in _cached.Values)
            {
                bmp.Dispose();
            }
            _cached.Clear();
        }

        foreach (var cts in toCancel)
            TryCancel(cts);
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
