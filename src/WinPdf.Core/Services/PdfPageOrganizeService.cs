using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;

namespace WinPdf.Core.Services;

public enum PdfCompressionLevel
{
    Low = 0,      // Lossless structural & Flate stream optimization
    Medium = 1,   // Balanced (~150 DPI, JPEG 78%)
    High = 2      // Maximum (~100 DPI, JPEG 55%)
}

public sealed record PageCropMargins(
    double LeftPoints,
    double TopPoints,
    double RightPoints,
    double BottomPoints);

public sealed record PageResizeOptions(
    PdfPaperSizePreset TargetSize,
    bool Landscape,
    bool AutoMatchOrientation = true,
    bool PreserveAspectRatio = true);

public sealed record PdfMergeSource(string FilePath, string? Password = null, IReadOnlyList<int>? PageIndices = null);

public sealed record PdfCompressionResult(
    long OriginalBytes,
    long CompressedBytes,
    string OutputPath)
{
    public long SavedBytes => Math.Max(0, OriginalBytes - CompressedBytes);
    public double SavingsPercent => OriginalBytes > 0 ? Math.Max(0.0, (OriginalBytes - CompressedBytes) * 100.0 / OriginalBytes) : 0.0;
}

/// <summary>
/// Milestone 3 offline PDF page organization engine:
/// Reorder, rotate, duplicate, delete, insert (blank or from PDF), replace, merge, split,
/// extract, crop, vector resize/scale, and compress/optimize PDFs atomically.
/// </summary>
public static class PdfPageOrganizeService
{
    static PdfPageOrganizeService()
    {
        GlobalFontSettings.UseWindowsFontsUnderWindows = true;
    }

    /// <summary>
    /// Parses expressions like "1, 3-5, 8", "all", "odd", "even" into deduplicated 0-based page indices.
    /// </summary>
    public static List<int> ParsePageRange(string? expression, int pageCount)
    {
        if (pageCount <= 0) return [];
        var trimmed = expression?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || trimmed.Equals("all", StringComparison.OrdinalIgnoreCase))
            return Enumerable.Range(0, pageCount).ToList();

        if (trimmed.Equals("odd", StringComparison.OrdinalIgnoreCase))
            return Enumerable.Range(0, pageCount).Where(i => (i % 2) == 0).ToList(); // 1-based odd = 0, 2, 4...

        if (trimmed.Equals("even", StringComparison.OrdinalIgnoreCase))
            return Enumerable.Range(0, pageCount).Where(i => (i % 2) == 1).ToList(); // 1-based even = 1, 3, 5...

        var result = new List<int>();
        var seen = new HashSet<int>();
        var parts = trimmed.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            var dashIdx = part.IndexOf('-');
            if (dashIdx > 0)
            {
                var leftStr = part[..dashIdx].Trim();
                var rightStr = part[(dashIdx + 1)..].Trim();
                if (!int.TryParse(leftStr, out var start) || !int.TryParse(rightStr, out var end))
                    throw new FormatException($"Invalid page range '{part}'.");
                start = Math.Clamp(start, 1, pageCount);
                end = Math.Clamp(end, 1, pageCount);
                var step = start <= end ? 1 : -1;
                for (var p = start; step > 0 ? p <= end : p >= end; p += step)
                {
                    if (seen.Add(p - 1))
                        result.Add(p - 1);
                }
            }
            else
            {
                if (!int.TryParse(part, out var single))
                    throw new FormatException($"Invalid page number '{part}'.");
                if (single < 1 || single > pageCount)
                    throw new ArgumentOutOfRangeException(nameof(expression), $"Page {single} is outside 1–{pageCount}.");
                if (seen.Add(single - 1))
                    result.Add(single - 1);
            }
        }

        return result;
    }

    /// <summary>
    /// Parses semicolon- or newline-separated split groups, e.g. "1-2; 3-5; 6".
    /// </summary>
    public static List<List<int>> ParseSplitGroups(string expression, int pageCount)
    {
        if (pageCount <= 0) return [];
        var rawGroups = (expression ?? string.Empty)
            .Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var groups = new List<List<int>>();
        foreach (var raw in rawGroups)
        {
            var pages = ParsePageRange(raw, pageCount);
            if (pages.Count > 0)
                groups.Add(pages);
        }
        return groups;
    }

    public static Task ReorderPagesAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyList<int> newPageOrder,
        string? password = null,
        CancellationToken ct = default)
    {
        if (newPageOrder is null || newPageOrder.Count == 0)
            throw new InvalidOperationException("A PDF must contain at least one page.");

        return RunAtomicAsync(destinationFilePath, (tempOut) =>
        {
            using var input = OpenForImport(sourceFilePath, password);
            using var output = new PdfDocument();
            CopyMetadata(input, output);

            foreach (var idx in newPageOrder)
            {
                ct.ThrowIfCancellationRequested();
                if ((uint)idx >= (uint)input.PageCount)
                    throw new ArgumentOutOfRangeException(nameof(newPageOrder), $"Page index {idx} out of range (0..{input.PageCount - 1}).");
                output.AddPage(input.Pages[idx]);
            }

            PdfMetadataHelper.SaveBranded(output, tempOut);
        }, ct);
    }

    public static Task ReversePagesAsync(
        string sourceFilePath,
        string destinationFilePath,
        string? password = null,
        CancellationToken ct = default)
    {
        return RunAtomicAsync(destinationFilePath, (tempOut) =>
        {
            using var input = OpenForImport(sourceFilePath, password);
            using var output = new PdfDocument();
            CopyMetadata(input, output);

            for (var i = input.PageCount - 1; i >= 0; i--)
            {
                ct.ThrowIfCancellationRequested();
                output.AddPage(input.Pages[i]);
            }

            PdfMetadataHelper.SaveBranded(output, tempOut);
        }, ct);
    }

    public static Task DuplicatePagesAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyCollection<int> pageIndices,
        string? password = null,
        CancellationToken ct = default)
    {
        if (pageIndices.Count == 0)
            throw new ArgumentException("Select at least one page to duplicate.", nameof(pageIndices));

        var toDuplicate = new HashSet<int>(pageIndices);
        return RunAtomicAsync(destinationFilePath, (tempOut) =>
        {
            using var input = OpenForImport(sourceFilePath, password);
            using var output = new PdfDocument();
            CopyMetadata(input, output);

            for (var i = 0; i < input.PageCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                output.AddPage(input.Pages[i]);
                if (toDuplicate.Contains(i))
                    output.AddPage(input.Pages[i]);
            }

            PdfMetadataHelper.SaveBranded(output, tempOut);
        }, ct);
    }

    public static Task DeletePagesAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyCollection<int> pageIndices,
        string? password = null,
        CancellationToken ct = default)
    {
        var toDelete = new HashSet<int>(pageIndices);
        return RunAtomicAsync(destinationFilePath, (tempOut) =>
        {
            using var input = OpenForImport(sourceFilePath, password);
            var remaining = Enumerable.Range(0, input.PageCount).Where(i => !toDelete.Contains(i)).ToList();
            if (remaining.Count == 0)
                throw new InvalidOperationException("Cannot delete all pages from a PDF. At least one page must remain.");

            using var output = new PdfDocument();
            CopyMetadata(input, output);

            foreach (var i in remaining)
            {
                ct.ThrowIfCancellationRequested();
                output.AddPage(input.Pages[i]);
            }

            PdfMetadataHelper.SaveBranded(output, tempOut);
        }, ct);
    }

    public static Task RotatePagesAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyCollection<int> pageIndices,
        int deltaDegrees,
        string? password = null,
        CancellationToken ct = default)
    {
        var targets = new HashSet<int>(pageIndices);
        return RunAtomicAsync(destinationFilePath, (tempOut) =>
        {
            using var doc = PdfAnnotationSaver.OpenForModify(sourceFilePath, password);
            for (var i = 0; i < doc.PageCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (targets.Count > 0 && !targets.Contains(i)) continue;
                var page = doc.Pages[i];
                page.Rotate = ((page.Rotate + deltaDegrees) % 360 + 360) % 360;
            }
            PdfMetadataHelper.SaveBranded(doc, tempOut);
        }, ct);
    }

    public static Task InsertBlankPagesAsync(
        string sourceFilePath,
        string destinationFilePath,
        int insertAtIndex,
        int count = 1,
        BlankPaperType paperType = BlankPaperType.Blank,
        PdfPaperSizePreset? customSize = null,
        bool? landscape = null,
        string? password = null,
        CancellationToken ct = default)
    {
        var insertCount = Math.Clamp(count, 1, 100);
        return RunAtomicAsync(destinationFilePath, (tempOut) =>
        {
            // Generate patterned blank pages via PdfCreatorService when patterned, or direct PdfPage when plain
            using var input = OpenForImport(sourceFilePath, password);
            using var output = new PdfDocument();
            CopyMetadata(input, output);

            var clampedInsert = Math.Clamp(insertAtIndex, 0, input.PageCount);

            // Determine reference dimensions
            double refW = 612, refH = 792;
            if (customSize.HasValue)
            {
                (refW, refH) = GetPaperSizePoints(customSize.Value);
                if (landscape == true) (refW, refH) = (refH, refW);
            }
            else if (input.PageCount > 0)
            {
                var refIdx = Math.Clamp(clampedInsert > 0 ? clampedInsert - 1 : 0, 0, input.PageCount - 1);
                var refPage = input.Pages[refIdx];
                var rotated = (refPage.Rotate % 180) != 0;
                refW = rotated ? refPage.Height.Point : refPage.Width.Point;
                refH = rotated ? refPage.Width.Point : refPage.Height.Point;
            }

            string? patternedTemp = null;
            PdfDocument? patternedDoc = null;
            try
            {
                if (paperType != BlankPaperType.Blank)
                {
                    var preset = customSize ?? PdfPaperSizePreset.Letter;
                    var isLand = landscape ?? (refW > refH);
                    var created = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
                        "Inserted", paperType, preset, isLand, insertCount));
                    patternedTemp = created.CacheFilePath;
                    patternedDoc = PdfReader.Open(patternedTemp, PdfDocumentOpenMode.Import);
                }

                for (var i = 0; i < clampedInsert; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    output.AddPage(input.Pages[i]);
                }

                for (var k = 0; k < insertCount; k++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (patternedDoc is not null && k < patternedDoc.PageCount)
                    {
                        output.AddPage(patternedDoc.Pages[k]);
                    }
                    else
                    {
                        var blank = output.AddPage();
                        blank.Width = XUnit.FromPoint(refW);
                        blank.Height = XUnit.FromPoint(refH);
                    }
                }

                for (var i = clampedInsert; i < input.PageCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    output.AddPage(input.Pages[i]);
                }

                PdfMetadataHelper.SaveBranded(output, tempOut);
            }
            finally
            {
                patternedDoc?.Dispose();
                if (patternedTemp is not null)
                    PdfCreatorService.TryDeleteDraftFile(patternedTemp);
            }
        }, ct);
    }

    public static Task InsertPagesFromPdfAsync(
        string sourceFilePath,
        string destinationFilePath,
        string insertPdfPath,
        int insertAtIndex,
        IReadOnlyList<int>? insertPageIndices = null,
        string? sourcePassword = null,
        string? insertPassword = null,
        CancellationToken ct = default)
    {
        return RunAtomicAsync(destinationFilePath, (tempOut) =>
        {
            using var baseDoc = OpenForImport(sourceFilePath, sourcePassword);
            using var extraDoc = OpenForImport(insertPdfPath, insertPassword);
            using var output = new PdfDocument();
            CopyMetadata(baseDoc, output);

            var clampedInsert = Math.Clamp(insertAtIndex, 0, baseDoc.PageCount);
            var indicesToInsert = insertPageIndices is { Count: > 0 }
                ? insertPageIndices
                : Enumerable.Range(0, extraDoc.PageCount).ToList();

            for (var i = 0; i < clampedInsert; i++)
            {
                ct.ThrowIfCancellationRequested();
                output.AddPage(baseDoc.Pages[i]);
            }

            foreach (var idx in indicesToInsert)
            {
                ct.ThrowIfCancellationRequested();
                if ((uint)idx < (uint)extraDoc.PageCount)
                    output.AddPage(extraDoc.Pages[idx]);
            }

            for (var i = clampedInsert; i < baseDoc.PageCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                output.AddPage(baseDoc.Pages[i]);
            }

            PdfMetadataHelper.SaveBranded(output, tempOut);
        }, ct);
    }

    public static Task ReplacePagesFromPdfAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyCollection<int> targetPageIndices,
        string replacementPdfPath,
        string? sourcePassword = null,
        string? replacementPassword = null,
        CancellationToken ct = default)
    {
        if (targetPageIndices.Count == 0)
            throw new ArgumentException("Select at least one page to replace.", nameof(targetPageIndices));

        var sortedTargets = targetPageIndices.Distinct().OrderBy(i => i).ToList();
        return RunAtomicAsync(destinationFilePath, (tempOut) =>
        {
            using var baseDoc = OpenForImport(sourceFilePath, sourcePassword);
            using var repDoc = OpenForImport(replacementPdfPath, replacementPassword);
            if (repDoc.PageCount == 0)
                throw new InvalidOperationException("Replacement PDF has no pages.");

            using var output = new PdfDocument();
            CopyMetadata(baseDoc, output);

            var targetSet = new HashSet<int>(sortedTargets);
            var firstTarget = sortedTargets[0];
            var insertedReplacement = false;

            for (var i = 0; i < baseDoc.PageCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (i == firstTarget && !insertedReplacement)
                {
                    for (var r = 0; r < repDoc.PageCount; r++)
                        output.AddPage(repDoc.Pages[r]);
                    insertedReplacement = true;
                }

                if (!targetSet.Contains(i))
                    output.AddPage(baseDoc.Pages[i]);
            }

            PdfMetadataHelper.SaveBranded(output, tempOut);
        }, ct);
    }

    public static Task MergePdfsAsync(
        IReadOnlyList<PdfMergeSource> sources,
        string destinationFilePath,
        CancellationToken ct = default)
    {
        if (sources is null || sources.Count == 0)
            throw new ArgumentException("At least one PDF is required to merge.", nameof(sources));

        return RunAtomicAsync(destinationFilePath, (tempOut) =>
        {
            using var output = new PdfDocument();
            var copiedMeta = false;

            foreach (var src in sources)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(src.FilePath) || !File.Exists(src.FilePath))
                    throw new FileNotFoundException($"PDF file not found: {src.FilePath}", src.FilePath);

                using var input = OpenForImport(src.FilePath, src.Password);
                if (!copiedMeta)
                {
                    CopyMetadata(input, output);
                    copiedMeta = true;
                }

                if (src.PageIndices is { Count: > 0 })
                {
                    foreach (var idx in src.PageIndices)
                    {
                        ct.ThrowIfCancellationRequested();
                        if ((uint)idx < (uint)input.PageCount)
                            output.AddPage(input.Pages[idx]);
                    }
                }
                else
                {
                    for (var i = 0; i < input.PageCount; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        output.AddPage(input.Pages[i]);
                    }
                }
            }

            if (output.PageCount == 0)
                throw new InvalidOperationException("Merged PDF contains no pages.");

            PdfMetadataHelper.SaveBranded(output, tempOut);
        }, ct);
    }

    public static Task ExtractPagesAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyList<int> pageIndices,
        string? password = null,
        CancellationToken ct = default)
    {
        if (pageIndices is null || pageIndices.Count == 0)
            throw new ArgumentException("Select at least one page to extract.", nameof(pageIndices));

        return ReorderPagesAsync(sourceFilePath, destinationFilePath, pageIndices, password, ct);
    }

    public static Task<IReadOnlyList<string>> SplitByEveryNPagesAsync(
        string sourceFilePath,
        string outputDirectory,
        string baseFileName,
        int pagesPerFile,
        string? password = null,
        CancellationToken ct = default)
    {
        var chunk = Math.Max(1, pagesPerFile);
        return Task.Run<IReadOnlyList<string>>(() =>
        {
            Directory.CreateDirectory(outputDirectory);
            var safeBase = SanitizeFileName(baseFileName);
            var outputs = new List<string>();

            using var input = OpenForImport(sourceFilePath, password);
            var partIndex = 1;
            for (var start = 0; start < input.PageCount; start += chunk)
            {
                ct.ThrowIfCancellationRequested();
                var end = Math.Min(input.PageCount, start + chunk);
                var outPath = GetUniqueOutputPath(outputDirectory, $"{safeBase}_part{partIndex}.pdf");

                using var partDoc = new PdfDocument();
                CopyMetadata(input, partDoc);
                for (var p = start; p < end; p++)
                    partDoc.AddPage(input.Pages[p]);
                PdfMetadataHelper.SaveBranded(partDoc, outPath);

                outputs.Add(outPath);
                partIndex++;
            }

            return outputs;
        }, ct);
    }

    public static Task<IReadOnlyList<string>> SplitByRangesAsync(
        string sourceFilePath,
        string outputDirectory,
        string baseFileName,
        IReadOnlyList<IReadOnlyList<int>> pageGroups,
        string? password = null,
        CancellationToken ct = default)
    {
        if (pageGroups is null || pageGroups.Count == 0)
            throw new ArgumentException("Provide at least one split page range.", nameof(pageGroups));

        return Task.Run<IReadOnlyList<string>>(() =>
        {
            Directory.CreateDirectory(outputDirectory);
            var safeBase = SanitizeFileName(baseFileName);
            var outputs = new List<string>();

            using var input = OpenForImport(sourceFilePath, password);
            var partIndex = 1;
            foreach (var group in pageGroups)
            {
                ct.ThrowIfCancellationRequested();
                var valid = group.Where(i => (uint)i < (uint)input.PageCount).ToList();
                if (valid.Count == 0) continue;

                var outPath = GetUniqueOutputPath(outputDirectory, $"{safeBase}_part{partIndex}.pdf");
                using var partDoc = new PdfDocument();
                CopyMetadata(input, partDoc);
                foreach (var idx in valid)
                    partDoc.AddPage(input.Pages[idx]);
                PdfMetadataHelper.SaveBranded(partDoc, outPath);

                outputs.Add(outPath);
                partIndex++;
            }

            return outputs;
        }, ct);
    }

    public static Task CropPagesAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyCollection<int> pageIndices,
        PageCropMargins margins,
        bool resetToFullMediaBox = false,
        string? password = null,
        CancellationToken ct = default)
    {
        var targets = new HashSet<int>(pageIndices);
        return RunAtomicAsync(destinationFilePath, (tempOut) =>
        {
            using var doc = PdfAnnotationSaver.OpenForModify(sourceFilePath, password);
            for (var i = 0; i < doc.PageCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (targets.Count > 0 && !targets.Contains(i)) continue;

                var page = doc.Pages[i];
                var media = page.MediaBox;
                if (media.IsZero)
                    media = new PdfRectangle(new XPoint(0, 0), new XPoint(page.Width.Point, page.Height.Point));

                if (resetToFullMediaBox)
                {
                    page.CropBox = media;
                    continue;
                }

                // Base relative to current CropBox if present, else MediaBox
                var current = page.CropBox.IsZero ? media : page.CropBox;

                var x1 = current.X1 + Math.Max(0, margins.LeftPoints);
                var x2 = current.X2 - Math.Max(0, margins.RightPoints);
                // PDF Y-axis grows upward: bottom increases Y1, top decreases Y2
                var y1 = current.Y1 + Math.Max(0, margins.BottomPoints);
                var y2 = current.Y2 - Math.Max(0, margins.TopPoints);

                const double minSizePt = 36.0; // at least 0.5 inch
                if (x2 - x1 < minSizePt || y2 - y1 < minSizePt)
                    throw new InvalidOperationException($"Crop margins are too large for page {i + 1} (remaining area would be smaller than 0.5 in).");

                page.CropBox = new PdfRectangle(new XPoint(x1, y1), new XPoint(x2, y2));
            }
            PdfMetadataHelper.SaveBranded(doc, tempOut);
        }, ct);
    }

    /// <summary>
    /// Vector-resizes pages onto a new target paper size using XPdfForm so text and vectors remain sharp.
    /// </summary>
    public static Task ResizePagesAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyCollection<int> pageIndices,
        PageResizeOptions options,
        string? password = null,
        CancellationToken ct = default)
    {
        var targets = new HashSet<int>(pageIndices);
        return RunAtomicAsync(destinationFilePath, (tempOut) =>
        {
            var (baseW, baseH) = GetPaperSizePoints(options.TargetSize);
            using var importDoc = OpenForImport(sourceFilePath, password);
            using var output = new PdfDocument();
            CopyMetadata(importDoc, output);

            // XPdfForm opens source cleanly; if password-protected, import into an unlocked temp stream first
            string formSourcePath = sourceFilePath;
            string? unlockedTemp = null;
            try
            {
                if (!string.IsNullOrEmpty(password))
                {
                    unlockedTemp = Path.Combine(Path.GetTempPath(), $".winpdf_resize_src_{Guid.NewGuid():N}.pdf");
                    using var tmpDoc = new PdfDocument();
                    for (var k = 0; k < importDoc.PageCount; k++)
                        tmpDoc.AddPage(importDoc.Pages[k]);
                    tmpDoc.Save(unlockedTemp);
                    formSourcePath = unlockedTemp;
                }

                using var form = XPdfForm.FromFile(formSourcePath);
                for (var i = 0; i < importDoc.PageCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (targets.Count > 0 && !targets.Contains(i))
                    {
                        output.AddPage(importDoc.Pages[i]);
                        continue;
                    }

                    form.PageNumber = i + 1;
                    var srcW = Math.Max(1.0, form.PointWidth);
                    var srcH = Math.Max(1.0, form.PointHeight);

                    var useLandscape = options.AutoMatchOrientation ? (srcW > srcH) : options.Landscape;
                    var dstW = useLandscape ? Math.Max(baseW, baseH) : Math.Min(baseW, baseH);
                    var dstH = useLandscape ? Math.Min(baseW, baseH) : Math.Max(baseW, baseH);

                    var page = output.AddPage();
                    page.Width = XUnit.FromPoint(dstW);
                    page.Height = XUnit.FromPoint(dstH);

                    using var gfx = XGraphics.FromPdfPage(page);
                    if (options.PreserveAspectRatio)
                    {
                        var scale = Math.Min(dstW / srcW, dstH / srcH);
                        var drawW = srcW * scale;
                        var drawH = srcH * scale;
                        var offsetX = (dstW - drawW) * 0.5;
                        var offsetY = (dstH - drawH) * 0.5;
                        gfx.DrawImage(form, offsetX, offsetY, drawW, drawH);
                    }
                    else
                    {
                        gfx.DrawImage(form, 0, 0, dstW, dstH);
                    }
                }

                PdfMetadataHelper.SaveBranded(output, tempOut);
            }
            finally
            {
                if (unlockedTemp is not null)
                {
                    try { if (File.Exists(unlockedTemp)) File.Delete(unlockedTemp); } catch { }
                }
            }
        }, ct);
    }

    /// <summary>
    /// Compresses/optimizes a PDF using structural Flate optimization (Low) or balanced/high JPEG page optimization (Medium/High),
    /// guaranteeing the output is never larger than the input.
    /// </summary>
    public static async Task<PdfCompressionResult> CompressPdfAsync(
        string sourceFilePath,
        string destinationFilePath,
        PdfCompressionLevel level,
        string? password = null,
        CancellationToken ct = default)
    {
        var originalBytes = new FileInfo(sourceFilePath).Length;
        var losslessTemp = Path.Combine(Path.GetTempPath(), $".winpdf_cmp_low_{Guid.NewGuid():N}.pdf");
        var rasterTemp = Path.Combine(Path.GetTempPath(), $".winpdf_cmp_img_{Guid.NewGuid():N}.pdf");

        try
        {
            // 1. Always try lossless structural + Flate BestCompression pass first
            await Task.Run(() =>
            {
                using var input = OpenForImport(sourceFilePath, password);
                using var output = new PdfDocument();
                output.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
                output.Options.EnableCcittCompressionForBilevelImages = true;
                output.Options.UseFlateDecoderForJpegImages = PdfUseFlateDecoderForJpegImages.Automatic;
                output.Options.CompressContentStreams = true;
                output.Options.NoCompression = false;
                CopyMetadata(input, output);

                for (var i = 0; i < input.PageCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    output.AddPage(input.Pages[i]);
                }

                PdfMetadataHelper.SaveBranded(output, losslessTemp);
            }, ct);

            var bestCandidate = losslessTemp;
            var bestSize = new FileInfo(losslessTemp).Length;

            // 2. For Medium / High compression, also build an image-downsampled JPEG PDF and keep whichever is smallest
            if (level is PdfCompressionLevel.Medium or PdfCompressionLevel.High)
            {
                var dpi = level == PdfCompressionLevel.High ? 105.0 : 148.0;
                var jpegQuality = level == PdfCompressionLevel.High ? 0.56f : 0.76f;

                await BuildJpegCompressedPdfAsync(sourceFilePath, rasterTemp, dpi, jpegQuality, password, ct);
                var rasterSize = new FileInfo(rasterTemp).Length;
                if (rasterSize > 0 && rasterSize < bestSize)
                {
                    bestCandidate = rasterTemp;
                    bestSize = rasterSize;
                }
            }

            // 3. Never produce a file larger than the original
            var fullSrc = Path.GetFullPath(sourceFilePath);
            var fullDst = Path.GetFullPath(destinationFilePath);
            if (bestSize < originalBytes)
            {
                var moveTemp = CreateTempPath(fullDst);
                try
                {
                    File.Copy(bestCandidate, moveTemp, overwrite: true);
                    File.Move(moveTemp, fullDst, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(moveTemp)) File.Delete(moveTemp); } catch { }
                    throw;
                }
                return new PdfCompressionResult(originalBytes, bestSize, fullDst);
            }
            else
            {
                if (!string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase))
                    File.Copy(fullSrc, fullDst, overwrite: true);
                return new PdfCompressionResult(originalBytes, originalBytes, fullDst);
            }
        }
        finally
        {
            try { if (File.Exists(losslessTemp)) File.Delete(losslessTemp); } catch { }
            try { if (File.Exists(rasterTemp)) File.Delete(rasterTemp); } catch { }
        }
    }

    private static async Task BuildJpegCompressedPdfAsync(
        string sourceFilePath,
        string outputPath,
        double targetDpi,
        float jpegQuality,
        string? password,
        CancellationToken ct)
    {
        using var session = await PdfiumDocumentSession.OpenAsync(sourceFilePath, password, ct);
        using var output = new PdfDocument();
        output.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
        output.Options.CompressContentStreams = true;
        if (!string.IsNullOrWhiteSpace(session.Info.Title)) output.Info.Title = session.Info.Title;
        if (!string.IsNullOrWhiteSpace(session.Info.Author)) output.Info.Author = session.Info.Author;
        if (!string.IsNullOrWhiteSpace(session.Info.Subject)) output.Info.Subject = session.Info.Subject;
        if (!string.IsNullOrWhiteSpace(session.Info.Keywords)) output.Info.Keywords = session.Info.Keywords;
        if (!string.IsNullOrWhiteSpace(session.Info.Creator)) output.Info.Creator = session.Info.Creator;

        for (var i = 0; i < session.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var pageInfo = session.Pages[i];
            var targetPxW = Math.Clamp((int)Math.Round(pageInfo.WidthPoints / 72.0 * targetDpi), 360, 2200);

            using var rendered = await session.RenderPageAsync(i, targetPxW, ReadingTheme.Light, 0, ct);
            var jpegBytes = await EncodeBgraToJpegAsync(rendered.Pixels.ToArray(), rendered.PixelWidth, rendered.PixelHeight, jpegQuality);

            var page = output.AddPage();
            page.Width = XUnit.FromPoint(pageInfo.WidthPoints);
            page.Height = XUnit.FromPoint(pageInfo.HeightPoints);

            using var ms = new MemoryStream(jpegBytes, writable: false);
            using var xImg = XImage.FromStream(ms);
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawImage(xImg, 0, 0, pageInfo.WidthPoints, pageInfo.HeightPoints);
        }

        PdfMetadataHelper.SaveBranded(output, outputPath);
    }

    private static async Task<byte[]> EncodeBgraToJpegAsync(byte[] bgraPixels, int width, int height, float quality)
    {
        using var memStream = new InMemoryRandomAccessStream();
        var props = new BitmapPropertySet
        {
            { "ImageQuality", new BitmapTypedValue(Math.Clamp(quality, 0.25f, 0.95f), Windows.Foundation.PropertyType.Single) }
        };
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, memStream, props);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            (uint)width,
            (uint)height,
            96,
            96,
            bgraPixels);
        await encoder.FlushAsync();

        memStream.Seek(0);
        var bytes = new byte[memStream.Size];
        using var reader = new DataReader(memStream);
        await reader.LoadAsync((uint)bytes.Length);
        reader.ReadBytes(bytes);
        return bytes;
    }

    public static (double WidthPt, double HeightPt) GetPaperSizePoints(PdfPaperSizePreset preset)
    {
        const double mm = 72.0 / 25.4;
        return preset switch
        {
            PdfPaperSizePreset.Letter => (612, 792),
            PdfPaperSizePreset.Folio => (612, 936),
            PdfPaperSizePreset.Legal => (612, 1008),
            PdfPaperSizePreset.Tabloid => (792, 1224),
            PdfPaperSizePreset.Executive => (522, 756),
            PdfPaperSizePreset.Statement => (396, 612),
            PdfPaperSizePreset.A0 => (841 * mm, 1189 * mm),
            PdfPaperSizePreset.A1 => (594 * mm, 841 * mm),
            PdfPaperSizePreset.A2 => (420 * mm, 594 * mm),
            PdfPaperSizePreset.A3 => (297 * mm, 420 * mm),
            PdfPaperSizePreset.A4 => (210 * mm, 297 * mm),
            PdfPaperSizePreset.A5 => (148 * mm, 210 * mm),
            PdfPaperSizePreset.A6 => (105 * mm, 148 * mm),
            PdfPaperSizePreset.B4 => (250 * mm, 353 * mm),
            PdfPaperSizePreset.B5 => (176 * mm, 250 * mm),
            _ => (612, 792)
        };
    }

    private static PdfDocument OpenForImport(string filePath, string? password)
    {
        return string.IsNullOrEmpty(password)
            ? PdfReader.Open(filePath, PdfDocumentOpenMode.Import)
            : PdfReader.Open(filePath, password, PdfDocumentOpenMode.Import);
    }

    private static void CopyMetadata(PdfDocument source, PdfDocument target) =>
        PdfMetadataHelper.CopyMetadata(source, target);

    private static Task RunAtomicAsync(string destinationFilePath, Action<string> writeTemp, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var fullDst = Path.GetFullPath(destinationFilePath);
            var dstDir = Path.GetDirectoryName(fullDst);
            if (!string.IsNullOrEmpty(dstDir))
                Directory.CreateDirectory(dstDir);

            var tempOut = CreateTempPath(fullDst);
            try
            {
                writeTemp(tempOut);
                File.Move(tempOut, fullDst, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                throw;
            }
        }, ct);
    }

    private static string CreateTempPath(string destinationFilePath)
    {
        var dir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            return Path.Combine(dir, $".winpdf_org_{Guid.NewGuid():N}.tmp");
        return Path.Combine(Path.GetTempPath(), $".winpdf_org_{Guid.NewGuid():N}.tmp");
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string((name ?? "Document").Trim().Where(c => !invalid.Contains(c)).ToArray());
        if (clean.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            clean = clean[..^4];
        return string.IsNullOrWhiteSpace(clean) ? "Document" : clean;
    }

    private static string GetUniqueOutputPath(string dir, string fileName)
    {
        var candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate)) return candidate;
        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var n = 2; n < 10000; n++)
        {
            candidate = Path.Combine(dir, $"{baseName}_{n}{ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{baseName}_{Guid.NewGuid():N}{ext}");
    }
}
