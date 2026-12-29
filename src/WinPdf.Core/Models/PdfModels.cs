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

public readonly record struct PdfDocumentPermissions(uint RawFlags)
{
    public const uint FlagPrint = 0x0004u;
    public const uint FlagModify = 0x0008u;
    public const uint FlagCopyOrExtract = 0x0010u;
    public const uint FlagAnnotateAndFillForms = 0x0020u;
    public const uint FlagFillForms = 0x0100u;
    public const uint FlagAssemble = 0x0400u;
    public const uint FlagHighQualityPrint = 0x0800u;

    public static PdfDocumentPermissions All => new(0xFFFFFFFFu);

    /// <summary>Bit 3 (0x0004) or high-res Bit 12 (0x0800): printing is permitted.</summary>
    public bool CanPrint => (RawFlags & (FlagPrint | FlagHighQualityPrint)) != 0;

    /// <summary>Bit 4 (0x0008): modifying document contents is permitted.</summary>
    public bool CanModify => (RawFlags & FlagModify) != 0;

    /// <summary>Bit 5 (0x0010): copying or extracting text/graphics is permitted.</summary>
    public bool CanCopyOrExtract => (RawFlags & FlagCopyOrExtract) != 0;

    /// <summary>Bit 6 (0x0020) or Bit 9 (0x0100): adding annotations or filling interactive forms is permitted.</summary>
    public bool CanAnnotateOrFillForms => (RawFlags & (FlagAnnotateAndFillForms | FlagFillForms)) != 0;

    /// <summary>Bit 11 (0x0400) or Bit 4 (0x0008): inserting, rotating, reordering, or deleting pages is permitted.</summary>
    public bool CanAssemble => (RawFlags & (FlagAssemble | FlagModify)) != 0;

    public bool HasAnyRestriction => !(CanPrint && CanModify && CanCopyOrExtract && CanAnnotateOrFillForms && CanAssemble);
}

public sealed record PdfDocumentComplianceInfo(
    int FileVersion,
    bool HasDigitalSignatures,
    bool IsTaggedPdf,
    string? PdfAConformance)
{
    public bool IsPdf20 => FileVersion >= 20;
    public bool IsPdfA => !string.IsNullOrWhiteSpace(PdfAConformance);
    public string VersionDisplay => FileVersion > 0 ? $"{FileVersion / 10}.{FileVersion % 10}" : "Unknown";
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
    DateTimeOffset? LastModifiedUtc = null,
    int FileVersion = 0);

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
    string SelectedText,
    bool HasSuspectTextEncoding = false);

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
