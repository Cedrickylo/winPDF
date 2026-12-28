using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using WinPdf.App.Services;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;

namespace WinPdf.App.Controls;

/// <summary>
/// Reusable Win2D 512x512 tiled rendering overlay for crisp, low-GPU (&lt;1%) high-zoom PDF rendering.
/// Wraps a demand-invalidated <see cref="CanvasControl"/> (zero idle GPU), keeps an LRU cache of
/// GPU <see cref="CanvasBitmap"/> tiles sized to the active hardware tier / power mode, and passes
/// all pointer/ink/annotation input through untouched (<see cref="UIElement.IsHitTestVisible"/> = false).
/// </summary>
public sealed class PdfTiledPageSurface : Canvas
{
    public const int TileSizePx = 512;

    private const int ZoomBucketStepPx = 64;
    private const int MinFullPageWidthPx = 64;
    private const int MaxFullPageWidthPx = 16384;
    private const int LowOrEfficiencyMaxTiles = 16;
    private const int StandardOrHighMaxTiles = 28;
    private const double MaxCanvasDipExtent = 4096.0;
    private const double CanvasSizeQuantizeDip = 64.0;
    private const double CanvasShrinkHysteresisDip = 192.0;

    /// <summary>
    /// Cache key for a single 512x512 tile in the page's quantized pixel grid.
    /// </summary>
    public readonly record struct TileKey(int ZoomBucketPx, int TileX, int TileY);

    private readonly record struct RenderContext(
        IPdfDocumentSession Session,
        int PageIndex,
        ReadingTheme Theme,
        ReadingColorPalette Palette,
        int RotationSteps,
        bool HideAnnotations);

    private readonly record struct TileRenderPlan(
        TileKey Key,
        PdfNormalizedRect RequestRegion,
        PdfNormalizedRect DestNormRect,
        double DistanceSqToCenter);

    private sealed class TileEntry(TileKey key, CanvasBitmap bitmap, PdfNormalizedRect destNormRect)
    {
        public TileKey Key { get; } = key;
        public CanvasBitmap Bitmap { get; } = bitmap;
        public PdfNormalizedRect DestNormRect { get; } = destNormRect;
    }

    private sealed class InFlightTile(CancellationTokenSource cts, Task completionTask)
    {
        public CancellationTokenSource Cts { get; } = cts;
        public Task CompletionTask { get; set; } = completionTask;
    }

    private readonly ScaleTransform _canvasScale = new();
    private readonly TranslateTransform _canvasTranslate = new();
    private readonly TransformGroup _canvasTransform = new();
    private readonly Dictionary<TileKey, LinkedListNode<TileEntry>> _tileCache = new();
    private readonly LinkedList<TileEntry> _lruList = new();
    private readonly Dictionary<TileKey, InFlightTile> _inFlightTiles = new();
    private readonly HashSet<TileKey> _activeVisibleTiles = new();

    private CanvasControl? _canvas;
    private CanvasDevice? _subscribedDevice;
    private TaskCompletionSource<CanvasDevice?>? _deviceReadyTcs;

    private RenderContext? _currentContext;
    private PdfNormalizedRect _visibleRect;
    private bool _hasVisibleRect;
    private int _activeZoomBucketPx;
    private long _generation;
    private bool _isUnloaded;
    private bool _powerEventsSubscribed;
    private bool _mapSurfaceToVisibleRect;
    private bool _deviceLostPendingRecovery;

    // Layout metrics in DIPs, updated on UI thread and read during OnCanvasDraw.
    private double _pageDipWidth;
    private double _pageDipHeight;
    private double _canvasOriginDipX;
    private double _canvasOriginDipY;
    private double _canvasDipWidth;
    private double _canvasDipHeight;
    private double _canvasRenderScale = 1.0;

    public PdfTiledPageSurface()
    {
        IsHitTestVisible = false;
        Background = null;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        _canvasTransform.Children.Add(_canvasScale);
        _canvasTransform.Children.Add(_canvasTranslate);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    /// <summary>
    /// Raised when the backing DirectX/Win2D device is lost and all cached GPU tiles are discarded.
    /// </summary>
    public event EventHandler? DeviceLost;

    /// <summary>
    /// When <c>false</c> (default), this control spans the full page bounds and automatically
    /// positions/sizes its inner <see cref="CanvasControl"/> to cover only <c>visibleRect</c>.
    /// When <c>true</c>, the caller has already sized and positioned this control to match <c>visibleRect</c>.
    /// </summary>
    public bool MapSurfaceToVisibleRect
    {
        get => _mapSurfaceToVisibleRect;
        set
        {
            if (_mapSurfaceToVisibleRect == value) return;
            _mapSurfaceToVisibleRect = value;
            if (DispatcherQueue?.HasThreadAccess != false)
            {
                UpdateCanvasPlacement(invalidateIfChanged: true);
            }
        }
    }

    /// <summary>
    /// Number of GPU <see cref="CanvasBitmap"/> tiles currently resident in this surface's LRU cache.
    /// </summary>
    public int CachedTileCount => _tileCache.Count;

    /// <summary>
    /// Active quantized full-page width in pixels for the current tile grid.
    /// </summary>
    public int ActiveZoomBucketPx => _activeZoomBucketPx;

    /// <summary>
    /// Current maximum resident tile count based on <see cref="PowerEfficiencyService"/>.
    /// </summary>
    public int MaxTileCapacity => GetMaxTileCount();

    /// <summary>
    /// Quantizes a requested full-page pixel width into a stable zoom bucket.
    /// </summary>
    public static int ComputeZoomBucket(int fullPageWidthPx)
    {
        var clamped = Math.Clamp(fullPageWidthPx, MinFullPageWidthPx, MaxFullPageWidthPx);
        var rounded = ((clamped + (ZoomBucketStepPx / 2)) / ZoomBucketStepPx) * ZoomBucketStepPx;
        return Math.Clamp(rounded, MinFullPageWidthPx, MaxFullPageWidthPx);
    }

    /// <summary>
    /// Updates the visible viewport region, retains already-cached tiles, renders only missing
    /// intersecting 512x512 tiles via <paramref name="session"/>, uploads them to Win2D GPU bitmaps,
    /// and invalidates the surface once per completed tile.
    /// </summary>
    public Task UpdateViewport(
        IPdfDocumentSession session,
        int pageIndex,
        int fullPageWidthPx,
        PdfNormalizedRect visibleRect,
        ReadingTheme theme,
        ReadingColorPalette palette,
        int rotationSteps,
        bool hideAnnotations,
        Func<CancellationToken, Task> acquireRenderSlot,
        Action releaseRenderSlot)
    {
        return UpdateViewportInternalAsync(
            session,
            pageIndex,
            fullPageWidthPx,
            visibleRect,
            theme,
            palette,
            rotationSteps,
            hideAnnotations,
            acquireRenderSlot,
            releaseRenderSlot,
            CancellationToken.None);
    }

    /// <summary>
    /// Overload of <see cref="UpdateViewport(IPdfDocumentSession, int, int, PdfNormalizedRect, ReadingTheme, ReadingColorPalette, int, bool, Func{CancellationToken, Task}, Action)"/>
    /// supporting external cancellation.
    /// </summary>
    public Task UpdateViewport(
        IPdfDocumentSession session,
        int pageIndex,
        int fullPageWidthPx,
        PdfNormalizedRect visibleRect,
        ReadingTheme theme,
        ReadingColorPalette palette,
        int rotationSteps,
        bool hideAnnotations,
        Func<CancellationToken, Task> acquireRenderSlot,
        Action releaseRenderSlot,
        CancellationToken cancellationToken)
    {
        return UpdateViewportInternalAsync(
            session,
            pageIndex,
            fullPageWidthPx,
            visibleRect,
            theme,
            palette,
            rotationSteps,
            hideAnnotations,
            acquireRenderSlot,
            releaseRenderSlot,
            cancellationToken);
    }

    /// <summary>
    /// Immediately cancels in-flight tile renders and disposes all GPU <see cref="CanvasBitmap"/>
    /// tiles (for page eviction, suspend, or zoom-out back to the base surface).
    /// </summary>
    public void ClearTiles()
    {
        var dq = DispatcherQueue;
        if (dq is not null && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(() => ClearTilesOnUiThread(disposeCanvas: false));
            return;
        }

        ClearTilesOnUiThread(disposeCanvas: false);
    }

    private Task UpdateViewportInternalAsync(
        IPdfDocumentSession session,
        int pageIndex,
        int fullPageWidthPx,
        PdfNormalizedRect visibleRect,
        ReadingTheme theme,
        ReadingColorPalette palette,
        int rotationSteps,
        bool hideAnnotations,
        Func<CancellationToken, Task> acquireRenderSlot,
        Action releaseRenderSlot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(acquireRenderSlot);
        ArgumentNullException.ThrowIfNull(releaseRenderSlot);

        var dq = DispatcherQueue;
        if (dq is not null && !dq.HasThreadAccess)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!dq.TryEnqueue(async () =>
            {
                try
                {
                    await UpdateViewportOnUiThreadAsync(
                        session,
                        pageIndex,
                        fullPageWidthPx,
                        visibleRect,
                        theme,
                        palette,
                        rotationSteps,
                        hideAnnotations,
                        acquireRenderSlot,
                        releaseRenderSlot,
                        cancellationToken);
                    tcs.TrySetResult();
                }
                catch (OperationCanceledException oce)
                {
                    tcs.TrySetCanceled(oce.CancellationToken);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
            {
                tcs.TrySetResult();
            }

            return tcs.Task;
        }

        return UpdateViewportOnUiThreadAsync(
            session,
            pageIndex,
            fullPageWidthPx,
            visibleRect,
            theme,
            palette,
            rotationSteps,
            hideAnnotations,
            acquireRenderSlot,
            releaseRenderSlot,
            cancellationToken);
    }

    private async Task UpdateViewportOnUiThreadAsync(
        IPdfDocumentSession session,
        int pageIndex,
        int fullPageWidthPx,
        PdfNormalizedRect visibleRect,
        ReadingTheme theme,
        ReadingColorPalette palette,
        int rotationSteps,
        bool hideAnnotations,
        Func<CancellationToken, Task> acquireRenderSlot,
        Action releaseRenderSlot,
        CancellationToken cancellationToken)
    {
        if (_isUnloaded || cancellationToken.IsCancellationRequested)
            return;

        if ((uint)pageIndex >= (uint)session.PageCount)
            return;

        var maxTiles = GetMaxTileCount();
        if (maxTiles <= 0)
        {
            ClearTilesOnUiThread(disposeCanvas: false);
            return;
        }

        var visLeft = Math.Clamp(visibleRect.X, 0.0, 1.0);
        var visTop = Math.Clamp(visibleRect.Y, 0.0, 1.0);
        var visRight = Math.Clamp(visibleRect.X + visibleRect.Width, visLeft, 1.0);
        var visBottom = Math.Clamp(visibleRect.Y + visibleRect.Height, visTop, 1.0);
        var visWidth = visRight - visLeft;
        var visHeight = visBottom - visTop;
        if (visWidth <= 1e-6 || visHeight <= 1e-6)
            return;

        var clampedVisible = new PdfNormalizedRect(visLeft, visTop, visWidth, visHeight);
        var normRotation = ((rotationSteps % 4) + 4) % 4;
        var newContext = new RenderContext(session, pageIndex, theme, palette, normRotation, hideAnnotations);

        if (_currentContext is not { } existingContext || !existingContext.Equals(newContext))
        {
            CancelAllInFlightTiles();
            DisposeAllCachedTiles();
            _generation++;
            _currentContext = newContext;
        }

        var zoomBucketPx = ComputeZoomBucket(fullPageWidthPx);
        var pageInfo = session.Pages[pageIndex];
        var rotated = (normRotation & 1) == 1;
        var logicalW = Math.Max(1.0, rotated ? pageInfo.HeightPoints : pageInfo.WidthPoints);
        var logicalH = Math.Max(1.0, rotated ? pageInfo.WidthPoints : pageInfo.HeightPoints);

        var fullW = zoomBucketPx;
        var fullH = Math.Max(MinFullPageWidthPx, (int)Math.Round(fullW * (logicalH / logicalW)));

        _activeZoomBucketPx = zoomBucketPx;
        _visibleRect = clampedVisible;
        _hasVisibleRect = true;

        var canvas = EnsureCanvasAttached();
        if (canvas is null)
            return;

        if (canvas.Visibility != Visibility.Visible)
        {
            canvas.Visibility = Visibility.Visible;
        }

        var placementChanged = UpdateCanvasPlacement(invalidateIfChanged: false);

        // Compute intersecting 512x512 tiles in [visibleRect].
        var tileCols = (fullW + TileSizePx - 1) / TileSizePx;
        var tileRows = (fullH + TileSizePx - 1) / TileSizePx;

        var visPxLeft = Math.Clamp((int)Math.Floor(visLeft * fullW), 0, fullW - 1);
        var visPxTop = Math.Clamp((int)Math.Floor(visTop * fullH), 0, fullH - 1);
        var visPxRight = Math.Clamp((int)Math.Ceiling(visRight * fullW), visPxLeft + 1, fullW);
        var visPxBottom = Math.Clamp((int)Math.Ceiling(visBottom * fullH), visPxTop + 1, fullH);

        var minTileX = Math.Clamp(visPxLeft / TileSizePx, 0, tileCols - 1);
        var maxTileX = Math.Clamp((visPxRight - 1) / TileSizePx, minTileX, tileCols - 1);
        var minTileY = Math.Clamp(visPxTop / TileSizePx, 0, tileRows - 1);
        var maxTileY = Math.Clamp((visPxBottom - 1) / TileSizePx, minTileY, tileRows - 1);

        var centerPxX = (visPxLeft + visPxRight) * 0.5;
        var centerPxY = (visPxTop + visPxBottom) * 0.5;

        var visiblePlans = new List<TileRenderPlan>(
            Math.Min(64, (maxTileX - minTileX + 1) * (maxTileY - minTileY + 1)));

        for (var ty = minTileY; ty <= maxTileY; ty++)
        {
            for (var tx = minTileX; tx <= maxTileX; tx++)
            {
                visiblePlans.Add(BuildTilePlan(zoomBucketPx, fullW, fullH, tx, ty, centerPxX, centerPxY));
            }
        }

        // Prioritize tiles closest to the viewport center so what the user is reading sharpens first.
        visiblePlans.Sort(static (a, b) => a.DistanceSqToCenter.CompareTo(b.DistanceSqToCenter));

        // Bound active tiles to the LRU capacity so outer corner tiles never evict freshly drawn center tiles.
        if (visiblePlans.Count > maxTiles)
        {
            visiblePlans.RemoveRange(maxTiles, visiblePlans.Count - maxTiles);
        }

        _activeVisibleTiles.Clear();
        for (var i = 0; i < visiblePlans.Count; i++)
        {
            _activeVisibleTiles.Add(visiblePlans[i].Key);
        }

        // Cancel in-flight renders for tiles that scrolled out of view or belong to a superseded zoom bucket.
        CancelStaleInFlightTiles(_activeVisibleTiles);

        // Touch already-cached visible tiles in LRU order and collect only missing tiles.
        var missingPlans = new List<TileRenderPlan>(visiblePlans.Count);
        var awaitedTasks = new List<Task>(visiblePlans.Count);
        var hadCachedHit = false;

        for (var i = 0; i < visiblePlans.Count; i++)
        {
            var plan = visiblePlans[i];
            if (_tileCache.TryGetValue(plan.Key, out var cachedNode))
            {
                TouchLruNode(cachedNode);
                hadCachedHit = true;
                continue;
            }

            if (_inFlightTiles.TryGetValue(plan.Key, out var existingInFlight))
            {
                awaitedTasks.Add(existingInFlight.CompletionTask);
                continue;
            }

            missingPlans.Add(plan);
        }

        // If the overlay repositioned and we already have cached tiles to paint, draw them immediately.
        if (placementChanged && (_tileCache.Count > 0 || hadCachedHit))
        {
            canvas.Invalidate();
        }

        if (missingPlans.Count == 0)
        {
            if (awaitedTasks.Count > 0)
            {
                await AwaitTileTasksAsync(awaitedTasks, cancellationToken);
            }
            return;
        }

        var requestGeneration = _generation;

        // Wait for Win2D CanvasDevice if CreateResources hasn't fired yet.
        var device = await EnsureDeviceReadyAsync(requestGeneration, cancellationToken);
        if (device is null || _isUnloaded || _generation != requestGeneration || cancellationToken.IsCancellationRequested)
            return;

        // Register per-tile CTS entries before launching workers so concurrent UpdateViewport calls deduplicate.
        var queue = new Queue<(TileRenderPlan Plan, InFlightTile Entry, TaskCompletionSource Done)>(missingPlans.Count);
        for (var i = 0; i < missingPlans.Count; i++)
        {
            var plan = missingPlans[i];
            if (_tileCache.ContainsKey(plan.Key) || _inFlightTiles.ContainsKey(plan.Key))
                continue;

            var tileCts = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : new CancellationTokenSource();
            var doneTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var inFlight = new InFlightTile(tileCts, doneTcs.Task);
            _inFlightTiles[plan.Key] = inFlight;
            awaitedTasks.Add(doneTcs.Task);
            queue.Enqueue((plan, inFlight, doneTcs));
        }

        if (queue.Count == 0)
        {
            if (awaitedTasks.Count > 0)
            {
                await AwaitTileTasksAsync(awaitedTasks, cancellationToken);
            }
            return;
        }

        var workerCount = Math.Min(queue.Count, Math.Clamp(PowerEfficiencyService.ActiveMaxRenderConcurrency, 1, 2));
        var workers = new Task[workerCount];
        for (var w = 0; w < workerCount; w++)
        {
            workers[w] = RunTileWorkerAsync(
                queue,
                newContext,
                requestGeneration,
                acquireRenderSlot,
                releaseRenderSlot);
        }

        await Task.WhenAll(workers);

        if (awaitedTasks.Count > 0)
        {
            await AwaitTileTasksAsync(awaitedTasks, cancellationToken);
        }
    }

    private async Task RunTileWorkerAsync(
        Queue<(TileRenderPlan Plan, InFlightTile Entry, TaskCompletionSource Done)> queue,
        RenderContext context,
        long requestGeneration,
        Func<CancellationToken, Task> acquireRenderSlot,
        Action releaseRenderSlot)
    {
        while (queue.Count > 0)
        {
            var (plan, inFlight, doneTcs) = queue.Dequeue();
            var tileCt = inFlight.Cts.Token;

            try
            {
                if (_isUnloaded || _generation != requestGeneration || tileCt.IsCancellationRequested)
                    continue;

                RenderedPageBitmap? rendered = null;
                var slotAcquired = false;
                try
                {
                    await acquireRenderSlot(tileCt);
                    slotAcquired = true;
                    tileCt.ThrowIfCancellationRequested();

                    if (_isUnloaded || _generation != requestGeneration)
                        continue;

                    rendered = await context.Session.RenderPageRegionAsync(
                        context.PageIndex,
                        plan.Key.ZoomBucketPx,
                        plan.RequestRegion,
                        context.Theme,
                        context.RotationSteps,
                        tileCt,
                        context.Palette,
                        context.HideAnnotations);
                }
                finally
                {
                    if (slotAcquired)
                    {
                        releaseRenderSlot();
                    }
                }

                if (rendered is null)
                    continue;

                using (rendered)
                {
                    if (_isUnloaded || _generation != requestGeneration || tileCt.IsCancellationRequested)
                        continue;

                    var canvas = _canvas;
                    var device = canvas?.Device;
                    if (canvas is null || device is null || !rendered.HasPixels || rendered.PixelWidth <= 0 || rendered.PixelHeight <= 0)
                        continue;

                    CanvasBitmap? gpuTile = null;
                    try
                    {
                        gpuTile = UploadTileBitmap(device, rendered);
                    }
                    catch (Exception ex) when (device.IsDeviceLost(ex.HResult))
                    {
                        HandleDeviceLostOnUiThread(raiseDeviceLostOn: device);
                        continue;
                    }
                    finally
                    {
                        // Dispose CPU pixel buffer immediately after GPU upload completes or fails.
                        rendered.Dispose();
                    }

                    if (gpuTile is null)
                        continue;

                    if (_isUnloaded || _generation != requestGeneration || tileCt.IsCancellationRequested)
                    {
                        gpuTile.Dispose();
                        continue;
                    }

                    InsertTileAndTrimLru(new TileEntry(plan.Key, gpuTile, plan.DestNormRect));
                    canvas.Invalidate();
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on pan/zoom/evict/unload.
            }
            catch (ObjectDisposedException)
            {
                // Session or surface disposed during render.
            }
            finally
            {
                if (_inFlightTiles.TryGetValue(plan.Key, out var current) && ReferenceEquals(current, inFlight))
                {
                    _inFlightTiles.Remove(plan.Key);
                }

                inFlight.Cts.Dispose();
                doneTcs.TrySetResult();
            }
        }
    }

    private static TileRenderPlan BuildTilePlan(
        int zoomBucketPx,
        int fullW,
        int fullH,
        int tileX,
        int tileY,
        double centerPxX,
        double centerPxY)
    {
        var tilePxLeft = tileX * TileSizePx;
        var tilePxTop = tileY * TileSizePx;
        var tilePxRight = Math.Min(fullW, tilePxLeft + TileSizePx);
        var tilePxBottom = Math.Min(fullH, tilePxTop + TileSizePx);

        // Mirror PdfiumDocumentSession.RenderPageRegion's Floor/Ceiling pixel snapping so tiles
        // meet at exact integer pixel boundaries with zero seams or 1-px drift.
        var rx = tilePxLeft == 0 ? 0.0 : Math.Clamp((tilePxLeft + 0.001) / fullW, 0.0, 0.999);
        var ry = tilePxTop == 0 ? 0.0 : Math.Clamp((tilePxTop + 0.001) / fullH, 0.0, 0.999);

        var actualClipX = Math.Clamp((int)Math.Floor(rx * fullW), 0, Math.Max(0, fullW - 1));
        var actualClipY = Math.Clamp((int)Math.Floor(ry * fullH), 0, Math.Max(0, fullH - 1));

        var targetClipW = Math.Clamp(tilePxRight - actualClipX, 1, fullW - actualClipX);
        var targetClipH = Math.Clamp(tilePxBottom - actualClipY, 1, fullH - actualClipY);

        var rw = Math.Clamp((targetClipW - 0.001) / fullW, 0.001, 1.0 - rx);
        var rh = Math.Clamp((targetClipH - 0.001) / fullH, 0.001, 1.0 - ry);

        var actualClipW = Math.Clamp((int)Math.Ceiling(rw * fullW), 1, fullW - actualClipX);
        var actualClipH = Math.Clamp((int)Math.Ceiling(rh * fullH), 1, fullH - actualClipY);

        var tileCenterX = actualClipX + (actualClipW * 0.5);
        var tileCenterY = actualClipY + (actualClipH * 0.5);
        var dx = tileCenterX - centerPxX;
        var dy = tileCenterY - centerPxY;

        var requestRegion = new PdfNormalizedRect(rx, ry, rw, rh);
        var destNormRect = new PdfNormalizedRect(
            actualClipX / (double)fullW,
            actualClipY / (double)fullH,
            actualClipW / (double)fullW,
            actualClipH / (double)fullH);

        return new TileRenderPlan(
            new TileKey(zoomBucketPx, tileX, tileY),
            requestRegion,
            destNormRect,
            (dx * dx) + (dy * dy));
    }

    private static CanvasBitmap UploadTileBitmap(CanvasDevice device, RenderedPageBitmap rendered)
    {
        var segment = rendered.GetBufferSegment();
        var array = segment.Array ?? throw new ObjectDisposedException(nameof(RenderedPageBitmap));
        var expectedBytes = checked(rendered.PixelWidth * rendered.PixelHeight * 4);
        var byteCount = Math.Min(segment.Count, expectedBytes);

        if (segment.Offset == 0 && array.Length == byteCount)
        {
            return CanvasBitmap.CreateFromBytes(
                device,
                array,
                rendered.PixelWidth,
                rendered.PixelHeight,
                DirectXPixelFormat.B8G8R8A8UIntNormalized);
        }

        // Pooled ArrayPool<byte> buffers for partial edge tiles may be larger than byteCount;
        // wrap the exact slice as a zero-copy IBuffer.
        var buffer = array.AsBuffer(segment.Offset, byteCount);
        return CanvasBitmap.CreateFromBytes(
            device,
            buffer,
            rendered.PixelWidth,
            rendered.PixelHeight,
            DirectXPixelFormat.B8G8R8A8UIntNormalized);
    }

    private CanvasControl? EnsureCanvasAttached()
    {
        if (_isUnloaded)
            return null;

        if (_canvas is not null)
            return _canvas;

        var canvas = new CanvasControl
        {
            IsHitTestVisible = false,
            ClearColor = Colors.Transparent,
            HorizontalAlignment = _mapSurfaceToVisibleRect ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
            VerticalAlignment = _mapSurfaceToVisibleRect ? VerticalAlignment.Stretch : VerticalAlignment.Top,
            RenderTransform = _mapSurfaceToVisibleRect ? null : _canvasTransform
        };

        canvas.CreateResources += OnCanvasCreateResources;
        canvas.Draw += OnCanvasDraw;

        _canvas = canvas;
        _deviceReadyTcs = new TaskCompletionSource<CanvasDevice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Children.Add(canvas);

        if (canvas.Device is { } existingDevice)
        {
            AttachDeviceLostHandler(existingDevice);
            _deviceReadyTcs.TrySetResult(existingDevice);
        }

        return canvas;
    }

    private async Task<CanvasDevice?> EnsureDeviceReadyAsync(long requestGeneration, CancellationToken cancellationToken)
    {
        if (_canvas?.Device is { } immediateDevice)
        {
            AttachDeviceLostHandler(immediateDevice);
            return immediateDevice;
        }

        var tcs = _deviceReadyTcs;
        if (tcs is null)
            return null;

        if (cancellationToken.CanBeCanceled)
        {
            var cancelTcs = new TaskCompletionSource<CanvasDevice?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancelReg = cancellationToken.Register(() => cancelTcs.TrySetResult(null));
            var completed = await Task.WhenAny(tcs.Task, cancelTcs.Task);
            if (!ReferenceEquals(completed, tcs.Task) || _isUnloaded || _generation != requestGeneration)
                return null;
        }

        var device = await tcs.Task;
        if (_isUnloaded || _generation != requestGeneration)
            return null;

        return _canvas?.Device ?? device;
    }

    private bool UpdateCanvasPlacement(bool invalidateIfChanged)
    {
        var canvas = _canvas;
        if (canvas is null)
            return false;

        var hostW = ActualWidth;
        var hostH = ActualHeight;
        if (hostW <= 0.5 || hostH <= 0.5 || !_hasVisibleRect)
            return false;

        if (_mapSurfaceToVisibleRect)
        {
            var changed = canvas.HorizontalAlignment != HorizontalAlignment.Stretch ||
                          canvas.VerticalAlignment != VerticalAlignment.Stretch ||
                          !double.IsNaN(canvas.Width) ||
                          !double.IsNaN(canvas.Height) ||
                          canvas.RenderTransform is not null;

            canvas.HorizontalAlignment = HorizontalAlignment.Stretch;
            canvas.VerticalAlignment = VerticalAlignment.Stretch;
            canvas.Width = double.NaN;
            canvas.Height = double.NaN;
            canvas.RenderTransform = null;

            var visW = Math.Max(1e-6, _visibleRect.Width);
            var visH = Math.Max(1e-6, _visibleRect.Height);
            var newPageW = hostW / visW;
            var newPageH = hostH / visH;
            var newOriginX = _visibleRect.X * newPageW;
            var newOriginY = _visibleRect.Y * newPageH;

            if (Math.Abs(newPageW - _pageDipWidth) > 0.25 ||
                Math.Abs(newPageH - _pageDipHeight) > 0.25 ||
                Math.Abs(newOriginX - _canvasOriginDipX) > 0.25 ||
                Math.Abs(newOriginY - _canvasOriginDipY) > 0.25 ||
                Math.Abs(hostW - _canvasDipWidth) > 0.25 ||
                Math.Abs(hostH - _canvasDipHeight) > 0.25)
            {
                changed = true;
            }

            _pageDipWidth = newPageW;
            _pageDipHeight = newPageH;
            _canvasOriginDipX = newOriginX;
            _canvasOriginDipY = newOriginY;
            _canvasDipWidth = hostW;
            _canvasDipHeight = hostH;

            if (changed && invalidateIfChanged && _tileCache.Count > 0)
            {
                canvas.Invalidate();
            }

            return changed;
        }

        // Default page-bounds mode: position and size the inner CanvasControl strictly to the
        // visible viewport slice so GPU backbuffer memory stays bounded even at 500% zoom.
        if (canvas.HorizontalAlignment != HorizontalAlignment.Left)
            canvas.HorizontalAlignment = HorizontalAlignment.Left;
        if (canvas.VerticalAlignment != VerticalAlignment.Top)
            canvas.VerticalAlignment = VerticalAlignment.Top;
        if (!ReferenceEquals(canvas.RenderTransform, _canvasTransform))
            canvas.RenderTransform = _canvasTransform;

        var rawLeft = Math.Floor(_visibleRect.X * hostW);
        var rawTop = Math.Floor(_visibleRect.Y * hostH);
        var rawRight = Math.Ceiling((_visibleRect.X + _visibleRect.Width) * hostW);
        var rawBottom = Math.Ceiling((_visibleRect.Y + _visibleRect.Height) * hostH);

        var desiredW = Math.Clamp(rawRight - rawLeft, 1.0, hostW);
        var desiredH = Math.Clamp(rawBottom - rawTop, 1.0, hostH);

        var maxW = Math.Min(hostW, MaxCanvasDipExtent);
        var maxH = Math.Min(hostH, MaxCanvasDipExtent);

        var targetW = ComputeStableCanvasExtent(desiredW, _canvasDipWidth, maxW);
        var targetH = ComputeStableCanvasExtent(desiredH, _canvasDipHeight, maxH);

        var originX = Math.Clamp(rawLeft, 0.0, Math.Max(0.0, hostW - targetW));
        var originY = Math.Clamp(rawTop, 0.0, Math.Max(0.0, hostH - targetH));

        // Win2D CanvasControl sizes its GPU backbuffer from (Width, Height) * DisplayScale and
        // ignores ScrollViewer.ZoomFactor. Scale the backing CanvasControl up by the effective zoom
        // and apply an inverse ScaleTransform so tiles render at crisp 1:1 physical screen pixels.
        var displayScale = DisplayScaleHelper.GetScaleForElement(this);
        var rawRenderScale = (_activeZoomBucketPx > 0 && hostW > 0.5)
            ? (_activeZoomBucketPx / (hostW * displayScale))
            : 1.0;
        var maxScaleForExtent = MaxCanvasDipExtent / Math.Max(1.0, Math.Max(targetW, targetH));
        var renderScale = Math.Clamp(rawRenderScale, 1.0, Math.Max(1.0, Math.Min(8.0, maxScaleForExtent)));
        // Quantize slightly to avoid reallocating the DXGI backbuffer during tiny zoom jitter.
        renderScale = Math.Round(renderScale * 20.0) / 20.0;

        var backbufferDipW = Math.Clamp(Math.Ceiling(targetW * renderScale), 1.0, MaxCanvasDipExtent);
        var backbufferDipH = Math.Clamp(Math.Ceiling(targetH * renderScale), 1.0, MaxCanvasDipExtent);

        var sizeChanged = double.IsNaN(canvas.Width) ||
                          double.IsNaN(canvas.Height) ||
                          Math.Abs(canvas.Width - backbufferDipW) >= 1.0 ||
                          Math.Abs(canvas.Height - backbufferDipH) >= 1.0;

        var originChanged = Math.Abs(originX - _canvasOriginDipX) >= 0.5 ||
                            Math.Abs(originY - _canvasOriginDipY) >= 0.5 ||
                            Math.Abs(hostW - _pageDipWidth) >= 0.5 ||
                            Math.Abs(hostH - _pageDipHeight) >= 0.5 ||
                            Math.Abs(renderScale - _canvasRenderScale) >= 0.01;

        if (sizeChanged)
        {
            canvas.Width = backbufferDipW;
            canvas.Height = backbufferDipH;
        }

        // Canvas gives children their desired Width/Height without clipping to parent Width/Height.
        Canvas.SetLeft(canvas, 0);
        Canvas.SetTop(canvas, 0);
        _canvasScale.ScaleX = 1.0 / renderScale;
        _canvasScale.ScaleY = 1.0 / renderScale;
        _canvasTranslate.X = originX;
        _canvasTranslate.Y = originY;

        _pageDipWidth = hostW;
        _pageDipHeight = hostH;
        _canvasOriginDipX = originX;
        _canvasOriginDipY = originY;
        _canvasDipWidth = targetW;
        _canvasDipHeight = targetH;
        _canvasRenderScale = renderScale;

        var anyChanged = sizeChanged || originChanged;
        if (anyChanged && invalidateIfChanged && _tileCache.Count > 0)
        {
            canvas.Invalidate();
        }

        return anyChanged;
    }

    private static double ComputeStableCanvasExtent(double desiredDip, double currentDip, double maxDip)
    {
        if (maxDip <= 1.0)
            return 1.0;

        var clampedDesired = Math.Clamp(desiredDip, 1.0, maxDip);
        var quantized = Math.Min(maxDip, Math.Ceiling(clampedDesired / CanvasSizeQuantizeDip) * CanvasSizeQuantizeDip);

        // Keep the existing backing surface dimensions during panning unless we need to grow
        // or the surface is substantially oversized, avoiding DXGI surface reallocations.
        if (currentDip >= clampedDesired &&
            currentDip <= maxDip &&
            (currentDip - quantized) <= CanvasShrinkHysteresisDip)
        {
            return currentDip;
        }

        return Math.Max(1.0, quantized);
    }

    private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        if (_isUnloaded)
            return;

        if (args.Reason == CanvasCreateResourcesReason.NewDevice)
        {
            var alreadyNotified = _deviceLostPendingRecovery;
            _deviceLostPendingRecovery = false;
            CancelAllInFlightTiles();
            DisposeAllCachedTiles();
            _generation++;
            if (!alreadyNotified)
            {
                DeviceLost?.Invoke(this, EventArgs.Empty);
            }
        }
        else
        {
            _deviceLostPendingRecovery = false;
        }

        if (sender.Device is { } device)
        {
            AttachDeviceLostHandler(device);
            _deviceReadyTcs?.TrySetResult(device);
        }
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_isUnloaded || _tileCache.Count == 0 || _pageDipWidth <= 0.5 || _pageDipHeight <= 0.5)
            return;

        var surfW = _canvasDipWidth > 0.5 ? _canvasDipWidth : sender.ActualWidth;
        var surfH = _canvasDipHeight > 0.5 ? _canvasDipHeight : sender.ActualHeight;
        if (surfW <= 0.5 || surfH <= 0.5)
            return;

        var surfNormLeft = _canvasOriginDipX / _pageDipWidth;
        var surfNormTop = _canvasOriginDipY / _pageDipHeight;
        var surfNormRight = (_canvasOriginDipX + surfW) / _pageDipWidth;
        var surfNormBottom = (_canvasOriginDipY + surfH) / _pageDipHeight;

        var ds = args.DrawingSession;

        // Disable edge anti-aliasing for axis-aligned opaque tiles so adjacent tile boundaries
        // never exhibit translucent hairline seams at fractional DPI scales (125%, 150%, 175%).
        ds.Antialiasing = CanvasAntialiasing.Aliased;
        if (!_mapSurfaceToVisibleRect && Math.Abs(_canvasRenderScale - 1.0) > 0.001)
        {
            ds.Transform = Matrix3x2.CreateScale((float)_canvasRenderScale);
        }

        var hasFallbackBuckets = false;
        for (var node = _lruList.First; node is not null; node = node.Next)
        {
            var entry = node.Value;
            if (entry.Key.ZoomBucketPx != _activeZoomBucketPx)
            {
                hasFallbackBuckets = true;
                DrawTileIfIntersecting(ds, entry, surfNormLeft, surfNormTop, surfNormRight, surfNormBottom);
            }
        }

        // Draw crisp tiles for the active zoom bucket on top.
        for (var node = _lruList.First; node is not null; node = node.Next)
        {
            var entry = node.Value;
            if (!hasFallbackBuckets || entry.Key.ZoomBucketPx == _activeZoomBucketPx)
            {
                DrawTileIfIntersecting(ds, entry, surfNormLeft, surfNormTop, surfNormRight, surfNormBottom);
            }
        }
    }

    private void DrawTileIfIntersecting(
        CanvasDrawingSession ds,
        TileEntry entry,
        double surfNormLeft,
        double surfNormTop,
        double surfNormRight,
        double surfNormBottom)
    {
        var r = entry.DestNormRect;
        if (r.X + r.Width <= surfNormLeft ||
            r.X >= surfNormRight ||
            r.Y + r.Height <= surfNormTop ||
            r.Y >= surfNormBottom)
        {
            return;
        }

        var destRect = new Rect(
            (r.X * _pageDipWidth) - _canvasOriginDipX,
            (r.Y * _pageDipHeight) - _canvasOriginDipY,
            r.Width * _pageDipWidth,
            r.Height * _pageDipHeight);

        ds.DrawImage(
            entry.Bitmap,
            destRect,
            entry.Bitmap.Bounds,
            1.0f,
            CanvasImageInterpolation.Linear);
    }

    private void InsertTileAndTrimLru(TileEntry entry)
    {
        if (_tileCache.TryGetValue(entry.Key, out var existingNode))
        {
            _lruList.Remove(existingNode);
            _tileCache.Remove(entry.Key);
            existingNode.Value.Bitmap.Dispose();
        }

        var newNode = _lruList.AddFirst(entry);
        _tileCache[entry.Key] = newNode;

        TrimLruToBudget(GetMaxTileCount());
    }

    private void TouchLruNode(LinkedListNode<TileEntry> node)
    {
        if (!ReferenceEquals(_lruList.First, node))
        {
            _lruList.Remove(node);
            _lruList.AddFirst(node);
        }
    }

    private bool TrimLruToBudget(int maxTiles)
    {
        var evictedAny = false;
        if (maxTiles <= 0)
        {
            if (_tileCache.Count > 0)
            {
                DisposeAllCachedTiles();
                return true;
            }
            return false;
        }

        // First evict least-recently-used non-visible / old-zoom-bucket tiles.
        var cursor = _lruList.Last;
        while (_tileCache.Count > maxTiles && cursor is not null)
        {
            var prev = cursor.Previous;
            var key = cursor.Value.Key;
            if (key.ZoomBucketPx != _activeZoomBucketPx || !_activeVisibleTiles.Contains(key))
            {
                EvictNode(cursor);
                evictedAny = true;
            }
            cursor = prev;
        }

        // Fallback: strict LRU eviction if budget shrank below active tile count.
        while (_tileCache.Count > maxTiles && _lruList.Last is { } tail)
        {
            EvictNode(tail);
            evictedAny = true;
        }

        return evictedAny;
    }

    private void EvictNode(LinkedListNode<TileEntry> node)
    {
        _lruList.Remove(node);
        _tileCache.Remove(node.Value.Key);
        node.Value.Bitmap.Dispose();
    }

    private void DisposeAllCachedTiles()
    {
        for (var node = _lruList.First; node is not null; node = node.Next)
        {
            node.Value.Bitmap.Dispose();
        }

        _lruList.Clear();
        _tileCache.Clear();
    }

    private void CancelStaleInFlightTiles(HashSet<TileKey> keepKeys)
    {
        if (_inFlightTiles.Count == 0)
            return;

        List<TileKey>? toCancel = null;
        foreach (var kvp in _inFlightTiles)
        {
            if (!keepKeys.Contains(kvp.Key))
            {
                toCancel ??= new List<TileKey>();
                toCancel.Add(kvp.Key);
            }
        }

        if (toCancel is null)
            return;

        for (var i = 0; i < toCancel.Count; i++)
        {
            var key = toCancel[i];
            if (_inFlightTiles.Remove(key, out var entry))
            {
                try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void CancelAllInFlightTiles()
    {
        if (_inFlightTiles.Count == 0)
            return;

        var snapshot = new List<InFlightTile>(_inFlightTiles.Values);
        _inFlightTiles.Clear();

        for (var i = 0; i < snapshot.Count; i++)
        {
            try { snapshot[i].Cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void ClearTilesOnUiThread(bool disposeCanvas)
    {
        _generation++;
        CancelAllInFlightTiles();
        DisposeAllCachedTiles();
        _activeVisibleTiles.Clear();
        _currentContext = null;
        _hasVisibleRect = false;
        _activeZoomBucketPx = 0;

        if (disposeCanvas)
        {
            DetachAndDisposeCanvas();
            return;
        }

        if (_canvas is not null)
        {
            _canvas.Visibility = Visibility.Collapsed;
            _canvas.Invalidate();
        }
    }

    private void AttachDeviceLostHandler(CanvasDevice device)
    {
        if (ReferenceEquals(_subscribedDevice, device))
            return;

        DetachDeviceLostHandler();
        _subscribedDevice = device;
        device.DeviceLost += OnCanvasDeviceLost;
    }

    private void DetachDeviceLostHandler()
    {
        var oldDevice = _subscribedDevice;
        _subscribedDevice = null;
        if (oldDevice is not null)
        {
            try { oldDevice.DeviceLost -= OnCanvasDeviceLost; } catch { }
        }
    }

    private void OnCanvasDeviceLost(CanvasDevice sender, object args)
    {
        var dq = DispatcherQueue;
        if (dq is not null && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(() => HandleDeviceLostOnUiThread(raiseDeviceLostOn: null));
            return;
        }

        HandleDeviceLostOnUiThread(raiseDeviceLostOn: null);
    }

    private void HandleDeviceLostOnUiThread(CanvasDevice? raiseDeviceLostOn)
    {
        var shouldNotify = !_deviceLostPendingRecovery;
        _deviceLostPendingRecovery = true;

        _generation++;
        CancelAllInFlightTiles();
        DisposeAllCachedTiles();
        DetachDeviceLostHandler();

        if (_canvas is not null)
        {
            _deviceReadyTcs = new TaskCompletionSource<CanvasDevice?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _canvas.Invalidate();
        }

        if (raiseDeviceLostOn is not null)
        {
            try { raiseDeviceLostOn.RaiseDeviceLost(); } catch { }
        }

        if (shouldNotify)
        {
            DeviceLost?.Invoke(this, EventArgs.Empty);
        }
    }

    private void DetachAndDisposeCanvas()
    {
        DetachDeviceLostHandler();
        _deviceLostPendingRecovery = false;

        _deviceReadyTcs?.TrySetResult(null);
        _deviceReadyTcs = null;

        var canvas = _canvas;
        _canvas = null;
        _canvasDipWidth = 0;
        _canvasDipHeight = 0;
        _canvasOriginDipX = 0;
        _canvasOriginDipY = 0;

        if (canvas is not null)
        {
            canvas.Draw -= OnCanvasDraw;
            canvas.CreateResources -= OnCanvasCreateResources;
            canvas.RemoveFromVisualTree();
            Children.Remove(canvas);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = false;
        if (!_powerEventsSubscribed)
        {
            PowerEfficiencyService.ModeChanged += OnPowerModeChanged;
            _powerEventsSubscribed = true;
        }

        UpdateCanvasPlacement(invalidateIfChanged: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        if (_powerEventsSubscribed)
        {
            PowerEfficiencyService.ModeChanged -= OnPowerModeChanged;
            _powerEventsSubscribed = false;
        }

        ClearTilesOnUiThread(disposeCanvas: true);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isUnloaded)
            return;

        UpdateCanvasPlacement(invalidateIfChanged: true);
    }

    private void OnPowerModeChanged(AppPowerMode newMode, string reason)
    {
        var dq = DispatcherQueue;
        if (dq is null)
            return;

        dq.TryEnqueue(() =>
        {
            if (_isUnloaded)
                return;

            if (newMode == AppPowerMode.Suspended)
            {
                ClearTilesOnUiThread(disposeCanvas: false);
                return;
            }

            if (TrimLruToBudget(GetMaxTileCount()) && _canvas is not null)
            {
                _canvas.Invalidate();
            }
        });
    }

    private static int GetMaxTileCount()
    {
        if (PowerEfficiencyService.CurrentMode == AppPowerMode.Suspended)
            return 0;

        if (PowerEfficiencyService.DetectedTier == HardwareTier.Low ||
            PowerEfficiencyService.CurrentMode == AppPowerMode.Efficiency)
        {
            return LowOrEfficiencyMaxTiles;
        }

        return StandardOrHighMaxTiles;
    }

    private static async Task AwaitTileTasksAsync(List<Task> tasks, CancellationToken cancellationToken)
    {
        if (tasks.Count == 0)
            return;

        var allTask = Task.WhenAll(tasks);
        if (!cancellationToken.CanBeCanceled)
        {
            await allTask;
            return;
        }

        var cancelTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = cancellationToken.Register(() => cancelTcs.TrySetResult());
        await Task.WhenAny(allTask, cancelTcs.Task);
    }
}
