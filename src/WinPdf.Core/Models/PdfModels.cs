namespace WinPdf.Core.Models;

public enum ReadingTheme
{
    Light = 0,
    Dark = 1,
    Sepia = 2,
    Custom = 3
}

public enum PageLayoutMode
{
    Single = 0,
    Double = 1,
    Cover = 2,
    Reflow = 3
}

public readonly record struct ReadingColorPalette(uint BackgroundArgb, uint ForegroundArgb)
{
    public static ReadingColorPalette DefaultCustom => new(0xFF1B2632, 0xFFE3ECF5);
}

public sealed record PdfDocumentInfo(
    string FilePath,
    string FileName,
    string? Title,
    string? Author,
    int PageCount,
    long FileSizeBytes,
    string? Subject = null,
    string? Keywords = null,
    string? Creator = null,
    string? Producer = null,
    DateTimeOffset? LastModifiedUtc = null);

public sealed record PdfPageInfo(
    int PageIndex,
    float WidthPoints,
    float HeightPoints)
{
    public double AspectRatio => HeightPoints > 0 ? WidthPoints / (double)HeightPoints : 8.5 / 11.0;
}

public sealed record PdfBookmarkNode(
    string Title,
    int? PageIndex,
    IReadOnlyList<PdfBookmarkNode> Children,
    bool IsUserBookmark = false,
    string? UserBookmarkId = null)
{
    public string PageBadge => PageIndex is int p ? $"p.{p + 1}" : string.Empty;
}

/// <summary>
/// Normalized top-left coordinates in [0..1] relative to the unrotated page box.
/// </summary>
public readonly record struct PdfNormalizedRect(double X, double Y, double Width, double Height);

public sealed record SearchMatch(
    int PageIndex,
    int CharIndex,
    int CharCount,
    string Snippet,
    IReadOnlyList<PdfNormalizedRect> Rects)
{
    public int PageNumber => PageIndex + 1;
}

public sealed record PdfTextSelectionResult(
    IReadOnlyList<PdfNormalizedRect> LineRects,
    string SelectedText);

public sealed record PdfLinkHit(
    string? Url,
    int? TargetPageIndex);

public sealed record PdfAnnotationSummary(
    int PageIndex,
    int AnnotIndex,
    string Subtype,
    string Contents,
    string? Author,
    PdfNormalizedRect Rect,
    uint ColorArgb)
{
    public int PageNumber => PageIndex + 1;
    public string SummaryLine => string.IsNullOrWhiteSpace(Contents) ? Subtype : Contents;
    public string MetaLine => string.IsNullOrWhiteSpace(Author)
        ? $"{Subtype} · Page {PageNumber}"
        : $"{Subtype} · {Author} · Page {PageNumber}";
}

public sealed class PdfPasswordRequiredException : Exception
{
    public PdfPasswordRequiredException(string filePath)
        : base($"The PDF document '{Path.GetFileName(filePath)}' requires a password.")
    {
        FilePath = filePath;
    }

    public string FilePath { get; }
}
