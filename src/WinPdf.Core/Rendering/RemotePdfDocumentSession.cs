using WinPdf.Core.Models;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Out-of-process PDF document session backed by either a dedicated or shared <c>WinPdf.Worker.exe</c> process.
/// Communicates via a current-user-only named pipe and transfers rendered bitmaps through shared memory.
/// </summary>
public sealed class RemotePdfDocumentSession : IPdfDocumentSession
{
    private readonly SharedPdfWorkerHost.WorkerChannel _channel;
    private readonly int _documentId;
    private readonly bool _ownsChannel;
    private int _crashFired;
    private bool _disposed;

    internal RemotePdfDocumentSession(
        SharedPdfWorkerHost.WorkerChannel channel,
        WorkerOpenResult openResult,
        bool ownsChannel)
    {
        _channel = channel;
        _documentId = openResult.DocumentId;
        _ownsChannel = ownsChannel;
        Info = openResult.Info;
        Pages = openResult.Pages;
        IsPasswordProtected = openResult.IsPasswordProtected;
        Permissions = new PdfDocumentPermissions(openResult.RawPermissions);
        HoldsFileHandle = openResult.HoldsFileHandle;
    }

    public PdfDocumentInfo Info { get; }
    public IReadOnlyList<PdfPageInfo> Pages { get; }
    public int PageCount => Pages.Count;
    public bool IsPasswordProtected { get; }
    public PdfDocumentPermissions Permissions { get; }
    public bool HoldsFileHandle { get; }
    public bool IsIsolated => true;
    public int? WorkerProcessId => _channel.WorkerProcessId;

    public event Action<string>? Crashed;

    public static string? ResolveWorkerExecutablePath()
    {
        var candidate = Path.Combine(AppContext.BaseDirectory, "WinPdf.Worker.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    public static async Task<RemotePdfDocumentSession> OpenAsync(
        string filePath,
        string? password = null,
        string? workerExePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException("PDF file not found.", filePath);

        var channel = await SharedPdfWorkerHost.WorkerChannel.StartAsync(workerExePath, onReset: null, ct).ConfigureAwait(false);
        try
        {
            var openResult = await channel.OpenDocumentAsync(filePath, password, ct).ConfigureAwait(false);
            var session = new RemotePdfDocumentSession(channel, openResult, ownsChannel: true);
            channel.RegisterLease(session);
            return session;
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    public void SetBackgroundPriority(bool background)
    {
        if (_disposed || !_ownsChannel) return;
        _channel.SetBackgroundPriority(background);
    }

    public void TrimWorkingSet()
    {
        if (_disposed) return;
        _channel.TrimWorkingSet();
    }

    public async Task<RenderedPageBitmap> RenderPageAsync(
        int pageIndex,
        int targetWidthPx,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool cropMargins = false,
        bool hideAnnotations = false,
        bool computeLuminanceGrid = true,
        int maxWidthPx = 3200,
        double maxMegapixels = 12.0,
        bool grayscale = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var req = new WorkerRequest
        {
            Command = PdfWorkerCommand.Render,
            DocumentId = _documentId,
            PageIndex = pageIndex,
            TargetWidthPx = targetWidthPx,
            Theme = theme,
            RotationSteps = rotationSteps,
            CustomPalette = customPalette,
            CropMargins = cropMargins,
            HideAnnotations = hideAnnotations,
            Grayscale = grayscale,
            ComputeLuminanceGrid = computeLuminanceGrid,
            MaxWidthPx = maxWidthPx,
            MaxMegapixels = maxMegapixels
        };

        var (rr, buffer, isPooled) = await _channel.SendRenderAndCopyAsync(req, ct).ConfigureAwait(false);

        PageLuminanceGrid? grid = null;
        if (rr.LuminanceCells is { Length: PageLuminanceGrid.GridSize * PageLuminanceGrid.GridSize })
            grid = new PageLuminanceGrid(rr.LuminanceCells);

        return new RenderedPageBitmap(
            pageIndex,
            rr.PixelWidth,
            rr.PixelHeight,
            rr.Theme,
            rr.CustomPalette,
            rr.RotationSteps,
            rr.CropMargins,
            buffer,
            rr.ByteLength,
            rr.HideAnnotations,
            grid,
            isPooled);
    }

    public RenderedPageBitmap RenderPage(
        int pageIndex,
        int targetWidthPx,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool cropMargins = false,
        bool hideAnnotations = false,
        bool computeLuminanceGrid = true,
        int maxWidthPx = 3200,
        double maxMegapixels = 12.0,
        bool grayscale = false)
    {
        return RenderPageAsync(pageIndex, targetWidthPx, theme, rotationSteps, ct, customPalette, cropMargins, hideAnnotations, computeLuminanceGrid, maxWidthPx, maxMegapixels, grayscale)
            .GetAwaiter().GetResult();
    }

    public async Task<RenderedPageBitmap> RenderPageRegionAsync(
        int pageIndex,
        int fullPageWidthPx,
        PdfNormalizedRect region,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool hideAnnotations = false,
        int maxRegionWidthPx = 2560,
        double maxRegionMegapixels = 6.0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var req = new WorkerRequest
        {
            Command = PdfWorkerCommand.RenderRegion,
            DocumentId = _documentId,
            PageIndex = pageIndex,
            TargetWidthPx = fullPageWidthPx,
            Theme = theme,
            RotationSteps = rotationSteps,
            CustomPalette = customPalette,
            HideAnnotations = hideAnnotations,
            ComputeLuminanceGrid = false,
            MaxWidthPx = maxRegionWidthPx,
            MaxMegapixels = maxRegionMegapixels,
            ClipX = region.X,
            ClipY = region.Y,
            ClipW = region.Width,
            ClipH = region.Height
        };

        var (rr, buffer, isPooled) = await _channel.SendRenderAndCopyAsync(req, ct).ConfigureAwait(false);

        return new RenderedPageBitmap(
            pageIndex,
            rr.PixelWidth,
            rr.PixelHeight,
            rr.Theme,
            rr.CustomPalette,
            rr.RotationSteps,
            cropMargins: false,
            buffer,
            rr.ByteLength,
            rr.HideAnnotations,
            luminanceGrid: null,
            isPooled: isPooled);
    }

    public PdfTextSelectionResult GetTextSelection(int pageIndex, double normX1, double normY1, double normX2, double normY2, bool preserveLineBreaks = false, bool expandToWord = false)
    {
        if (_disposed || (uint)pageIndex >= (uint)Pages.Count)
            return new PdfTextSelectionResult([], string.Empty);

        try
        {
            var resp = _channel.SendSync(new WorkerRequest
            {
                Command = PdfWorkerCommand.TextSelection,
                DocumentId = _documentId,
                PageIndex = pageIndex,
                NormX1 = normX1,
                NormY1 = normY1,
                NormX2 = normX2,
                NormY2 = normY2,
                PreserveLineBreaks = preserveLineBreaks,
                ExpandToWord = expandToWord
            });
            return resp.TextSelectionResult ?? new PdfTextSelectionResult([], string.Empty);
        }
        catch
        {
            return new PdfTextSelectionResult([], string.Empty);
        }
    }

    public (PdfNormalizedRect Bounds, string Text, double EstimatedFontSize)? GetTextLineAtPoint(int pageIndex, double normX, double normY)
    {
        if (_disposed || (uint)pageIndex >= (uint)Pages.Count)
            return null;

        try
        {
            var resp = _channel.SendSync(new WorkerRequest
            {
                Command = PdfWorkerCommand.TextLineAtPoint,
                DocumentId = _documentId,
                PageIndex = pageIndex,
                NormX1 = normX,
                NormY1 = normY
            });
            var r = resp.TextLineResult;
            return r is null ? null : (r.Bounds, r.Text, r.EstimatedFontSize);
        }
        catch
        {
            return null;
        }
    }

    public PdfLinkHit? GetLinkAtPoint(int pageIndex, double normX, double normY)
    {
        if (_disposed || (uint)pageIndex >= (uint)Pages.Count)
            return null;

        try
        {
            var resp = _channel.SendSync(new WorkerRequest
            {
                Command = PdfWorkerCommand.LinkAtPoint,
                DocumentId = _documentId,
                PageIndex = pageIndex,
                NormX1 = normX,
                NormY1 = normY
            });
            return resp.LinkHitResult;
        }
        catch
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<PdfBookmarkNode>> GetBookmarksAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var resp = await _channel.SendAsync(new WorkerRequest
        {
            Command = PdfWorkerCommand.Bookmarks,
            DocumentId = _documentId
        }, ct).ConfigureAwait(false);
        return resp.BookmarksResult ?? [];
    }

    public async Task<IReadOnlyList<PdfAnnotationSummary>> GetAnnotationsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var resp = await _channel.SendAsync(new WorkerRequest
        {
            Command = PdfWorkerCommand.Annotations,
            DocumentId = _documentId
        }, ct).ConfigureAwait(false);
        return resp.AnnotationsResult ?? [];
    }

    public async Task<string> ExtractPageTextAsync(int pageIndex, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var resp = await _channel.SendAsync(new WorkerRequest
        {
            Command = PdfWorkerCommand.ExtractPageText,
            DocumentId = _documentId,
            PageIndex = pageIndex
        }, ct).ConfigureAwait(false);
        return resp.PageTextResult ?? string.Empty;
    }

    public async Task<IReadOnlyList<SearchMatch>> SearchAsync(string query, bool matchCase = false, bool matchWholeWord = false, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var resp = await _channel.SendAsync(new WorkerRequest
        {
            Command = PdfWorkerCommand.Search,
            DocumentId = _documentId,
            Query = query,
            MatchCase = matchCase,
            MatchWholeWord = matchWholeWord
        }, ct).ConfigureAwait(false);
        return resp.SearchResult ?? [];
    }

    internal void NotifyHostCrashed(string reason)
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _crashFired, 1) == 0)
            Crashed?.Invoke(reason);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_ownsChannel)
            _channel.Dispose();
        else
            _channel.CloseDocument(this, _documentId);
    }
}
