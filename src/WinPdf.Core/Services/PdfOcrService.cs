using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;

namespace WinPdf.Core.Services;

public sealed record OcrLanguageOption(string LanguageTag, string DisplayName);

public sealed record OcrWordBox(string Text, PdfNormalizedRect Bounds);

public sealed record OcrPageResult(int PageIndex, string FullText, IReadOnlyList<OcrWordBox> Words)
{
    public int PageNumber => PageIndex + 1;
}

public sealed record OcrDocumentResult(
    IReadOnlyList<OcrPageResult> Pages,
    string CombinedText,
    int TotalWords);

public sealed record SearchablePdfOcrResult(
    int PagesProcessed,
    int TotalWordsEmbedded,
    string CombinedText);

/// <summary>
/// 100% offline OCR powered by Windows Inbox OCR (Windows.Media.Ocr.OcrEngine).
/// Extracts text and word bounding boxes from PDF pages or images, and embeds an invisible
/// searchable/selectable text layer into scanned PDFs.
/// </summary>
public static class PdfOcrService
{
    static PdfOcrService()
    {
        GlobalFontSettings.UseWindowsFontsUnderWindows = true;
    }

    public static IReadOnlyList<OcrLanguageOption> GetAvailableLanguages()
    {
        try
        {
            var langs = OcrEngine.AvailableRecognizerLanguages;
            if (langs is { Count: > 0 })
            {
                return langs
                    .Select(l => new OcrLanguageOption(l.LanguageTag, l.DisplayName))
                    .OrderBy(l => l.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
        catch
        {
        }
        return [new OcrLanguageOption("en-US", "English (United States)")];
    }

    public static OcrEngine CreateEngine(string? languageTag = null)
    {
        if (!string.IsNullOrWhiteSpace(languageTag))
        {
            try
            {
                var lang = new Language(languageTag);
                var engine = OcrEngine.TryCreateFromLanguage(lang);
                if (engine is not null) return engine;
            }
            catch
            {
            }
        }

        var profileEngine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (profileEngine is not null) return profileEngine;

        var firstAvailable = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault();
        if (firstAvailable is not null)
        {
            var fallback = OcrEngine.TryCreateFromLanguage(firstAvailable);
            if (fallback is not null) return fallback;
        }

        throw new InvalidOperationException("No Windows OCR language packs are installed on this device. Install a language pack in Windows Settings > Time & language.");
    }

    public static async Task<OcrPageResult> RecognizePageAsync(
        PdfiumDocumentSession session,
        int pageIndex,
        string? languageTag = null,
        int dpi = 220,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if ((uint)pageIndex >= (uint)session.PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        ct.ThrowIfCancellationRequested();
        var engine = CreateEngine(languageTag);
        var pageInfo = session.Pages[pageIndex];
        var targetWidthPx = Math.Clamp((int)Math.Round(pageInfo.WidthPoints / 72.0 * dpi), 800, 2400);

        using var rendered = await session.RenderPageAsync(
            pageIndex,
            targetWidthPx,
            ReadingTheme.Light,
            0,
            ct,
            computeLuminanceGrid: false);
        ct.ThrowIfCancellationRequested();

        var seg = rendered.GetBufferSegment();
        using var softwareBitmap = new SoftwareBitmap(
            BitmapPixelFormat.Bgra8,
            rendered.PixelWidth,
            rendered.PixelHeight,
            BitmapAlphaMode.Premultiplied);
        softwareBitmap.CopyFromBuffer(seg.Array!.AsBuffer(seg.Offset, seg.Count));

        var ocrResult = await engine.RecognizeAsync(softwareBitmap);
        return BuildPageResult(pageIndex, ocrResult, rendered.PixelWidth, rendered.PixelHeight);
    }

    public static async Task<OcrDocumentResult> RecognizeDocumentAsync(
        string pdfFilePath,
        IReadOnlyList<int>? pageIndices = null,
        string? languageTag = null,
        int dpi = 220,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        using var session = await PdfiumDocumentSession.OpenAsync(pdfFilePath, password, ct);
        var targets = pageIndices is { Count: > 0 }
            ? pageIndices.Where(i => (uint)i < (uint)session.PageCount).Distinct().OrderBy(i => i).ToList()
            : Enumerable.Range(0, session.PageCount).ToList();

        var results = new List<OcrPageResult>(targets.Count);
        var sb = new StringBuilder();
        var totalWords = 0;

        for (var idx = 0; idx < targets.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report((idx + 1, targets.Count));

            var pageRes = await RecognizePageAsync(session, targets[idx], languageTag, dpi, ct);
            results.Add(pageRes);
            totalWords += pageRes.Words.Count;

            if (targets.Count > 1)
                sb.AppendLine($"--- Page {pageRes.PageNumber} ---");
            if (!string.IsNullOrWhiteSpace(pageRes.FullText))
                sb.AppendLine(pageRes.FullText.Trim());
            if (idx < targets.Count - 1)
                sb.AppendLine();
        }

        return new OcrDocumentResult(results, sb.ToString().Trim(), totalWords);
    }

    public static async Task<string> RecognizeImageFileAsync(
        string imageFilePath,
        string? languageTag = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imageFilePath) || !File.Exists(imageFilePath))
            throw new FileNotFoundException("Image file not found.", imageFilePath);

        ct.ThrowIfCancellationRequested();
        var engine = CreateEngine(languageTag);

        var file = await StorageFile.GetFileFromPathAsync(imageFilePath);
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var bmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var ocrResult = await engine.RecognizeAsync(bmp);
        return FormatOcrLines(ocrResult);
    }

    /// <summary>
    /// Runs offline Windows OCR and embeds an invisible searchable/selectable text layer
    /// at exact word coordinates so scanned PDFs become searchable via Ctrl+F and text selection.
    /// </summary>
    public static async Task<SearchablePdfOcrResult> MakeSearchablePdfAsync(
        string sourcePdfPath,
        string destinationPdfPath,
        IReadOnlyList<int>? pageIndices = null,
        string? languageTag = null,
        int dpi = 220,
        bool skipPagesWithExistingText = false,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        var ocrPages = new List<OcrPageResult>();
        var combined = new StringBuilder();
        var totalWords = 0;

        using (var session = await PdfiumDocumentSession.OpenAsync(sourcePdfPath, password, ct))
        {
            var targets = pageIndices is { Count: > 0 }
                ? pageIndices.Where(i => (uint)i < (uint)session.PageCount).Distinct().OrderBy(i => i).ToList()
                : Enumerable.Range(0, session.PageCount).ToList();

            for (var idx = 0; idx < targets.Count; idx++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((idx + 1, targets.Count));
                var pageIdx = targets[idx];

                if (skipPagesWithExistingText)
                {
                    var existing = await session.ExtractPageTextAsync(pageIdx, ct);
                    if (!string.IsNullOrWhiteSpace(existing) && existing.Trim().Length >= 15)
                        continue;
                }

                var res = await RecognizePageAsync(session, pageIdx, languageTag, dpi, ct);
                ocrPages.Add(res);
                totalWords += res.Words.Count;

                if (!string.IsNullOrWhiteSpace(res.FullText))
                {
                    if (targets.Count > 1) combined.AppendLine($"--- Page {res.PageNumber} ---");
                    combined.AppendLine(res.FullText.Trim());
                    combined.AppendLine();
                }
            }
        }

        var fullSrc = Path.GetFullPath(sourcePdfPath);
        var fullDst = Path.GetFullPath(destinationPdfPath);
        var dstDir = Path.GetDirectoryName(fullDst);
        if (!string.IsNullOrEmpty(dstDir))
            Directory.CreateDirectory(dstDir);

        if (totalWords == 0)
        {
            if (!string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase))
                File.Copy(fullSrc, fullDst, overwrite: true);
            return new SearchablePdfOcrResult(ocrPages.Count, 0, combined.ToString().Trim());
        }

        var tempOut = Path.Combine(dstDir ?? Path.GetTempPath(), $".winpdf_ocr_{Guid.NewGuid():N}.tmp");
        try
        {
            await Task.Run(() =>
            {
                using var doc = PdfAnnotationSaver.OpenForModify(fullSrc, password);
                // Transparent brush embeds real PDF text glyphs into the content stream without obscuring the scan
                var invisibleBrush = new XSolidBrush(XColor.FromArgb(0, 0, 0, 0));
                var fontCache = new Dictionary<double, XFont>();

                foreach (var pageRes in ocrPages)
                {
                    ct.ThrowIfCancellationRequested();
                    if ((uint)pageRes.PageIndex >= (uint)doc.PageCount || pageRes.Words.Count == 0) continue;

                    var page = doc.Pages[pageRes.PageIndex];
                    var pageW = page.Width.Point;
                    var pageH = page.Height.Point;

                    using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);

                    foreach (var word in pageRes.Words)
                    {
                        if (string.IsNullOrWhiteSpace(word.Text)) continue;
                        var x = word.Bounds.X * pageW;
                        var y = word.Bounds.Y * pageH;
                        var boxH = Math.Max(6.0, word.Bounds.Height * pageH);
                        var fontSize = Math.Round(Math.Clamp(boxH * 0.85, 5.0, 72.0), 1);
                        if (!fontCache.TryGetValue(fontSize, out var font))
                        {
                            font = new XFont("Arial", fontSize, XFontStyleEx.Regular);
                            fontCache[fontSize] = font;
                        }

                        // Include trailing space so PDFium word boundaries and search snippets read cleanly
                        var textWithSpace = word.Text + " ";
                        gfx.DrawString(textWithSpace, font, invisibleBrush, new XPoint(x, y + boxH * 0.82));
                    }
                }

                PdfMetadataHelper.SaveBranded(doc, tempOut);
            }, ct);

            File.Move(tempOut, fullDst, overwrite: true);
            return new SearchablePdfOcrResult(ocrPages.Count, totalWords, combined.ToString().Trim());
        }
        catch
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            throw;
        }
    }

    private static OcrPageResult BuildPageResult(int pageIndex, OcrResult ocrResult, int pixelWidth, int pixelHeight)
    {
        var words = new List<OcrWordBox>();
        var wDen = Math.Max(1.0, pixelWidth);
        var hDen = Math.Max(1.0, pixelHeight);

        foreach (var line in ocrResult.Lines)
        {
            foreach (var word in line.Words)
            {
                var r = word.BoundingRect;
                var nx = Math.Clamp(r.X / wDen, 0, 1);
                var ny = Math.Clamp(r.Y / hDen, 0, 1);
                var nw = Math.Clamp(r.Width / wDen, 0, 1 - nx);
                var nh = Math.Clamp(r.Height / hDen, 0, 1 - ny);
                words.Add(new OcrWordBox(word.Text, new PdfNormalizedRect(nx, ny, nw, nh)));
            }
        }

        return new OcrPageResult(pageIndex, FormatOcrLines(ocrResult), words);
    }

    private static string FormatOcrLines(OcrResult ocrResult)
    {
        if (ocrResult.Lines.Count == 0)
            return ocrResult.Text?.Trim() ?? string.Empty;

        var sb = new StringBuilder();
        foreach (var line in ocrResult.Lines)
        {
            var text = line.Text?.Trim();
            if (!string.IsNullOrEmpty(text))
                sb.AppendLine(text);
        }
        return sb.ToString().Trim();
    }
}
