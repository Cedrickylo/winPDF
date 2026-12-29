using System.Security.Cryptography;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PdfSharp.Pdf.Security;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;

namespace WinPdf.Core.Services;

public sealed record WatermarkOptions(
    string Text,
    double FontSize = 48,
    double Opacity = 0.22,
    double RotationDegrees = -40,
    uint ColorArgb = 0xFF606060);

public enum PageNumberPosition
{
    BottomCenter = 0,
    BottomRight = 1,
    BottomLeft = 2,
    TopCenter = 3,
    TopRight = 4,
    TopLeft = 5
}

public enum PageNumberFormat
{
    NumberOnly = 0,       // 1
    NumberOfTotal = 1,    // 1 / 12
    PageNumberOfTotal = 2 // Page 1 of 12
}

public sealed record PageNumberOptions(
    PageNumberPosition Position = PageNumberPosition.BottomCenter,
    PageNumberFormat Format = PageNumberFormat.NumberOfTotal,
    int StartNumber = 1,
    double FontSize = 10.5);

public sealed record HeaderFooterOptions(
    string HeaderLeft = "",
    string HeaderCenter = "",
    string HeaderRight = "",
    string FooterLeft = "",
    string FooterCenter = "",
    string FooterRight = "",
    double FontSize = 9.5);

public sealed record PdfAttachmentEntry(
    string FileName,
    long SizeBytes,
    int? PageIndex)
{
    public string SizeDisplay =>
        SizeBytes >= 1024 * 1024 ? $"{SizeBytes / (1024.0 * 1024.0):F2} MB" :
        SizeBytes >= 1024 ? $"{SizeBytes / 1024.0:F1} KB" :
        $"{SizeBytes} B";

    public string LocationDisplay => PageIndex is int p ? $"Page {p + 1} · {SizeDisplay}" : $"Document · {SizeDisplay}";
}

/// <summary>
/// Offline document-level Edit &amp; Protect operations: Watermark, Page Numbers, Header &amp; Footer,
/// File Attachments, and Password Encrypt / Unlock.
/// </summary>
public static class PdfDocumentEditService
{
    static PdfDocumentEditService()
    {
        GlobalFontSettings.UseWindowsFontsUnderWindows = true;
    }

    public static Task ApplyWatermarkAsync(
        string sourceFilePath,
        string destinationFilePath,
        WatermarkOptions options,
        CancellationToken ct = default,
        string? password = null)
    {
        return RunModifyAsync(sourceFilePath, destinationFilePath, password, doc =>
        {
            if (string.IsNullOrWhiteSpace(options.Text)) return;
            var font = new XFont("Arial", Math.Clamp(options.FontSize, 12, 120), XFontStyleEx.Bold);
            var alpha = (int)Math.Clamp(options.Opacity * 255, 16, 255);
            var color = XColor.FromArgb(
                alpha,
                (int)((options.ColorArgb >> 16) & 0xFF),
                (int)((options.ColorArgb >> 8) & 0xFF),
                (int)(options.ColorArgb & 0xFF));
            var brush = new XSolidBrush(color);

            foreach (var page in doc.Pages)
            {
                ct.ThrowIfCancellationRequested();
                var transform = new PdfPageCoordinateTransform(page);
                using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
                var state = gfx.Save();
                transform.ApplyVisualTransform(gfx);
                gfx.TranslateTransform(transform.VisualWidth * 0.5, transform.VisualHeight * 0.5);
                gfx.RotateTransform(options.RotationDegrees);
                gfx.DrawString(options.Text.Trim(), font, brush, new XPoint(0, 0), XStringFormats.Center);
                gfx.Restore(state);
            }
        }, ct);
    }

    public static Task ApplyPageNumbersAsync(
        string sourceFilePath,
        string destinationFilePath,
        PageNumberOptions options,
        CancellationToken ct = default,
        string? password = null)
    {
        return RunModifyAsync(sourceFilePath, destinationFilePath, password, doc =>
        {
            var font = new XFont("Arial", Math.Clamp(options.FontSize, 7, 24), XFontStyleEx.Regular);
            var brush = new XSolidBrush(XColor.FromArgb(220, 48, 48, 48));
            var total = doc.PageCount;
            const double marginX = 36.0;
            const double marginY = 24.0;

            for (var i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                var page = doc.Pages[i];
                var num = options.StartNumber + i;
                var label = options.Format switch
                {
                    PageNumberFormat.NumberOnly => num.ToString(),
                    PageNumberFormat.PageNumberOfTotal => $"Page {num} of {options.StartNumber + total - 1}",
                    _ => $"{num} / {options.StartNumber + total - 1}"
                };

                var transform = new PdfPageCoordinateTransform(page);
                using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
                transform.ApplyVisualTransform(gfx);
                var w = transform.VisualWidth;
                var h = transform.VisualHeight;

                var (rect, fmt) = options.Position switch
                {
                    PageNumberPosition.TopLeft => (new XRect(marginX, marginY, w - marginX * 2, 20), XStringFormats.TopLeft),
                    PageNumberPosition.TopCenter => (new XRect(marginX, marginY, w - marginX * 2, 20), XStringFormats.TopCenter),
                    PageNumberPosition.TopRight => (new XRect(marginX, marginY, w - marginX * 2, 20), XStringFormats.TopRight),
                    PageNumberPosition.BottomLeft => (new XRect(marginX, h - marginY - 16, w - marginX * 2, 20), XStringFormats.BottomLeft),
                    PageNumberPosition.BottomRight => (new XRect(marginX, h - marginY - 16, w - marginX * 2, 20), XStringFormats.BottomRight),
                    _ => (new XRect(marginX, h - marginY - 16, w - marginX * 2, 20), XStringFormats.BottomCenter)
                };

                gfx.DrawString(label, font, brush, rect, fmt);
            }
        }, ct);
    }

    public static Task ApplyHeaderFooterAsync(
        string sourceFilePath,
        string destinationFilePath,
        HeaderFooterOptions options,
        CancellationToken ct = default,
        string? password = null)
    {
        return RunModifyAsync(sourceFilePath, destinationFilePath, password, doc =>
        {
            var font = new XFont("Arial", Math.Clamp(options.FontSize, 7, 22), XFontStyleEx.Regular);
            var brush = new XSolidBrush(XColor.FromArgb(220, 48, 48, 48));
            var total = doc.PageCount;
            const double marginX = 36.0;
            const double marginY = 22.0;

            for (var i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                var page = doc.Pages[i];
                var transform = new PdfPageCoordinateTransform(page);
                var w = transform.VisualWidth;
                var h = transform.VisualHeight;
                var headerRect = new XRect(marginX, marginY, w - marginX * 2, 20);
                var footerRect = new XRect(marginX, h - marginY - 16, w - marginX * 2, 20);

                string Expand(string s) => s
                    .Replace("{page}", (i + 1).ToString(), StringComparison.OrdinalIgnoreCase)
                    .Replace("{total}", total.ToString(), StringComparison.OrdinalIgnoreCase)
                    .Replace("{date}", DateTime.Now.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase);

                using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
                transform.ApplyVisualTransform(gfx);

                if (!string.IsNullOrWhiteSpace(options.HeaderLeft))
                    gfx.DrawString(Expand(options.HeaderLeft), font, brush, headerRect, XStringFormats.TopLeft);
                if (!string.IsNullOrWhiteSpace(options.HeaderCenter))
                    gfx.DrawString(Expand(options.HeaderCenter), font, brush, headerRect, XStringFormats.TopCenter);
                if (!string.IsNullOrWhiteSpace(options.HeaderRight))
                    gfx.DrawString(Expand(options.HeaderRight), font, brush, headerRect, XStringFormats.TopRight);

                if (!string.IsNullOrWhiteSpace(options.FooterLeft))
                    gfx.DrawString(Expand(options.FooterLeft), font, brush, footerRect, XStringFormats.BottomLeft);
                if (!string.IsNullOrWhiteSpace(options.FooterCenter))
                    gfx.DrawString(Expand(options.FooterCenter), font, brush, footerRect, XStringFormats.BottomCenter);
                if (!string.IsNullOrWhiteSpace(options.FooterRight))
                    gfx.DrawString(Expand(options.FooterRight), font, brush, footerRect, XStringFormats.BottomRight);
            }
        }, ct);
    }

    public static Task AttachFilesToDocumentAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyList<string> attachmentFilePaths,
        CancellationToken ct = default,
        string? password = null)
    {
        return RunModifyAsync(sourceFilePath, destinationFilePath, password, doc =>
        {
            if (doc.PageCount == 0 || attachmentFilePaths.Count == 0) return;
            foreach (var path in attachmentFilePaths)
            {
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    EmbedFileSpecOnly(doc, path);
            }
        }, ct);
    }

    public static Task PlaceAttachmentPinAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyList<string> attachmentFileNames,
        int pageIndex,
        double normX,
        double normY,
        CancellationToken ct = default,
        string? password = null)
    {
        return RunModifyAsync(sourceFilePath, destinationFilePath, password, doc =>
        {
            if (doc.PageCount == 0 || attachmentFileNames.Count == 0) return;
            var targetPage = doc.Pages[Math.Clamp(pageIndex, 0, doc.PageCount - 1)];
            var transform = new PdfPageCoordinateTransform(targetPage);
            var namesDict = ResolveDict(doc.Internals.Catalog.Elements["/Names"]);
            var efTree = ResolveDict(namesDict?.Elements["/EmbeddedFiles"]);

            var offsetIndex = 0;
            foreach (var fileName in attachmentFileNames)
            {
                ct.ThrowIfCancellationRequested();
                var fileSpecRef = FindFileSpecReference(efTree, fileName);
                if (fileSpecRef is null) continue;

                // Remove any prior page pin for this same attachment so re-pinning moves it cleanly
                for (var p = 0; p < doc.PageCount; p++)
                {
                    var existingAnnots = ResolveArray(doc.Pages[p].Elements["/Annots"]);
                    if (existingAnnots is null) continue;
                    for (var i = existingAnnots.Elements.Count - 1; i >= 0; i--)
                    {
                        var dict = ResolveDict(existingAnnots.Elements[i]);
                        if (dict is null || dict.Elements.GetName("/Subtype") != "/FileAttachment") continue;
                        var fs = ResolveDict(dict.Elements["/FS"]);
                        if (fs is not null && TryReadFileSpecInfo(fs, out var existingName, out _) &&
                            string.Equals(existingName, fileName, StringComparison.OrdinalIgnoreCase))
                        {
                            existingAnnots.Elements.RemoveAt(i);
                        }
                    }
                }

                var cx = Math.Clamp(normX + offsetIndex * 0.042, 0.02, 0.94);
                var cy = Math.Clamp(normY, 0.02, 0.94);
                var pinRect = transform.VisualNormalizedRectToPdfRectangle(
                    new PdfNormalizedRect(cx, cy, 22.0 / transform.VisualWidth, 22.0 / transform.VisualHeight),
                    minVisualWidthPt: 22.0,
                    minVisualHeightPt: 22.0);

                var annot = new PdfDictionary(doc);
                annot.Elements["/Type"] = new PdfName("/Annot");
                annot.Elements["/Subtype"] = new PdfName("/FileAttachment");
                annot.Elements["/Rect"] = pinRect;
                annot.Elements["/Name"] = new PdfName("/Paperclip");
                annot.Elements["/Contents"] = new PdfString($"Attached file: {fileName}", PdfStringEncoding.Unicode);
                annot.Elements["/T"] = new PdfString(Environment.UserName, PdfStringEncoding.Unicode);
                annot.Elements["/FS"] = fileSpecRef;
                doc.Internals.AddObject(annot);

                var annotsArray = ResolveArray(targetPage.Elements["/Annots"]);
                if (annotsArray is null)
                {
                    annotsArray = new PdfArray(doc);
                    targetPage.Elements["/Annots"] = annotsArray;
                }
                annotsArray.Elements.Add(annot.Reference!);
                offsetIndex++;
            }
        }, ct);
    }

    public static Task AttachFileAsync(
        string sourceFilePath,
        string destinationFilePath,
        string attachmentFilePath,
        int pageIndex,
        PdfNormalizedRect normRect,
        CancellationToken ct = default,
        string? password = null)
    {
        return RunModifyAsync(sourceFilePath, destinationFilePath, password, doc =>
        {
            if (doc.PageCount == 0) return;
            var targetPage = doc.Pages[Math.Clamp(pageIndex, 0, doc.PageCount - 1)];
            EmbedFileAttachmentIntoDoc(doc, targetPage, attachmentFilePath, normRect);
        }, ct);
    }

    private static PdfReference EmbedFileSpecOnly(PdfDocument doc, string attachmentFilePath)
    {
        if (!File.Exists(attachmentFilePath))
            throw new FileNotFoundException("Attachment file not found.", attachmentFilePath);

        byte[] bytes;
        using (var fs = new FileStream(attachmentFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var ms = new MemoryStream())
        {
            fs.CopyTo(ms);
            bytes = ms.ToArray();
        }

        var fileName = Path.GetFileName(attachmentFilePath);
        var asciiName = ToAsciiFallback(fileName);

        var paramsDict = new PdfDictionary(doc);
        paramsDict.Elements["/Size"] = new PdfInteger(bytes.Length);

        var efStream = new PdfDictionary(doc);
        efStream.Elements["/Type"] = new PdfName("/EmbeddedFile");
        efStream.Elements["/Subtype"] = new PdfName("/application#2Foctet-stream");
        efStream.Elements["/Params"] = paramsDict;
        efStream.CreateStream(bytes);
        doc.Internals.AddObject(efStream);

        var efDict = new PdfDictionary(doc);
        efDict.Elements["/F"] = efStream.Reference!;
        efDict.Elements["/UF"] = efStream.Reference!;

        var fileSpec = new PdfDictionary(doc);
        fileSpec.Elements["/Type"] = new PdfName("/Filespec");
        fileSpec.Elements["/F"] = new PdfString(asciiName);
        fileSpec.Elements["/UF"] = new PdfString(fileName, PdfStringEncoding.Unicode);
        fileSpec.Elements["/EF"] = efDict;
        doc.Internals.AddObject(fileSpec);

        var catalog = doc.Internals.Catalog;
        var namesDict = ResolveDict(catalog.Elements["/Names"]);
        if (namesDict is null)
        {
            namesDict = new PdfDictionary(doc);
            doc.Internals.AddObject(namesDict);
            catalog.Elements["/Names"] = namesDict.Reference!;
        }

        var embeddedFilesDict = ResolveDict(namesDict.Elements["/EmbeddedFiles"]);
        if (embeddedFilesDict is null)
        {
            embeddedFilesDict = new PdfDictionary(doc);
            doc.Internals.AddObject(embeddedFilesDict);
            namesDict.Elements["/EmbeddedFiles"] = embeddedFilesDict.Reference!;
        }

        var namesArray = ResolveArray(embeddedFilesDict.Elements["/Names"]);
        if (namesArray is null)
        {
            namesArray = new PdfArray(doc);
            embeddedFilesDict.Elements["/Names"] = namesArray;
        }
        namesArray.Elements.Add(new PdfString(fileName, PdfStringEncoding.Unicode));
        namesArray.Elements.Add(fileSpec.Reference!);

        return fileSpec.Reference!;
    }

    private static PdfReference? FindFileSpecReference(PdfDictionary? node, string targetName)
    {
        if (node is null) return null;
        var namesArr = ResolveArray(node.Elements["/Names"]);
        if (namesArr is not null)
        {
            for (var i = 0; i + 1 < namesArr.Elements.Count; i += 2)
            {
                var fsRef = namesArr.Elements[i + 1] as PdfReference;
                var fs = ResolveDict(namesArr.Elements[i + 1]);
                if (fs is not null && TryReadFileSpecInfo(fs, out var name, out _) &&
                    string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase))
                {
                    return fsRef ?? fs.Reference;
                }
            }
        }

        var kids = ResolveArray(node.Elements["/Kids"]);
        if (kids is not null)
        {
            foreach (var kid in kids.Elements)
            {
                var found = FindFileSpecReference(ResolveDict(kid), targetName);
                if (found is not null) return found;
            }
        }
        return null;
    }

    internal static void EmbedFileAttachmentIntoDoc(
        PdfDocument doc,
        PdfPage targetPage,
        string attachmentFilePath,
        PdfNormalizedRect normRect)
    {
        var fileSpecRef = EmbedFileSpecOnly(doc, attachmentFilePath);
        var fileName = Path.GetFileName(attachmentFilePath);

        var transform = new PdfPageCoordinateTransform(targetPage);
        var pinRect = transform.VisualNormalizedRectToPdfRectangle(normRect, minVisualWidthPt: 20.0, minVisualHeightPt: 20.0);

        var annot = new PdfDictionary(doc);
        annot.Elements["/Type"] = new PdfName("/Annot");
        annot.Elements["/Subtype"] = new PdfName("/FileAttachment");
        annot.Elements["/Rect"] = pinRect;
        annot.Elements["/Name"] = new PdfName("/Paperclip");
        annot.Elements["/Contents"] = new PdfString($"Attached file: {fileName}", PdfStringEncoding.Unicode);
        annot.Elements["/T"] = new PdfString(Environment.UserName, PdfStringEncoding.Unicode);
        annot.Elements["/FS"] = fileSpecRef;
        doc.Internals.AddObject(annot);

        var annotsArray = ResolveArray(targetPage.Elements["/Annots"]);
        if (annotsArray is null)
        {
            annotsArray = new PdfArray(doc);
            targetPage.Elements["/Annots"] = annotsArray;
        }
        annotsArray.Elements.Add(annot.Reference!);
    }

    public static Task<IReadOnlyList<PdfAttachmentEntry>> ListAttachmentsAsync(
        string filePath,
        string? password = null,
        CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<PdfAttachmentEntry>>(() =>
        {
            var results = new List<PdfAttachmentEntry>();
            if (!File.Exists(filePath)) return results;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var doc = string.IsNullOrEmpty(password)
                ? PdfReader.Open(filePath, PdfDocumentOpenMode.Import)
                : PdfReader.Open(filePath, password, PdfDocumentOpenMode.Import);

            // 1. Page-level /FileAttachment annotations
            for (var p = 0; p < doc.PageCount; p++)
            {
                ct.ThrowIfCancellationRequested();
                var annots = ResolveArray(doc.Pages[p].Elements["/Annots"]);
                if (annots is null) continue;

                foreach (var el in annots.Elements)
                {
                    var dict = ResolveDict(el);
                    if (dict is null || dict.Elements.GetName("/Subtype") != "/FileAttachment") continue;
                    var fs = ResolveDict(dict.Elements["/FS"]);
                    if (fs is null) continue;
                    if (TryReadFileSpecInfo(fs, out var name, out var size) && seen.Add(name))
                    {
                        results.Add(new PdfAttachmentEntry(name, size, p));
                    }
                }
            }

            // 2. Document-level /Names -> /EmbeddedFiles
            var namesDict = ResolveDict(doc.Internals.Catalog.Elements["/Names"]);
            var efTree = ResolveDict(namesDict?.Elements["/EmbeddedFiles"]);
            CollectEmbeddedFileTreeEntries(efTree, seen, results);

            return results;
        }, ct);
    }

    public static Task ExtractAttachmentAsync(
        string pdfFilePath,
        string attachmentFileName,
        string destinationFilePath,
        string? password = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var doc = string.IsNullOrEmpty(password)
                ? PdfReader.Open(pdfFilePath, PdfDocumentOpenMode.Import)
                : PdfReader.Open(pdfFilePath, password, PdfDocumentOpenMode.Import);

            byte[]? payload = null;

            // Search page-level /FileAttachment annotations first
            for (var p = 0; p < doc.PageCount && payload is null; p++)
            {
                var annots = ResolveArray(doc.Pages[p].Elements["/Annots"]);
                if (annots is null) continue;
                foreach (var el in annots.Elements)
                {
                    var dict = ResolveDict(el);
                    if (dict is null || dict.Elements.GetName("/Subtype") != "/FileAttachment") continue;
                    var fs = ResolveDict(dict.Elements["/FS"]);
                    if (fs is not null && TryReadFileSpecBytes(fs, attachmentFileName, out payload))
                        break;
                }
            }

            // Search document-level /Names -> /EmbeddedFiles
            if (payload is null)
            {
                var namesDict = ResolveDict(doc.Internals.Catalog.Elements["/Names"]);
                var efTree = ResolveDict(namesDict?.Elements["/EmbeddedFiles"]);
                payload = FindEmbeddedFileTreeBytes(efTree, attachmentFileName);
            }

            if (payload is null)
                throw new FileNotFoundException($"Attachment '{attachmentFileName}' was not found in this PDF.");

            File.WriteAllBytes(destinationFilePath, payload);
        }, ct);
    }

    public static Task RemoveAttachmentPinAsync(
        string sourceFilePath,
        string destinationFilePath,
        string attachmentFileName,
        string? password = null,
        CancellationToken ct = default)
    {
        return RunModifyAsync(sourceFilePath, destinationFilePath, password, doc =>
        {
            for (var p = 0; p < doc.PageCount; p++)
            {
                var annots = ResolveArray(doc.Pages[p].Elements["/Annots"]);
                if (annots is null) continue;
                for (var i = annots.Elements.Count - 1; i >= 0; i--)
                {
                    var dict = ResolveDict(annots.Elements[i]);
                    if (dict is null || dict.Elements.GetName("/Subtype") != "/FileAttachment") continue;
                    var fs = ResolveDict(dict.Elements["/FS"]);
                    if (fs is not null && TryReadFileSpecInfo(fs, out var name, out _) &&
                        string.Equals(name, attachmentFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        annots.Elements.RemoveAt(i);
                    }
                }
            }
        }, ct);
    }

    public static Task RemoveAttachmentAsync(
        string sourceFilePath,
        string destinationFilePath,
        string attachmentFileName,
        string? password = null,
        CancellationToken ct = default)
    {
        return RunModifyAsync(sourceFilePath, destinationFilePath, password, doc =>
        {
            // 1. Remove matching page-level /FileAttachment annotations
            for (var p = 0; p < doc.PageCount; p++)
            {
                var annots = ResolveArray(doc.Pages[p].Elements["/Annots"]);
                if (annots is null) continue;
                for (var i = annots.Elements.Count - 1; i >= 0; i--)
                {
                    var dict = ResolveDict(annots.Elements[i]);
                    if (dict is null || dict.Elements.GetName("/Subtype") != "/FileAttachment") continue;
                    var fs = ResolveDict(dict.Elements["/FS"]);
                    if (fs is not null && TryReadFileSpecInfo(fs, out var name, out _) &&
                        string.Equals(name, attachmentFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        annots.Elements.RemoveAt(i);
                    }
                }
            }

            // 2. Remove matching document-level /Names -> /EmbeddedFiles entries
            var namesDict = ResolveDict(doc.Internals.Catalog.Elements["/Names"]);
            var efTree = ResolveDict(namesDict?.Elements["/EmbeddedFiles"]);
            var namesArr = ResolveArray(efTree?.Elements["/Names"]);
            if (namesArr is not null)
            {
                for (var i = namesArr.Elements.Count - 2; i >= 0; i -= 2)
                {
                    var keyName = (namesArr.Elements[i] as PdfString)?.Value;
                    var fs = ResolveDict(namesArr.Elements[i + 1]);
                    var specName = fs is not null && TryReadFileSpecInfo(fs, out var n, out _) ? n : keyName;
                    if (string.Equals(specName, attachmentFileName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(keyName, attachmentFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        namesArr.Elements.RemoveAt(i + 1);
                        namesArr.Elements.RemoveAt(i);
                    }
                }
            }
        }, ct);
    }

    private static PdfDictionary? ResolveDict(PdfItem? item) =>
        item is PdfReference r ? r.Value as PdfDictionary : item as PdfDictionary;

    private static PdfArray? ResolveArray(PdfItem? item) =>
        item is PdfReference r ? r.Value as PdfArray : item as PdfArray;

    private static string ToAsciiFallback(string name)
    {
        var chars = name.Select(c => c >= 32 && c <= 126 ? c : '_').ToArray();
        return new string(chars);
    }

    private static bool TryReadFileSpecInfo(PdfDictionary fileSpec, out string fileName, out long sizeBytes)
    {
        fileName = (fileSpec.Elements["/UF"] as PdfString)?.Value
            ?? (fileSpec.Elements["/F"] as PdfString)?.Value
            ?? string.Empty;
        sizeBytes = 0;
        if (string.IsNullOrWhiteSpace(fileName)) return false;

        var ef = ResolveDict(fileSpec.Elements["/EF"]);
        var streamDict = ResolveDict(ef?.Elements["/UF"]) ?? ResolveDict(ef?.Elements["/F"]);
        if (streamDict?.Stream is { } stream)
        {
            sizeBytes = stream.UnfilteredValue?.Length ?? stream.Length;
        }
        return true;
    }

    private static bool TryReadFileSpecBytes(PdfDictionary fileSpec, string targetName, out byte[]? bytes)
    {
        bytes = null;
        if (!TryReadFileSpecInfo(fileSpec, out var name, out _) ||
            !string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase))
            return false;

        var ef = ResolveDict(fileSpec.Elements["/EF"]);
        var streamDict = ResolveDict(ef?.Elements["/UF"]) ?? ResolveDict(ef?.Elements["/F"]);
        if (streamDict?.Stream is { } stream)
        {
            bytes = stream.UnfilteredValue ?? stream.Value;
            return bytes is not null;
        }
        return false;
    }

    private static void CollectEmbeddedFileTreeEntries(PdfDictionary? node, HashSet<string> seen, List<PdfAttachmentEntry> results)
    {
        if (node is null) return;
        var namesArr = ResolveArray(node.Elements["/Names"]);
        if (namesArr is not null)
        {
            for (var i = 0; i + 1 < namesArr.Elements.Count; i += 2)
            {
                var fs = ResolveDict(namesArr.Elements[i + 1]);
                if (fs is not null && TryReadFileSpecInfo(fs, out var name, out var size) && seen.Add(name))
                    results.Add(new PdfAttachmentEntry(name, size, null));
            }
        }

        var kids = ResolveArray(node.Elements["/Kids"]);
        if (kids is not null)
        {
            foreach (var kid in kids.Elements)
                CollectEmbeddedFileTreeEntries(ResolveDict(kid), seen, results);
        }
    }

    private static byte[]? FindEmbeddedFileTreeBytes(PdfDictionary? node, string targetName)
    {
        if (node is null) return null;
        var namesArr = ResolveArray(node.Elements["/Names"]);
        if (namesArr is not null)
        {
            for (var i = 0; i + 1 < namesArr.Elements.Count; i += 2)
            {
                var fs = ResolveDict(namesArr.Elements[i + 1]);
                if (fs is not null && TryReadFileSpecBytes(fs, targetName, out var bytes))
                    return bytes;
            }
        }

        var kids = ResolveArray(node.Elements["/Kids"]);
        if (kids is not null)
        {
            foreach (var kid in kids.Elements)
            {
                var found = FindEmbeddedFileTreeBytes(ResolveDict(kid), targetName);
                if (found is not null) return found;
            }
        }
        return null;
    }

    /// <summary>
    /// Indicates whether PDFsharp supports AES-256 (PDF 2.0, V=5) encryption.
    /// </summary>
    public static bool IsAes256Supported => true;

    /// <summary>
    /// Generates a cryptographically strong password suitable for PDF owner/permissions locking.
    /// </summary>
    public static string GenerateStrongPassword(int length = 24)
    {
        if (length < 16) length = 16;

        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string symbols = "!@#$%^&*-_=+";
        const string all = upper + lower + digits + symbols;

        var chars = new char[length];
        chars[0] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
        chars[1] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
        chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        chars[3] = symbols[RandomNumberGenerator.GetInt32(symbols.Length)];

        for (var i = 4; i < length; i++)
            chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];

        // Fisher-Yates shuffle using CSPRNG
        for (var i = length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars);
    }

    /// <summary>
    /// Checks whether the supplied password grants owner-level access (or the document is unencrypted).
    /// Returns false if the password is wrong or only grants user-level access.
    /// </summary>
    public static Task<bool> HasOwnerAccessAsync(
        string filePath,
        string? password = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doc = string.IsNullOrEmpty(password)
                    ? PdfReader.Open(filePath, PdfDocumentOpenMode.Modify)
                    : PdfReader.Open(filePath, password, PdfDocumentOpenMode.Modify);

                return VerifyOwnerPermissionsWithPdfium(filePath, password);
            }
            catch (PdfReaderException)
            {
                return false;
            }
        }, ct);
    }

    private static bool VerifyOwnerPermissionsWithPdfium(string filePath, string? password)
    {
        try
        {
            using var session = WinPdf.Core.Rendering.PdfiumDocumentSession.Open(filePath, password);
            // In PDFium, opening an encrypted document with the owner password grants full permissions (0xFFFFFFFF),
            // whereas opening with a user password (or empty user password) returns the restricted permission flags.
            return !session.Permissions.HasAnyRestriction;
        }
        catch (PdfPasswordRequiredException)
        {
            return false;
        }
    }

    private static PdfDocument OpenForSecurityChange(string filePath, string? password)
    {
        // 1. Verify via PDFium first: catches missing/wrong passwords and user-only passwords on restricted PDFs.
        if (!VerifyOwnerPermissionsWithPdfium(filePath, password))
            throw new UnauthorizedAccessException(
                "The owner (permissions) password is required to modify or remove this PDF's security settings.");

        try
        {
            return string.IsNullOrEmpty(password)
                ? PdfReader.Open(filePath, PdfDocumentOpenMode.Modify)
                : PdfReader.Open(filePath, password, PdfDocumentOpenMode.Modify);
        }
        catch (PdfReaderException ex)
        {
            // If PDFsharp rejected Modify access due to password/owner permissions, never fall back to Import.
            if (ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("owner", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("encrypt", StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException(
                    "The owner (permissions) password is required to modify or remove this PDF's security settings.", ex);
            }

            // Unencrypted PDF with a structural quirk -> safe to fall back to OpenForModify.
            return PdfAnnotationSaver.OpenForModify(filePath, password);
        }
    }

    public static Task<PdfProtectionResult> ProtectAsync(
        string sourceFilePath,
        string destinationFilePath,
        PdfProtectionOptions options,
        CancellationToken ct = default,
        string? currentPassword = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.HasAnyProtection)
            throw new ArgumentException("At least an open password or one permission restriction must be enabled.", nameof(options));

        var ownerPassword = options.OwnerPassword;
        var autoGenerated = false;
        if (string.IsNullOrEmpty(ownerPassword))
        {
            if (!options.HasAnyRestriction && !string.IsNullOrEmpty(options.UserPassword))
            {
                ownerPassword = options.UserPassword;
            }
            else
            {
                ownerPassword = GenerateStrongPassword(24);
                autoGenerated = true;
            }
        }

        var appliedEncryption = options.Encryption == PdfEncryptionAlgorithm.Aes128
            ? PdfEncryptionAlgorithm.Aes128
            : PdfEncryptionAlgorithm.Aes256;

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var tempOut = Path.Combine(
                Path.GetDirectoryName(destinationFilePath) ?? Path.GetTempPath(),
                $".winpdf_protect_{Guid.NewGuid():N}.tmp");

            try
            {
                using (var doc = OpenForSecurityChange(sourceFilePath, currentPassword))
                {
                    var sec = doc.SecuritySettings;
                    var handler = doc.SecurityHandler;

                    if (appliedEncryption == PdfEncryptionAlgorithm.Aes256)
                        handler.SetEncryptionToV5(encryptMetadata: true);
                    else
                        handler.SetEncryptionToV4UsingAES(encryptMetadata: true);

                    sec.UserPassword = options.UserPassword ?? string.Empty;
                    sec.OwnerPassword = ownerPassword;
                    sec.PermitPrint = options.PrintPermission != PdfPrintPermission.None;
                    sec.PermitFullQualityPrint = options.PrintPermission == PdfPrintPermission.HighQuality;
                    sec.PermitModifyDocument = options.AllowModify;
                    sec.PermitExtractContent = options.AllowCopyOrExtract;
                    sec.PermitAnnotations = options.AllowAnnotateAndFillForms;
                    sec.PermitFormsFill = options.AllowAnnotateAndFillForms;
                    sec.PermitAssembleDocument = options.AllowAssemble;

                    doc.Save(tempOut);
                }

                File.Move(tempOut, destinationFilePath, overwrite: true);
                return new PdfProtectionResult(ownerPassword, autoGenerated, appliedEncryption);
            }
            catch
            {
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                throw;
            }
        }, ct);
    }

    public static Task ProtectWithPasswordAsync(
        string sourceFilePath,
        string destinationFilePath,
        string userPassword,
        string? ownerPassword = null,
        CancellationToken ct = default,
        string? currentPassword = null)
    {
        var options = new PdfProtectionOptions(
            UserPassword: userPassword,
            OwnerPassword: string.IsNullOrWhiteSpace(ownerPassword) ? userPassword : ownerPassword,
            PrintPermission: PdfPrintPermission.HighQuality,
            AllowModify: false,
            AllowCopyOrExtract: false,
            AllowAnnotateAndFillForms: true,
            AllowAssemble: false,
            Encryption: PdfEncryptionAlgorithm.Auto);

        return ProtectAsync(sourceFilePath, destinationFilePath, options, ct, currentPassword);
    }

    public static Task<PdfUnlockResult> RemoveProtectionAsync(
        string sourceFilePath,
        string destinationFilePath,
        string? currentPassword,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var tempOut = Path.Combine(
                Path.GetDirectoryName(destinationFilePath) ?? Path.GetTempPath(),
                $".winpdf_unlock_{Guid.NewGuid():N}.tmp");

            try
            {
                // Verify owner access first (never allow unlocking without owner password).
                using var doc = OpenForSecurityChange(sourceFilePath, currentPassword);

                // 1. Primary path: decrypt in place to preserve AcroForm fields, bookmarks/outlines, attachments, and metadata.
                try
                {
                    doc.SecurityHandler.SetEncryptionToNoneAndResetPasswords();

                    doc.Save(tempOut);
                    File.Move(tempOut, destinationFilePath, overwrite: true);
                    return new PdfUnlockResult(UsedPageCopyFallback: false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Fallback to page-copy rebuild only if in-place save fails structurally (owner access already verified above).
                    try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                }

                using (var input = string.IsNullOrEmpty(currentPassword)
                    ? PdfReader.Open(sourceFilePath, PdfDocumentOpenMode.Import)
                    : PdfReader.Open(sourceFilePath, currentPassword, PdfDocumentOpenMode.Import))
                using (var output = new PdfDocument())
                {
                    output.Info.Title = input.Info.Title;
                    output.Info.Author = input.Info.Author;
                    output.Info.Subject = input.Info.Subject;
                    output.Info.Keywords = input.Info.Keywords;
                    output.Info.Creator = input.Info.Creator;
                    for (var i = 0; i < input.PageCount; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        output.AddPage(input.Pages[i]);
                    }
                    output.Save(tempOut);
                }

                File.Move(tempOut, destinationFilePath, overwrite: true);
                return new PdfUnlockResult(UsedPageCopyFallback: true);
            }
            catch
            {
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                throw;
            }
        }, ct);
    }

    public static Task RemovePasswordAsync(
        string sourceFilePath,
        string destinationFilePath,
        string? currentPassword,
        CancellationToken ct = default)
        => RemoveProtectionAsync(sourceFilePath, destinationFilePath, currentPassword, ct);

    private static Task RunModifyAsync(
        string sourceFilePath,
        string destinationFilePath,
        string? password,
        Action<PdfDocument> mutate,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var tempOut = Path.Combine(
                Path.GetDirectoryName(destinationFilePath) ?? Path.GetTempPath(),
                $".winpdf_edit_{Guid.NewGuid():N}.tmp");

            try
            {
                using (var doc = PdfAnnotationSaver.OpenForModify(sourceFilePath, password))
                {
                    mutate(doc);
                    doc.Save(tempOut);
                }

                File.Move(tempOut, destinationFilePath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                throw;
            }
        }, ct);
    }
}
