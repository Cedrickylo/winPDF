using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using PigDoc = UglyToad.PdfPig.PdfDocument;
using PigWord = UglyToad.PdfPig.Content.Word;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace WinPdf.Core.Services;

public enum PdfImageExportFormat
{
    Png = 0,
    Jpeg = 1,
    Bmp = 2,
    Tiff = 3
}

public enum PdfTextExportFormat
{
    PlainText = 0,
    Markdown = 1,
    Html = 2,
    Xml = 3,
    Rtf = 4
}

/// <summary>
/// 100% offline PDF export engine: converts PDF documents to Word (.docx), Excel (.xlsx),
/// PowerPoint (.pptx), high-DPI Images (PNG/JPEG/BMP/TIFF), Plain Text (.txt), Markdown (.md),
/// HTML (.html), XML (.xml), and Rich Text (.rtf), with automatic Windows OCR fallback for scanned pages.
/// </summary>
public static class PdfExportService
{
    private sealed record ExtractedWord(string Text, double Left, double Right, double Top, double Bottom, double FontSize);
    private sealed record ExtractedLine(string Text, double Left, double Top, double Bottom, double AvgFontSize, List<ExtractedWord> Words);

    public static async Task ConvertPdfToDocxAsync(
        string sourcePdfPath,
        string destinationDocxPath,
        IReadOnlyList<int>? pageIndices = null,
        bool useOcrFallback = true,
        string? ocrLanguageTag = null,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        var pages = await ExtractStructuredPagesAsync(sourcePdfPath, pageIndices, useOcrFallback, ocrLanguageTag, password, progress, ct);

        await Task.Run(() =>
        {
            var fullDst = Path.GetFullPath(destinationDocxPath);
            EnsureParentDirectory(fullDst);
            var tempOut = CreateTempPath(fullDst);

            try
            {
                using (var wordDoc = WordprocessingDocument.Create(tempOut, WordprocessingDocumentType.Document))
                {
                    var mainPart = wordDoc.AddMainDocumentPart();
                    mainPart.Document = new W.Document();
                    var body = mainPart.Document.AppendChild(new W.Body());

                    for (var pIdx = 0; pIdx < pages.Count; pIdx++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var pageLines = pages[pIdx].Lines;

                        if (pIdx > 0)
                        {
                            body.AppendChild(new W.Paragraph(new W.Run(new W.Break { Type = W.BreakValues.Page })));
                        }

                        if (pageLines.Count == 0)
                        {
                            body.AppendChild(new W.Paragraph());
                            continue;
                        }

                        var medianFont = ComputeMedianFontSize(pageLines);

                        foreach (var line in pageLines)
                        {
                            var isHeading = line.AvgFontSize >= medianFont * 1.28 && line.Text.Length <= 140;
                            var halfPts = Math.Clamp((int)Math.Round(line.AvgFontSize * 2.0), 16, 56);

                            var runProps = new W.RunProperties(
                                new W.RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" },
                                new W.FontSize { Val = halfPts.ToString(CultureInfo.InvariantCulture) });
                            if (isHeading)
                                runProps.AppendChild(new W.Bold());

                            var pProps = new W.ParagraphProperties(
                                new W.SpacingBetweenLines
                                {
                                    Before = isHeading ? "160" : "0",
                                    After = isHeading ? "80" : "90",
                                    Line = "260",
                                    LineRule = W.LineSpacingRuleValues.Auto
                                });

                            var para = new W.Paragraph(
                                pProps,
                                new W.Run(runProps, new W.Text(line.Text) { Space = SpaceProcessingModeValues.Preserve }));
                            body.AppendChild(para);
                        }
                    }

                    mainPart.Document.Save();
                }

                File.Move(tempOut, fullDst, overwrite: true);
            }
            catch
            {
                TryDelete(tempOut);
                throw;
            }
        }, ct);
    }

    public static async Task ConvertPdfToXlsxAsync(
        string sourcePdfPath,
        string destinationXlsxPath,
        IReadOnlyList<int>? pageIndices = null,
        bool useOcrFallback = true,
        string? ocrLanguageTag = null,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        var pages = await ExtractStructuredPagesAsync(sourcePdfPath, pageIndices, useOcrFallback, ocrLanguageTag, password, progress, ct);

        await Task.Run(() =>
        {
            var fullDst = Path.GetFullPath(destinationXlsxPath);
            EnsureParentDirectory(fullDst);
            var tempOut = CreateTempPath(fullDst);

            try
            {
                using (var spreadsheet = SpreadsheetDocument.Create(tempOut, SpreadsheetDocumentType.Workbook))
                {
                    var wbPart = spreadsheet.AddWorkbookPart();
                    wbPart.Workbook = new S.Workbook();
                    var sheets = wbPart.Workbook.AppendChild(new S.Sheets());

                    for (var i = 0; i < pages.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var wsPart = wbPart.AddNewPart<WorksheetPart>();
                        var sheetData = new S.SheetData();
                        wsPart.Worksheet = new S.Worksheet(sheetData);

                        var sheet = new S.Sheet
                        {
                            Id = wbPart.GetIdOfPart(wsPart),
                            SheetId = (uint)(i + 1),
                            Name = $"Page {pages[i].PageNumber}"
                        };
                        sheets.AppendChild(sheet);

                        uint rowIndex = 1;
                        foreach (var line in pages[i].Lines)
                        {
                            var cells = SplitLineIntoTableCells(line);
                            var row = new S.Row { RowIndex = rowIndex };

                            for (var colIdx = 0; colIdx < cells.Count; colIdx++)
                            {
                                var val = cells[colIdx].Trim();
                                if (string.IsNullOrEmpty(val)) continue;

                                var cellRef = $"{ColumnIndexToLetters(colIdx + 1)}{rowIndex}";
                                S.Cell cell;
                                if (double.TryParse(val, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var numeric) &&
                                    !double.IsNaN(numeric) && !double.IsInfinity(numeric))
                                {
                                    cell = new S.Cell
                                    {
                                        CellReference = cellRef,
                                        DataType = S.CellValues.Number,
                                        CellValue = new S.CellValue(numeric.ToString(CultureInfo.InvariantCulture))
                                    };
                                }
                                else
                                {
                                    cell = new S.Cell
                                    {
                                        CellReference = cellRef,
                                        DataType = S.CellValues.InlineString,
                                        InlineString = new S.InlineString(new S.Text(val) { Space = SpaceProcessingModeValues.Preserve })
                                    };
                                }
                                row.AppendChild(cell);
                            }

                            if (row.HasChildren)
                            {
                                sheetData.AppendChild(row);
                                rowIndex++;
                            }
                        }

                        wsPart.Worksheet.Save();
                    }

                    wbPart.Workbook.Save();
                }

                File.Move(tempOut, fullDst, overwrite: true);
            }
            catch
            {
                TryDelete(tempOut);
                throw;
            }
        }, ct);
    }

    public static async Task ConvertPdfToPptxAsync(
        string sourcePdfPath,
        string destinationPptxPath,
        IReadOnlyList<int>? pageIndices = null,
        int dpi = 150,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        var fullDst = Path.GetFullPath(destinationPptxPath);
        EnsureParentDirectory(fullDst);
        var tempOut = CreateTempPath(fullDst);

        try
        {
            using var session = await PdfiumDocumentSession.OpenAsync(sourcePdfPath, password, ct);
            var targets = ResolvePageIndices(pageIndices, session.PageCount);
            if (targets.Count == 0)
                throw new InvalidOperationException("PDF contains no pages to export.");

            // Match presentation slide size to the first exported page's dimensions (in EMUs: 1 pt = 12700 EMU)
            var firstPage = session.Pages[targets[0]];
            var slideCx = (int)Math.Clamp(Math.Round(firstPage.WidthPoints * 12700.0), 914400, 51206400);
            var slideCy = (int)Math.Clamp(Math.Round(firstPage.HeightPoints * 12700.0), 914400, 51206400);

            var slideImages = new List<(byte[] PngBytes, double WidthPt, double HeightPt)>(targets.Count);
            for (var i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((i + 1, targets.Count));
                var pageIdx = targets[i];
                var info = session.Pages[pageIdx];
                var targetW = Math.Clamp((int)Math.Round(info.WidthPoints / 72.0 * dpi), 640, 2200);

                using var rendered = await session.RenderPageAsync(pageIdx, targetW, ReadingTheme.Light, 0, ct);
                var pngBytes = await EncodePixelsAsync(rendered.Pixels.ToArray(), rendered.PixelWidth, rendered.PixelHeight, PdfImageExportFormat.Png);
                slideImages.Add((pngBytes, info.WidthPoints, info.HeightPoints));
            }

            await Task.Run(() =>
            {
                using var pptDoc = PresentationDocument.Create(tempOut, PresentationDocumentType.Presentation);
                var presPart = pptDoc.AddPresentationPart();
                presPart.Presentation = new P.Presentation();

                var slideMasterPart = presPart.AddNewPart<SlideMasterPart>("rIdMaster1");
                var slideLayoutPart = slideMasterPart.AddNewPart<SlideLayoutPart>("rIdLayout1");
                slideLayoutPart.SlideLayout = new P.SlideLayout(
                    new P.CommonSlideData(new P.ShapeTree(
                        new P.NonVisualGroupShapeProperties(
                            new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                            new P.NonVisualGroupShapeDrawingProperties(),
                            new P.ApplicationNonVisualDrawingProperties()),
                        new P.GroupShapeProperties(new A.TransformGroup()))),
                    new P.ColorMapOverride(new A.MasterColorMapping()))
                { Type = P.SlideLayoutValues.Blank };
                slideLayoutPart.AddPart(slideMasterPart, "rIdMasterBack");

                var themePart = slideMasterPart.AddNewPart<ThemePart>("rIdTheme1");
                themePart.Theme = CreateMinimalPresentationTheme();

                slideMasterPart.SlideMaster = new P.SlideMaster(
                    new P.CommonSlideData(new P.ShapeTree(
                        new P.NonVisualGroupShapeProperties(
                            new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                            new P.NonVisualGroupShapeDrawingProperties(),
                            new P.ApplicationNonVisualDrawingProperties()),
                        new P.GroupShapeProperties(new A.TransformGroup()))),
                    new P.ColorMap
                    {
                        Background1 = A.ColorSchemeIndexValues.Light1,
                        Text1 = A.ColorSchemeIndexValues.Dark1,
                        Background2 = A.ColorSchemeIndexValues.Light2,
                        Text2 = A.ColorSchemeIndexValues.Dark2,
                        Accent1 = A.ColorSchemeIndexValues.Accent1,
                        Accent2 = A.ColorSchemeIndexValues.Accent2,
                        Accent3 = A.ColorSchemeIndexValues.Accent3,
                        Accent4 = A.ColorSchemeIndexValues.Accent4,
                        Accent5 = A.ColorSchemeIndexValues.Accent5,
                        Accent6 = A.ColorSchemeIndexValues.Accent6,
                        Hyperlink = A.ColorSchemeIndexValues.Hyperlink,
                        FollowedHyperlink = A.ColorSchemeIndexValues.FollowedHyperlink
                    },
                    new P.SlideLayoutIdList(new P.SlideLayoutId { Id = 2147483649U, RelationshipId = "rIdLayout1" }));

                var slideMasterIdList = new P.SlideMasterIdList(
                    new P.SlideMasterId { Id = 2147483648U, RelationshipId = "rIdMaster1" });
                var slideIdList = new P.SlideIdList();

                uint nextSlideId = 256U;
                for (var idx = 0; idx < slideImages.Count; idx++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (pngBytes, pw, ph) = slideImages[idx];
                    var slideRelId = $"rIdSlide{idx + 1}";
                    var slidePart = presPart.AddNewPart<SlidePart>(slideRelId);
                    slidePart.AddPart(slideLayoutPart, "rIdLayout");

                    var imgPart = slidePart.AddImagePart(ImagePartType.Png, "rIdImg1");
                    using (var ms = new MemoryStream(pngBytes, writable: false))
                        imgPart.FeedData(ms);

                    // Fit page proportionally centered inside slide canvas
                    var imgCxEmu = pw * 12700.0;
                    var imgCyEmu = ph * 12700.0;
                    var scale = Math.Min(slideCx / Math.Max(1.0, imgCxEmu), slideCy / Math.Max(1.0, imgCyEmu));
                    var drawCx = (long)Math.Round(imgCxEmu * scale);
                    var drawCy = (long)Math.Round(imgCyEmu * scale);
                    var offX = (slideCx - drawCx) / 2L;
                    var offY = (slideCy - drawCy) / 2L;

                    var picture = new P.Picture(
                        new P.NonVisualPictureProperties(
                            new P.NonVisualDrawingProperties { Id = 2U, Name = $"Page {idx + 1}" },
                            new P.NonVisualPictureDrawingProperties(new A.PictureLocks { NoChangeAspect = true }),
                            new P.ApplicationNonVisualDrawingProperties()),
                        new P.BlipFill(
                            new A.Blip { Embed = "rIdImg1" },
                            new A.Stretch(new A.FillRectangle())),
                        new P.ShapeProperties(
                            new A.Transform2D(
                                new A.Offset { X = offX, Y = offY },
                                new A.Extents { Cx = drawCx, Cy = drawCy }),
                            new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }));

                    slidePart.Slide = new P.Slide(
                        new P.CommonSlideData(new P.ShapeTree(
                            new P.NonVisualGroupShapeProperties(
                                new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                                new P.NonVisualGroupShapeDrawingProperties(),
                                new P.ApplicationNonVisualDrawingProperties()),
                            new P.GroupShapeProperties(new A.TransformGroup()),
                            picture)),
                        new P.ColorMapOverride(new A.MasterColorMapping()));
                    slidePart.Slide.Save();

                    slideIdList.AppendChild(new P.SlideId { Id = nextSlideId++, RelationshipId = slideRelId });
                }

                presPart.Presentation.Append(
                    slideMasterIdList,
                    slideIdList,
                    new P.SlideSize { Cx = slideCx, Cy = slideCy },
                    new P.NotesSize { Cx = 6858000, Cy = 9144000 });
                presPart.Presentation.Save();
            }, ct);

            File.Move(tempOut, fullDst, overwrite: true);
        }
        catch
        {
            TryDelete(tempOut);
            throw;
        }
    }

    /// <summary>
    /// Returns a non-colliding output file path in <paramref name="directory"/> by appending
    /// <c> (2)</c>, <c> (3)</c>, etc. when the target filename already exists.
    /// </summary>
    public static string GetUniqueOutputPath(string directory, string baseNameWithoutExtension, string extension)
    {
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        var candidate = Path.Combine(directory, $"{baseNameWithoutExtension}{ext}");
        if (!File.Exists(candidate))
            return candidate;

        for (var suffix = 2; suffix < 100_000; suffix++)
        {
            candidate = Path.Combine(directory, $"{baseNameWithoutExtension} ({suffix}){ext}");
            if (!File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(directory, $"{baseNameWithoutExtension}_{Guid.NewGuid():N}{ext}");
    }

    public static async Task<IReadOnlyList<string>> ConvertPdfToImagesAsync(
        string sourcePdfPath,
        string outputDirectory,
        string baseFileName,
        PdfImageExportFormat format = PdfImageExportFormat.Png,
        int dpi = 150,
        IReadOnlyList<int>? pageIndices = null,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default,
        bool grayscale = false,
        bool includeAnnotations = true,
        bool combineIntoSingleImage = false)
    {
        dpi = Math.Clamp(dpi, 36, 600);
        Directory.CreateDirectory(outputDirectory);
        var safeBase = SanitizeBaseName(baseFileName);
        var ext = format switch
        {
            PdfImageExportFormat.Jpeg => ".jpg",
            PdfImageExportFormat.Bmp => ".bmp",
            PdfImageExportFormat.Tiff => ".tif",
            _ => ".png"
        };

        var created = new List<string>();
        using var session = await PdfiumDocumentSession.OpenAsync(sourcePdfPath, password, ct);
        var targets = ResolvePageIndices(pageIndices, session.PageCount);
        if (targets.Count == 0)
            return created;

        if (combineIntoSingleImage && targets.Count > 1)
        {
            var renderedPages = new List<(byte[] Pixels, int Width, int Height)>(targets.Count);
            var effectiveDpi = dpi;
            // Cap total stitched vertical pixel height to keep memory and WIC encoders happy
            var estimatedHeight = targets.Sum(idx => (long)Math.Round(session.Pages[idx].HeightPoints / 72.0 * effectiveDpi));
            const long maxStitchedHeight = 20000L;
            if (estimatedHeight > maxStitchedHeight && estimatedHeight > 0)
                effectiveDpi = Math.Max(48, (int)(effectiveDpi * (double)maxStitchedHeight / estimatedHeight));

            for (var i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((i + 1, targets.Count));
                var pageIdx = targets[i];
                var info = session.Pages[pageIdx];
                var targetW = Math.Clamp((int)Math.Round(info.WidthPoints / 72.0 * effectiveDpi), 360, 3600);

                using var rendered = await session.RenderPageAsync(
                    pageIdx,
                    targetW,
                    ReadingTheme.Light,
                    0,
                    ct,
                    hideAnnotations: !includeAnnotations);
                var pixels = rendered.Pixels.ToArray();
                if (grayscale)
                    ApplyGrayscaleInPlace(pixels);
                renderedPages.Add((pixels, rendered.PixelWidth, rendered.PixelHeight));
            }

            const int gapPx = 8;
            var outW = renderedPages.Max(p => p.Width);
            var outH = renderedPages.Sum(p => p.Height) + gapPx * (renderedPages.Count - 1);
            var stitched = new byte[outW * outH * 4];
            Array.Fill(stitched, (byte)255); // Clean white backdrop/gutter

            var dstStride = outW * 4;
            var curY = 0;
            foreach (var (pixels, w, h) in renderedPages)
            {
                var offsetX = (outW - w) / 2;
                var srcStride = w * 4;
                for (var row = 0; row < h; row++)
                {
                    System.Buffer.BlockCopy(pixels, row * srcStride, stitched, (curY + row) * dstStride + offsetX * 4, srcStride);
                }
                curY += h + gapPx;
            }

            var encoded = await EncodePixelsAsync(stitched, outW, outH, format);
            var outPath = GetUniqueOutputPath(outputDirectory, safeBase, ext);
            await File.WriteAllBytesAsync(outPath, encoded, ct);
            created.Add(outPath);
            return created;
        }

        for (var i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report((i + 1, targets.Count));
            var pageIdx = targets[i];
            var info = session.Pages[pageIdx];
            var targetW = Math.Clamp((int)Math.Round(info.WidthPoints / 72.0 * dpi), 360, 3600);

            using var rendered = await session.RenderPageAsync(
                pageIdx,
                targetW,
                ReadingTheme.Light,
                0,
                ct,
                hideAnnotations: !includeAnnotations);
            var pixels = rendered.Pixels.ToArray();
            if (grayscale)
                ApplyGrayscaleInPlace(pixels);
            var encoded = await EncodePixelsAsync(pixels, rendered.PixelWidth, rendered.PixelHeight, format);

            var outPath = combineIntoSingleImage
                ? GetUniqueOutputPath(outputDirectory, safeBase, ext)
                : GetUniqueOutputPath(outputDirectory, $"{safeBase}_page{pageIdx + 1}", ext);
            await File.WriteAllBytesAsync(outPath, encoded, ct);
            created.Add(outPath);
        }

        return created;
    }

    private static void ApplyGrayscaleInPlace(byte[] bgraPixels)
    {
        for (var i = 0; i + 3 < bgraPixels.Length; i += 4)
        {
            var b = bgraPixels[i];
            var g = bgraPixels[i + 1];
            var r = bgraPixels[i + 2];
            var lum = (byte)((r * 77 + g * 150 + b * 29) >> 8);
            bgraPixels[i] = lum;
            bgraPixels[i + 1] = lum;
            bgraPixels[i + 2] = lum;
        }
    }

    public static Task ConvertPdfToXmlAsync(
        string sourcePdfPath,
        string destinationXmlPath,
        IReadOnlyList<int>? pageIndices = null,
        bool useOcrFallback = true,
        string? ocrLanguageTag = null,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default) =>
        ConvertPdfToTextFileAsync(sourcePdfPath, destinationXmlPath, PdfTextExportFormat.Xml, pageIndices, useOcrFallback, ocrLanguageTag, password, progress, ct);

    public static Task ConvertPdfToRtfAsync(
        string sourcePdfPath,
        string destinationRtfPath,
        IReadOnlyList<int>? pageIndices = null,
        bool useOcrFallback = true,
        string? ocrLanguageTag = null,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default) =>
        ConvertPdfToTextFileAsync(sourcePdfPath, destinationRtfPath, PdfTextExportFormat.Rtf, pageIndices, useOcrFallback, ocrLanguageTag, password, progress, ct);

    public static async Task ConvertPdfToTextFileAsync(
        string sourcePdfPath,
        string destinationFilePath,
        PdfTextExportFormat format = PdfTextExportFormat.PlainText,
        IReadOnlyList<int>? pageIndices = null,
        bool useOcrFallback = true,
        string? ocrLanguageTag = null,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        var pages = await ExtractStructuredPagesAsync(sourcePdfPath, pageIndices, useOcrFallback, ocrLanguageTag, password, progress, ct);
        var title = Path.GetFileNameWithoutExtension(sourcePdfPath);
        var fullDst = Path.GetFullPath(destinationFilePath);
        EnsureParentDirectory(fullDst);

        if (format == PdfTextExportFormat.Xml)
        {
            var root = new XElement("document",
                new XAttribute("title", SanitizeXmlString(title)),
                new XAttribute("pageCount", pages.Count));

            foreach (var p in pages)
            {
                var medianFont = ComputeMedianFontSize(p.Lines);
                var pageEl = new XElement("page", new XAttribute("number", p.PageNumber));
                foreach (var line in p.Lines)
                {
                    var isHeading = line.AvgFontSize >= medianFont * 1.28 && line.Text.Length <= 140;
                    var tag = isHeading ? "heading" : "line";
                    pageEl.Add(new XElement(tag,
                        new XAttribute("fontSize", line.AvgFontSize.ToString("F1", CultureInfo.InvariantCulture)),
                        new XAttribute("left", line.Left.ToString("F1", CultureInfo.InvariantCulture)),
                        new XAttribute("top", line.Top.ToString("F1", CultureInfo.InvariantCulture)),
                        SanitizeXmlString(line.Text)));
                }
                root.Add(pageEl);
            }

            var xdoc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root);
            var settings = new XmlWriterSettings
            {
                Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                Indent = true,
                IndentChars = "  ",
                Async = true
            };
            var tempOut = CreateTempPath(fullDst);
            try
            {
                await using (var fs = new FileStream(tempOut, FileMode.Create, FileAccess.Write, FileShare.None))
                await using (var writer = XmlWriter.Create(fs, settings))
                {
                    await xdoc.SaveAsync(writer, ct);
                }
                File.Move(tempOut, fullDst, overwrite: true);
            }
            catch
            {
                TryDelete(tempOut);
                throw;
            }
            return;
        }

        if (format == PdfTextExportFormat.Rtf)
        {
            var rtf = BuildRtfDocument(title, pages);
            var tempOut = CreateTempPath(fullDst);
            try
            {
                await File.WriteAllTextAsync(tempOut, rtf, Encoding.ASCII, ct);
                File.Move(tempOut, fullDst, overwrite: true);
            }
            catch
            {
                TryDelete(tempOut);
                throw;
            }
            return;
        }

        var sb = new StringBuilder();

        if (format == PdfTextExportFormat.Html)
        {
            sb.AppendLine("<!DOCTYPE html>");
            sb.AppendLine("<html lang=\"en\"><head><meta charset=\"utf-8\">");
            sb.AppendLine($"<title>{WebUtility.HtmlEncode(title)}</title>");
            sb.AppendLine("<style>body{font-family:'Segoe UI',system-ui,sans-serif;max-width:820px;margin:2rem auto;padding:0 1.25rem;line-height:1.6;color:#1f1f1f}section{margin-bottom:2rem;padding-bottom:1.5rem;border-bottom:1px solid #e0e0e0}h2{font-size:1.25rem}h3.page-num{font-size:.85rem;color:#666;text-transform:uppercase;letter-spacing:.05em}</style>");
            sb.AppendLine("</head><body>");
        }

        for (var i = 0; i < pages.Count; i++)
        {
            var p = pages[i];
            var medianFont = ComputeMedianFontSize(p.Lines);

            if (format == PdfTextExportFormat.Html)
            {
                sb.AppendLine($"<section><h3 class=\"page-num\">Page {p.PageNumber}</h3>");
                foreach (var line in p.Lines)
                {
                    var encoded = WebUtility.HtmlEncode(line.Text);
                    if (line.AvgFontSize >= medianFont * 1.28 && line.Text.Length <= 140)
                        sb.AppendLine($"<h2>{encoded}</h2>");
                    else
                        sb.AppendLine($"<p>{encoded}</p>");
                }
                sb.AppendLine("</section>");
            }
            else if (format == PdfTextExportFormat.Markdown)
            {
                if (i > 0) sb.AppendLine().AppendLine("---").AppendLine();
                sb.AppendLine($"<!-- Page {p.PageNumber} -->");
                foreach (var line in p.Lines)
                {
                    if (line.AvgFontSize >= medianFont * 1.35 && line.Text.Length <= 120)
                        sb.AppendLine($"## {line.Text}");
                    else
                        sb.AppendLine(line.Text);
                    sb.AppendLine();
                }
            }
            else
            {
                if (pages.Count > 1)
                    sb.AppendLine($"=== Page {p.PageNumber} ===");
                foreach (var line in p.Lines)
                    sb.AppendLine(line.Text);
                if (i < pages.Count - 1)
                    sb.AppendLine();
            }
        }

        if (format == PdfTextExportFormat.Html)
            sb.AppendLine("</body></html>");

        await File.WriteAllTextAsync(fullDst, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
    }

    private static string BuildRtfDocument(string title, List<ExtractedPage> pages)
    {
        var sb = new StringBuilder();
        sb.Append(@"{\rtf1\ansi\ansicpg1252\deff0\nouicompat");
        sb.Append(@"{\fonttbl{\f0\fswiss\fcharset0 Calibri;}}");
        sb.Append(@"{\info{\title ");
        AppendRtfEscapedText(sb, title);
        sb.Append("}}");
        sb.AppendLine(@"\viewkind4\uc1");

        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            if (i > 0)
                sb.AppendLine(@"\page");

            if (page.Lines.Count == 0)
            {
                sb.AppendLine(@"\pard\sa120\sl260\slmult1\f0\fs22\par");
                continue;
            }

            var medianFont = ComputeMedianFontSize(page.Lines);
            foreach (var line in page.Lines)
            {
                var isHeading = line.AvgFontSize >= medianFont * 1.28 && line.Text.Length <= 140;
                var halfPts = Math.Clamp((int)Math.Round(line.AvgFontSize * 2.0), 16, 56);
                sb.Append(isHeading
                    ? $@"\pard\sb160\sa80\sl260\slmult1\f0\fs{halfPts}\b "
                    : $@"\pard\sa90\sl260\slmult1\f0\fs{halfPts} ");
                AppendRtfEscapedText(sb, line.Text);
                if (isHeading)
                    sb.Append(@"\b0");
                sb.AppendLine(@"\par");
            }
        }

        sb.Append('}');
        return sb.ToString();
    }

    private static void AppendRtfEscapedText(StringBuilder sb, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\\"); break;
                case '{': sb.Append(@"\{"); break;
                case '}': sb.Append(@"\}"); break;
                case '\t': sb.Append(@"\tab "); break;
                case '\r':
                case '\n':
                    break;
                default:
                    if (ch >= 0x20 && ch <= 0x7E)
                    {
                        sb.Append(ch);
                    }
                    else
                    {
                        var signedCode = unchecked((short)ch);
                        sb.Append(@"\u");
                        sb.Append(signedCode.ToString(CultureInfo.InvariantCulture));
                        sb.Append('?');
                    }
                    break;
            }
        }
    }

    private static string SanitizeXmlString(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                sb.Append(ch);
                sb.Append(text[++i]);
            }
            else if (XmlConvert.IsXmlChar(ch))
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private sealed record ExtractedPage(int PageNumber, List<ExtractedLine> Lines);

    private static async Task<List<ExtractedPage>> ExtractStructuredPagesAsync(
        string sourcePdfPath,
        IReadOnlyList<int>? pageIndices,
        bool useOcrFallback,
        string? ocrLanguageTag,
        string? password,
        IProgress<(int Current, int Total)>? progress,
        CancellationToken ct)
    {
        var results = new List<ExtractedPage>();
        var pagesNeedingOcr = new List<(int ResultIdx, int PageIndex)>();

        await Task.Run(() =>
        {
            var opts = string.IsNullOrEmpty(password)
                ? new UglyToad.PdfPig.ParsingOptions()
                : new UglyToad.PdfPig.ParsingOptions { Password = password };
            using var pigDoc = PigDoc.Open(sourcePdfPath, opts);
            var targets = ResolvePageIndices(pageIndices, pigDoc.NumberOfPages);

            for (var i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((i + 1, targets.Count));
                var pageIdx = targets[i];
                var pigPage = pigDoc.GetPage(pageIdx + 1);
                var pageH = pigPage.Height;
                var rawWords = pigPage.GetWords().ToList();

                var words = new List<ExtractedWord>(rawWords.Count);
                foreach (var w in rawWords)
                {
                    if (string.IsNullOrWhiteSpace(w.Text)) continue;
                    var bb = w.BoundingBox;
                    var fontSize = EstimateWordFontSize(w);
                    // Convert PDF bottom-up Y to top-down Y for consistent top-to-bottom sorting
                    var top = pageH - bb.Top;
                    var bottom = pageH - bb.Bottom;
                    words.Add(new ExtractedWord(w.Text, bb.Left, bb.Right, top, bottom, fontSize));
                }

                var lines = GroupWordsIntoLines(words);
                var resultIdx = results.Count;
                results.Add(new ExtractedPage(pageIdx + 1, lines));

                if (useOcrFallback && lines.Count == 0)
                    pagesNeedingOcr.Add((resultIdx, pageIdx));
            }
        }, ct);

        if (pagesNeedingOcr.Count > 0)
        {
            using var session = await PdfiumDocumentSession.OpenAsync(sourcePdfPath, password, ct);
            for (var k = 0; k < pagesNeedingOcr.Count; k++)
            {
                ct.ThrowIfCancellationRequested();
                var (resultIdx, pageIdx) = pagesNeedingOcr[k];
                try
                {
                    var ocr = await PdfOcrService.RecognizePageAsync(session, pageIdx, ocrLanguageTag, dpi: 200, ct);
                    var pageInfo = session.Pages[pageIdx];
                    var ocrWords = ocr.Words.Select(w => new ExtractedWord(
                        w.Text,
                        w.Bounds.X * pageInfo.WidthPoints,
                        (w.Bounds.X + w.Bounds.Width) * pageInfo.WidthPoints,
                        w.Bounds.Y * pageInfo.HeightPoints,
                        (w.Bounds.Y + w.Bounds.Height) * pageInfo.HeightPoints,
                        Math.Clamp(w.Bounds.Height * pageInfo.HeightPoints * 0.85, 9.0, 24.0))).ToList();
                    var ocrLines = GroupWordsIntoLines(ocrWords);
                    results[resultIdx] = new ExtractedPage(pageIdx + 1, ocrLines);
                }
                catch
                {
                    // If OCR is unavailable on host, keep empty page gracefully
                }
            }
        }

        return results;
    }

    private static double EstimateWordFontSize(PigWord word)
    {
        if (word.Letters is { Count: > 0 })
        {
            var avg = word.Letters.Average(l => l.PointSize > 0.5 ? l.PointSize : Math.Max(8.0, l.BoundingBox.Height));
            return Math.Clamp(avg, 7.0, 48.0);
        }
        return Math.Clamp(word.BoundingBox.Height, 8.0, 36.0);
    }

    private static List<ExtractedLine> GroupWordsIntoLines(List<ExtractedWord> words)
    {
        if (words.Count == 0) return [];
        var sorted = words.OrderBy(w => w.Top).ThenBy(w => w.Left).ToList();
        var rawClusters = new List<List<ExtractedWord>>();

        foreach (var word in sorted)
        {
            var midY = (word.Top + word.Bottom) * 0.5;
            List<ExtractedWord>? matched = null;
            foreach (var cluster in rawClusters)
            {
                var refWord = cluster[0];
                var refMidY = (refWord.Top + refWord.Bottom) * 0.5;
                var tol = Math.Max(4.0, Math.Max(refWord.FontSize, word.FontSize) * 0.55);
                if (Math.Abs(midY - refMidY) <= tol)
                {
                    matched = cluster;
                    break;
                }
            }

            if (matched is not null) matched.Add(word);
            else rawClusters.Add([word]);
        }

        var lines = new List<ExtractedLine>(rawClusters.Count);
        foreach (var cluster in rawClusters)
        {
            cluster.Sort((a, b) => a.Left.CompareTo(b.Left));
            var sb = new StringBuilder();
            for (var i = 0; i < cluster.Count; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(cluster[i].Text);
            }

            lines.Add(new ExtractedLine(
                sb.ToString().Trim(),
                cluster[0].Left,
                cluster.Min(w => w.Top),
                cluster.Max(w => w.Bottom),
                cluster.Average(w => w.FontSize),
                cluster));
        }

        lines.Sort((a, b) => a.Top.CompareTo(b.Top));
        return lines;
    }

    private static List<string> SplitLineIntoTableCells(ExtractedLine line)
    {
        if (line.Words.Count == 0) return [];
        var cells = new List<string>();
        var current = new StringBuilder(line.Words[0].Text);

        for (var i = 1; i < line.Words.Count; i++)
        {
            var prev = line.Words[i - 1];
            var cur = line.Words[i];
            var gap = cur.Left - prev.Right;
            var columnThreshold = Math.Max(14.0, prev.FontSize * 1.35);

            if (gap >= columnThreshold)
            {
                cells.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(' ');
            }
            current.Append(cur.Text);
        }

        cells.Add(current.ToString());
        return cells;
    }

    private static double ComputeMedianFontSize(List<ExtractedLine> lines)
    {
        if (lines.Count == 0) return 11.0;
        var sizes = lines.Select(l => l.AvgFontSize).OrderBy(s => s).ToList();
        return sizes[sizes.Count / 2];
    }

    private static string ColumnIndexToLetters(int oneBasedCol)
    {
        var sb = new StringBuilder();
        var col = oneBasedCol;
        while (col > 0)
        {
            col--;
            sb.Insert(0, (char)('A' + (col % 26)));
            col /= 26;
        }
        return sb.ToString();
    }

    private static async Task<byte[]> EncodePixelsAsync(byte[] bgraPixels, int width, int height, PdfImageExportFormat format)
    {
        var encoderId = format switch
        {
            PdfImageExportFormat.Jpeg => BitmapEncoder.JpegEncoderId,
            PdfImageExportFormat.Bmp => BitmapEncoder.BmpEncoderId,
            PdfImageExportFormat.Tiff => BitmapEncoder.TiffEncoderId,
            _ => BitmapEncoder.PngEncoderId
        };

        using var memStream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder;
        if (format == PdfImageExportFormat.Jpeg)
        {
            var props = new BitmapPropertySet
            {
                { "ImageQuality", new BitmapTypedValue(0.90f, Windows.Foundation.PropertyType.Single) }
            };
            encoder = await BitmapEncoder.CreateAsync(encoderId, memStream, props);
        }
        else
        {
            encoder = await BitmapEncoder.CreateAsync(encoderId, memStream);
        }

        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            format == PdfImageExportFormat.Jpeg ? BitmapAlphaMode.Ignore : BitmapAlphaMode.Premultiplied,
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

    private static A.Theme CreateMinimalPresentationTheme()
    {
        return new A.Theme(
            new A.ThemeElements(
                new A.ColorScheme(
                    new A.Dark1Color(new A.SystemColor { Val = A.SystemColorValues.WindowText, LastColor = "000000" }),
                    new A.Light1Color(new A.SystemColor { Val = A.SystemColorValues.Window, LastColor = "FFFFFF" }),
                    new A.Dark2Color(new A.RgbColorModelHex { Val = "1F497D" }),
                    new A.Light2Color(new A.RgbColorModelHex { Val = "EEECE1" }),
                    new A.Accent1Color(new A.RgbColorModelHex { Val = "0078D4" }),
                    new A.Accent2Color(new A.RgbColorModelHex { Val = "C0504D" }),
                    new A.Accent3Color(new A.RgbColorModelHex { Val = "9BBB59" }),
                    new A.Accent4Color(new A.RgbColorModelHex { Val = "8064A2" }),
                    new A.Accent5Color(new A.RgbColorModelHex { Val = "4BACC6" }),
                    new A.Accent6Color(new A.RgbColorModelHex { Val = "F79646" }),
                    new A.Hyperlink(new A.RgbColorModelHex { Val = "0000FF" }),
                    new A.FollowedHyperlinkColor(new A.RgbColorModelHex { Val = "800080" }))
                { Name = "WinPDF" },
                new A.FontScheme(
                    new A.MajorFont(new A.LatinFont { Typeface = "Calibri" }, new A.EastAsianFont { Typeface = "" }, new A.ComplexScriptFont { Typeface = "" }),
                    new A.MinorFont(new A.LatinFont { Typeface = "Calibri" }, new A.EastAsianFont { Typeface = "" }, new A.ComplexScriptFont { Typeface = "" }))
                { Name = "WinPDF" },
                new A.FormatScheme(
                    new A.FillStyleList(new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })),
                    new A.LineStyleList(new A.Outline(new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })) { Width = 9525 }),
                    new A.EffectStyleList(new A.EffectStyle(new A.EffectList())),
                    new A.BackgroundFillStyleList(new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })))
                { Name = "WinPDF" }))
        { Name = "WinPDF Theme" };
    }

    private static List<int> ResolvePageIndices(IReadOnlyList<int>? pageIndices, int pageCount)
    {
        if (pageCount <= 0) return [];
        if (pageIndices is { Count: > 0 })
            return pageIndices.Where(i => (uint)i < (uint)pageCount).Distinct().OrderBy(i => i).ToList();
        return Enumerable.Range(0, pageCount).ToList();
    }

    private static string SanitizeBaseName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string((name ?? "Document").Trim().Where(c => !invalid.Contains(c)).ToArray());
        if (clean.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            clean = clean[..^4];
        return string.IsNullOrWhiteSpace(clean) ? "Document" : clean;
    }

    private static void EnsureParentDirectory(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    private static string CreateTempPath(string destinationPath)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        return Path.Combine(!string.IsNullOrEmpty(dir) && Directory.Exists(dir) ? dir : Path.GetTempPath(),
            $".winpdf_exp_{Guid.NewGuid():N}.tmp");
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
