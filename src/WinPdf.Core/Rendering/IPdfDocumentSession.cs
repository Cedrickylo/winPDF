using WinPdf.Core.Models;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Common contract for in-process (<see cref="PdfiumDocumentSession"/>) and out-of-process
/// (<see cref="RemotePdfDocumentSession"/>) PDF document sessions.
/// </summary>
public interface IPdfDocumentSession : IDisposable
{
    PdfDocumentInfo Info { get; }
    IReadOnlyList<PdfPageInfo> Pages { get; }
    int PageCount { get; }
    bool IsPasswordProtected { get; }
    PdfDocumentPermissions Permissions { get; }
    bool HoldsFileHandle { get; }
    bool IsIsolated { get; }
    int? WorkerProcessId { get; }

    /// <summary>
    /// Raised when an isolated worker process terminates unexpectedly or its IPC pipe breaks.
    /// Never raised during normal disposal.
    /// </summary>
    event Action<string>? Crashed;

    /// <summary>
    /// Lowers or restores CPU/power priority for the backing worker process. No-op for in-process sessions.
    /// </summary>
    void SetBackgroundPriority(bool background);

    /// <summary>
    /// Hints the backing worker process to trim unused working-set memory when idle. No-op for in-process sessions.
    /// </summary>
    void TrimWorkingSet();

    Task<RenderedPageBitmap> RenderPageAsync(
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
        bool grayscale = false);

    RenderedPageBitmap RenderPage(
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
        bool grayscale = false);

    /// <summary>
    /// Renders only a normalized sub-rectangle of a page at the given virtual full-page width,
    /// keeping bitmap memory bounded to the visible viewport even at 300–500% zoom.
    /// </summary>
    Task<RenderedPageBitmap> RenderPageRegionAsync(
        int pageIndex,
        int fullPageWidthPx,
        PdfNormalizedRect region,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool hideAnnotations = false,
        int maxRegionWidthPx = 2560,
        double maxRegionMegapixels = 6.0);

    PdfTextSelectionResult GetTextSelection(
        int pageIndex,
        double normX1,
        double normY1,
        double normX2,
        double normY2,
        bool preserveLineBreaks = false,
        bool expandToWord = false);

    (PdfNormalizedRect Bounds, string Text, double EstimatedFontSize)? GetTextLineAtPoint(
        int pageIndex,
        double normX,
        double normY);

    PdfLinkHit? GetLinkAtPoint(int pageIndex, double normX, double normY);

    Task<IReadOnlyList<PdfBookmarkNode>> GetBookmarksAsync(CancellationToken ct = default);

    Task<IReadOnlyList<PdfAnnotationSummary>> GetAnnotationsAsync(CancellationToken ct = default);

    Task<string> ExtractPageTextAsync(int pageIndex, CancellationToken ct = default);

    Task<IReadOnlyList<SearchMatch>> SearchAsync(
        string query,
        bool matchCase = false,
        bool matchWholeWord = false,
        CancellationToken ct = default);
}
