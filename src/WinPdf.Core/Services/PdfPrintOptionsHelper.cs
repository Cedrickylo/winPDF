namespace WinPdf.Core.Services;

public enum PdfPrintScalingMode
{
    FitToPage = 0,
    ActualSize = 1,
    ShrinkToFit = 2
}

/// <summary>
/// Pure helper for validating and resolving print page ranges and scaling dimensions.
/// Shared by <c>PdfPrintService</c> and unit tests.
/// </summary>
public static class PdfPrintOptionsHelper
{
    /// <summary>
    /// Validates and resolves a user-entered print page range (e.g. "1,3,5-8", "odd", "even", or blank for all)
    /// into 0-based page indices.
    /// </summary>
    public static bool TryResolvePageRange(
        string? expression,
        int pageCount,
        out List<int> pageIndices,
        out string? errorMessage)
    {
        pageIndices = [];
        errorMessage = null;

        if (pageCount <= 0)
        {
            errorMessage = "The document has no printable pages.";
            return false;
        }

        try
        {
            var parsed = PdfPageOrganizeService.ParsePageRange(expression, pageCount);
            if (parsed.Count == 0)
            {
                errorMessage = $"Enter at least one valid page between 1 and {pageCount}.";
                return false;
            }

            pageIndices = parsed;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Computes target DIP dimensions (96 DPI) for rendering a PDF page onto a printable area under the selected scaling mode.
    /// </summary>
    public static (double TargetWidthDip, double TargetHeightDip) ComputeScaledPageDimensions(
        double pdfWidthPoints,
        double pdfHeightPoints,
        double printableWidthDip,
        double printableHeightDip,
        PdfPrintScalingMode scaling)
    {
        var actualW = Math.Max(1.0, pdfWidthPoints / 72.0 * 96.0);
        var actualH = Math.Max(1.0, pdfHeightPoints / 72.0 * 96.0);
        var availW = Math.Max(1.0, printableWidthDip);
        var availH = Math.Max(1.0, printableHeightDip);

        return scaling switch
        {
            PdfPrintScalingMode.ActualSize => (actualW, actualH),
            PdfPrintScalingMode.ShrinkToFit => (actualW <= availW && actualH <= availH)
                ? (actualW, actualH)
                : FitInside(actualW, actualH, availW, availH),
            _ => FitInside(actualW, actualH, availW, availH)
        };
    }

    private static (double Width, double Height) FitInside(double srcW, double srcH, double maxW, double maxH)
    {
        var scale = Math.Min(maxW / srcW, maxH / srcH);
        return (Math.Max(1.0, srcW * scale), Math.Max(1.0, srcH * scale));
    }
}
