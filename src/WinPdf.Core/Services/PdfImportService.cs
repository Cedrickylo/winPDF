using System.Globalization;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace WinPdf.Core.Services;

/// <summary>
/// 100% offline conversion TO PDF: supports Word (.docx), Excel (.xlsx), PowerPoint (.pptx),
/// Rich Text (.rtf), Markdown (.md), Plain Text (.txt), CSV (.csv), and batch Images (.png, .jpg, .bmp, .tif, .webp).
/// </summary>
public static class PdfImportService
{
    public static readonly string[] SupportedImportExtensions =
    [
        ".docx", ".xlsx", ".pptx", ".rtf", ".txt", ".md", ".csv",
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif", ".webp"
    ];
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif", ".webp"
    };

    static PdfImportService()
    {
        GlobalFontSettings.UseWindowsFontsUnderWindows = true;
    }

    public static bool IsImageExtension(string? ext) =>
        !string.IsNullOrEmpty(ext) && ImageExtensions.Contains(ext);

    public static async Task<string> ConvertFileToPdfAsync(
        string sourceFilePath,
        string destinationPdfPath,
        PdfPaperSizePreset paperSize = PdfPaperSizePreset.Letter,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
            throw new FileNotFoundException("Source file not found.", sourceFilePath);

        var ext = Path.GetExtension(sourceFilePath).ToLowerInvariant();
        switch (ext)
        {
            case ".docx":
                await ConvertDocxToPdfAsync(sourceFilePath, destinationPdfPath, paperSize, ct);
                break;
            case ".xlsx":
                await ConvertXlsxToPdfAsync(sourceFilePath, destinationPdfPath, paperSize, ct);
                break;
            case ".pptx":
                await ConvertPptxToPdfAsync(sourceFilePath, destinationPdfPath, ct);
                break;
            case ".rtf":
                await ConvertRtfToPdfAsync(sourceFilePath, destinationPdfPath, paperSize, ct);
                break;
            case ".txt":
            case ".md":
            case ".csv":
                await ConvertTextFileToPdfAsync(sourceFilePath, destinationPdfPath, paperSize, ct);
                break;
            default:
                if (IsImageExtension(ext))
                    await ConvertImagesToPdfAsync([sourceFilePath], destinationPdfPath, fitToPaperSize: null, ct);
                else
                    throw new NotSupportedException($"Unsupported file format '{ext}'. Supported formats: .docx, .xlsx, .pptx, .rtf, .txt, .md, .csv, and images.");
                break;
        }

        return destinationPdfPath;
    }

    public static async Task ConvertImagesToPdfAsync(
        IReadOnlyList<string> imageFilePaths,
        string destinationPdfPath,
        PdfPaperSizePreset? fitToPaperSize = null,
        CancellationToken ct = default,
        double marginPoints = 24.0)
    {
        if (imageFilePaths is null || imageFilePaths.Count == 0)
            throw new ArgumentException("At least one image file is required.", nameof(imageFilePaths));

        var clampedMargin = Math.Clamp(marginPoints, 0.0, 144.0);
        var decodedImages = new List<(byte[] PngBytes, int PixelW, int PixelH)>(imageFilePaths.Count);
        foreach (var path in imageFilePaths)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(path))
                throw new FileNotFoundException("Image file not found.", path);

            var storageFile = await StorageFile.GetFileFromPathAsync(path);
            using var inStream = await storageFile.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(inStream);
            var w = (int)decoder.PixelWidth;
            var h = (int)decoder.PixelHeight;

            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            using var memStream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, memStream);
            encoder.SetSoftwareBitmap(softwareBitmap);
            await encoder.FlushAsync();

            memStream.Seek(0);
            var bytes = new byte[memStream.Size];
            using var reader = new DataReader(memStream);
            await reader.LoadAsync((uint)bytes.Length);
            reader.ReadBytes(bytes);
            decodedImages.Add((bytes, w, h));
        }

        await RunAtomicPdfSaveAsync(destinationPdfPath, doc =>
        {
            doc.Info.Title = Path.GetFileNameWithoutExtension(imageFilePaths[0]);
            foreach (var (pngBytes, pxW, pxH) in decodedImages)
            {
                ct.ThrowIfCancellationRequested();
                var page = doc.AddPage();

                using var ms = new MemoryStream(pngBytes, writable: false);
                using var xImg = XImage.FromStream(ms);

                if (fitToPaperSize.HasValue)
                {
                    var (pW, pH) = PdfPageOrganizeService.GetPaperSizePoints(fitToPaperSize.Value);
                    var isLand = pxW > pxH;
                    var pageW = isLand ? Math.Max(pW, pH) : Math.Min(pW, pH);
                    var pageH = isLand ? Math.Min(pW, pH) : Math.Max(pW, pH);
                    page.Width = XUnit.FromPoint(pageW);
                    page.Height = XUnit.FromPoint(pageH);

                    var availW = Math.Max(36.0, pageW - clampedMargin * 2);
                    var availH = Math.Max(36.0, pageH - clampedMargin * 2);
                    var scale = Math.Min(availW / Math.Max(1, pxW), availH / Math.Max(1, pxH));
                    var drawW = pxW * scale;
                    var drawH = pxH * scale;
                    using var gfx = XGraphics.FromPdfPage(page);
                    gfx.DrawImage(xImg, (pageW - drawW) * 0.5, (pageH - drawH) * 0.5, drawW, drawH);
                }
                else
                {
                    const double maxDim = 792.0;
                    var scale = Math.Min(maxDim / Math.Max(1, pxW), maxDim / Math.Max(1, pxH));
                    var drawW = Math.Max(72.0, pxW * scale);
                    var drawH = Math.Max(72.0, pxH * scale);
                    var ptW = drawW + clampedMargin * 2;
                    var ptH = drawH + clampedMargin * 2;
                    page.Width = XUnit.FromPoint(ptW);
                    page.Height = XUnit.FromPoint(ptH);
                    using var gfx = XGraphics.FromPdfPage(page);
                    gfx.DrawImage(xImg, clampedMargin, clampedMargin, drawW, drawH);
                }
            }
        }, ct);
    }

    public static Task ConvertDocxToPdfAsync(
        string sourceDocxPath,
        string destinationPdfPath,
        PdfPaperSizePreset paperSize = PdfPaperSizePreset.Letter,
        CancellationToken ct = default)
    {
        return RunAtomicPdfSaveAsync(destinationPdfPath, doc =>
        {
            doc.Info.Title = Path.GetFileNameWithoutExtension(sourceDocxPath);
            var (pageW, pageH) = PdfPageOrganizeService.GetPaperSizePoints(paperSize);
            const double marginX = 54.0;
            const double marginY = 54.0;
            var contentW = pageW - marginX * 2;

            using var wordDoc = WordprocessingDocument.Open(sourceDocxPath, isEditable: false);
            var body = wordDoc.MainDocumentPart?.Document?.Body;
            if (body is null)
            {
                var emptyPage = doc.AddPage();
                emptyPage.Width = XUnit.FromPoint(pageW);
                emptyPage.Height = XUnit.FromPoint(pageH);
                return;
            }

            var page = CreateSizedPage(doc, pageW, pageH);
            var gfx = XGraphics.FromPdfPage(page);
            var curY = marginY;

            void NewPage()
            {
                gfx.Dispose();
                page = CreateSizedPage(doc, pageW, pageH);
                gfx = XGraphics.FromPdfPage(page);
                curY = marginY;
            }

            try
            {
                foreach (var child in body.ChildElements)
                {
                    ct.ThrowIfCancellationRequested();

                    if (child is W.Paragraph para)
                    {
                        var hasPageBreak = para.Descendants<W.Break>().Any(b => b.Type?.Value == W.BreakValues.Page);
                        if (hasPageBreak && curY > marginY + 10)
                            NewPage();

                        var text = ExtractParagraphText(para);
                        if (string.IsNullOrWhiteSpace(text))
                        {
                            curY += 8.0;
                            if (curY > pageH - marginY) NewPage();
                            continue;
                        }

                        var styleId = para.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? string.Empty;
                        var firstRunProps = para.Descendants<W.RunProperties>().FirstOrDefault();
                        var isBold = styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) ||
                                     styleId.Equals("Title", StringComparison.OrdinalIgnoreCase) ||
                                     firstRunProps?.Bold is not null;
                        var isItalic = firstRunProps?.Italic is not null;

                        var fontSize = ResolveDocxFontSize(styleId, firstRunProps);
                        var fontStyle = (isBold, isItalic) switch
                        {
                            (true, true) => XFontStyleEx.BoldItalic,
                            (true, false) => XFontStyleEx.Bold,
                            (false, true) => XFontStyleEx.Italic,
                            _ => XFontStyleEx.Regular
                        };

                        var font = new XFont("Arial", fontSize, fontStyle);
                        var isBullet = para.ParagraphProperties?.NumberingProperties is not null;
                        var drawText = isBullet ? $"•  {text}" : text;
                        var indent = isBullet ? 14.0 : 0.0;

                        if (styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) && curY > marginY)
                            curY += 8.0;

                        var wrapped = WrapText(gfx, drawText, font, contentW - indent);
                        var lineH = fontSize * 1.38;

                        foreach (var line in wrapped)
                        {
                            if (curY + lineH > pageH - marginY)
                                NewPage();
                            gfx.DrawString(line, font, XBrushes.Black, new XPoint(marginX + indent, curY + fontSize));
                            curY += lineH;
                        }

                        curY += styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) ? 6.0 : 5.0;
                    }
                    else if (child is W.Table table)
                    {
                        var tableRows = new List<List<string>>();
                        foreach (var tr in table.Elements<W.TableRow>())
                        {
                            var rowCells = tr.Elements<W.TableCell>()
                                .Select(tc => string.Join(" ", tc.Elements<W.Paragraph>().Select(ExtractParagraphText)).Trim())
                                .ToList();
                            if (rowCells.Count > 0) tableRows.Add(rowCells);
                        }

                        if (tableRows.Count > 0)
                            DrawTablePaginated(tableRows, contentW, marginX, marginY, pageH, ref curY, () => { NewPage(); return gfx; }, () => gfx);
                    }
                }
            }
            finally
            {
                gfx.Dispose();
            }
        }, ct);
    }

    public static Task ConvertXlsxToPdfAsync(
        string sourceXlsxPath,
        string destinationPdfPath,
        PdfPaperSizePreset paperSize = PdfPaperSizePreset.Letter,
        CancellationToken ct = default)
    {
        return RunAtomicPdfSaveAsync(destinationPdfPath, doc =>
        {
            doc.Info.Title = Path.GetFileNameWithoutExtension(sourceXlsxPath);
            var (pW, pH) = PdfPageOrganizeService.GetPaperSizePoints(paperSize);
            // Landscape works best for spreadsheets
            var pageW = Math.Max(pW, pH);
            var pageH = Math.Min(pW, pH);
            const double marginX = 36.0;
            const double marginY = 40.0;
            var contentW = pageW - marginX * 2;

            using var wb = SpreadsheetDocument.Open(sourceXlsxPath, isEditable: false);
            var wbPart = wb.WorkbookPart;
            var sharedStrings = wbPart?.SharedStringTablePart?.SharedStringTable?
                .Elements<S.SharedStringItem>()
                .Select(si => si.InnerText)
                .ToArray() ?? [];

            var sheets = wbPart?.Workbook?.Sheets?.Elements<S.Sheet>().ToList() ?? [];
            if (sheets.Count == 0)
            {
                CreateSizedPage(doc, pageW, pageH);
                return;
            }

            var headerFont = new XFont("Arial", 13, XFontStyleEx.Bold);

            foreach (var sheet in sheets)
            {
                ct.ThrowIfCancellationRequested();
                var relId = sheet.Id?.Value;
                if (string.IsNullOrEmpty(relId) || wbPart?.GetPartById(relId) is not WorksheetPart wsPart)
                    continue;

                var rows = ExtractSpreadsheetRows(wsPart, sharedStrings);
                var page = CreateSizedPage(doc, pageW, pageH);
                var gfx = XGraphics.FromPdfPage(page);
                var curY = marginY;

                void NewPage()
                {
                    gfx.Dispose();
                    page = CreateSizedPage(doc, pageW, pageH);
                    gfx = XGraphics.FromPdfPage(page);
                    curY = marginY;
                }

                try
                {
                    var title = sheet.Name?.Value ?? "Sheet";
                    gfx.DrawString(title, headerFont, XBrushes.Black, new XPoint(marginX, curY + 13));
                    curY += 24.0;

                    if (rows.Count > 0)
                        DrawTablePaginated(rows, contentW, marginX, marginY, pageH, ref curY, () => { NewPage(); return gfx; }, () => gfx);
                }
                finally
                {
                    gfx.Dispose();
                }
            }
        }, ct);
    }

    public static Task ConvertPptxToPdfAsync(
        string sourcePptxPath,
        string destinationPdfPath,
        CancellationToken ct = default)
    {
        return RunAtomicPdfSaveAsync(destinationPdfPath, doc =>
        {
            doc.Info.Title = Path.GetFileNameWithoutExtension(sourcePptxPath);

            using var ppt = PresentationDocument.Open(sourcePptxPath, isEditable: false);
            var presPart = ppt.PresentationPart;
            var pres = presPart?.Presentation;
            if (presPart is null || pres is null)
            {
                CreateSizedPage(doc, 720, 405);
                return;
            }

            var slideCxEmu = (double)(pres.SlideSize?.Cx?.Value ?? 9144000);
            var slideCyEmu = (double)(pres.SlideSize?.Cy?.Value ?? 5143500);
            var pageW = Math.Clamp(slideCxEmu / 12700.0, 200.0, 1440.0);
            var pageH = Math.Clamp(slideCyEmu / 12700.0, 150.0, 1440.0);

            var slideIds = pres.SlideIdList?.Elements<P.SlideId>().ToList() ?? [];
            if (slideIds.Count == 0)
            {
                CreateSizedPage(doc, pageW, pageH);
                return;
            }

            foreach (var slideId in slideIds)
            {
                ct.ThrowIfCancellationRequested();
                var relId = slideId.RelationshipId?.Value;
                if (string.IsNullOrEmpty(relId) || presPart.GetPartById(relId) is not SlidePart slidePart)
                    continue;

                var page = CreateSizedPage(doc, pageW, pageH);
                using var gfx = XGraphics.FromPdfPage(page);

                var tree = slidePart.Slide?.CommonSlideData?.ShapeTree;
                if (tree is null) continue;

                // 1. Render embedded slide images at their exact slide coordinates
                foreach (var pic in tree.Elements<P.Picture>())
                {
                    var embedId = pic.BlipFill?.Blip?.Embed?.Value;
                    if (string.IsNullOrEmpty(embedId)) continue;
                    if (slidePart.GetPartById(embedId) is not ImagePart imgPart) continue;

                    var xfrm = pic.ShapeProperties?.Transform2D;
                    var x = (xfrm?.Offset?.X?.Value ?? 0L) / 12700.0;
                    var y = (xfrm?.Offset?.Y?.Value ?? 0L) / 12700.0;
                    var w = (xfrm?.Extents?.Cx?.Value ?? (long)slideCxEmu) / 12700.0;
                    var h = (xfrm?.Extents?.Cy?.Value ?? (long)slideCyEmu) / 12700.0;

                    try
                    {
                        using var srcStream = imgPart.GetStream(FileMode.Open, FileAccess.Read);
                        using var ms = new MemoryStream();
                        srcStream.CopyTo(ms);
                        ms.Position = 0;
                        using var xImg = XImage.FromStream(ms);
                        gfx.DrawImage(xImg, x, y, w, h);
                    }
                    catch
                    {
                    }
                }

                // 2. Render slide text shapes cleanly
                double fallbackY = 42.0;
                foreach (var shape in tree.Elements<P.Shape>())
                {
                    var textBody = shape.TextBody;
                    if (textBody is null) continue;

                    var paragraphs = textBody.Elements<A.Paragraph>()
                        .Select(p => string.Concat(p.Descendants<A.Text>().Select(t => t.Text)).Trim())
                        .Where(t => !string.IsNullOrEmpty(t))
                        .ToList();
                    if (paragraphs.Count == 0) continue;

                    var xfrm = shape.ShapeProperties?.Transform2D;
                    var hasExplicitBox = xfrm?.Extents?.Cx is not null && xfrm.Extents.Cx.Value > 0;
                    var x = hasExplicitBox ? (xfrm!.Offset?.X?.Value ?? 0L) / 12700.0 : 48.0;
                    var y = hasExplicitBox ? (xfrm!.Offset?.Y?.Value ?? 0L) / 12700.0 : fallbackY;
                    var boxW = hasExplicitBox ? Math.Max(80.0, xfrm!.Extents!.Cx!.Value / 12700.0) : (pageW - 96.0);

                    var firstRun = textBody.Descendants<A.RunProperties>().FirstOrDefault();
                    var ptSize = firstRun?.FontSize?.Value is int hundredths && hundredths > 0
                        ? Math.Clamp(hundredths / 100.0, 9.0, 48.0)
                        : (fallbackY <= 50.0 ? 22.0 : 14.0);
                    var isBold = firstRun?.Bold?.Value == true || fallbackY <= 50.0;
                    var font = new XFont("Arial", ptSize, isBold ? XFontStyleEx.Bold : XFontStyleEx.Regular);

                    var curY = y;
                    foreach (var pText in paragraphs)
                    {
                        foreach (var line in WrapText(gfx, pText, font, boxW))
                        {
                            gfx.DrawString(line, font, XBrushes.Black, new XPoint(x, curY + ptSize));
                            curY += ptSize * 1.35;
                        }
                        curY += 6.0;
                    }

                    if (!hasExplicitBox)
                        fallbackY = curY + 10.0;
                }
            }
        }, ct);
    }

    public static Task ConvertRtfToPdfAsync(
        string sourceRtfPath,
        string destinationPdfPath,
        PdfPaperSizePreset paperSize = PdfPaperSizePreset.Letter,
        CancellationToken ct = default)
    {
        return RunAtomicPdfSaveAsync(destinationPdfPath, doc =>
        {
            doc.Info.Title = Path.GetFileNameWithoutExtension(sourceRtfPath);
            var (pageW, pageH) = PdfPageOrganizeService.GetPaperSizePoints(paperSize);
            const double marginX = 54.0;
            const double marginY = 54.0;
            var contentW = pageW - marginX * 2;

            var rawRtf = File.ReadAllText(sourceRtfPath, Encoding.Latin1);
            var blocks = ParseRtfBlocks(rawRtf);

            var page = CreateSizedPage(doc, pageW, pageH);
            var gfx = XGraphics.FromPdfPage(page);
            var curY = marginY;

            void NewPage()
            {
                gfx.Dispose();
                page = CreateSizedPage(doc, pageW, pageH);
                gfx = XGraphics.FromPdfPage(page);
                curY = marginY;
            }

            try
            {
                foreach (var block in blocks)
                {
                    ct.ThrowIfCancellationRequested();

                    if (block.IsPageBreak)
                    {
                        if (curY > marginY + 10)
                            NewPage();
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(block.Text))
                    {
                        curY += 8.0;
                        if (curY > pageH - marginY) NewPage();
                        continue;
                    }

                    var fontSize = Math.Clamp(block.FontSizePt, 8.0, 36.0);
                    var style = XFontStyleEx.Regular;
                    if (block.IsBold && block.IsItalic) style = XFontStyleEx.BoldItalic;
                    else if (block.IsBold) style = XFontStyleEx.Bold;
                    else if (block.IsItalic) style = XFontStyleEx.Italic;
                    if (block.IsUnderline) style |= XFontStyleEx.Underline;

                    var font = new XFont("Arial", fontSize, style);
                    var lineH = fontSize * 1.38;

                    if (block.IsBold && fontSize >= 13.0 && curY > marginY)
                        curY += 6.0;

                    foreach (var line in WrapText(gfx, block.Text, font, contentW))
                    {
                        if (curY + lineH > pageH - marginY)
                            NewPage();
                        gfx.DrawString(line, font, XBrushes.Black, new XPoint(marginX, curY + fontSize));
                        curY += lineH;
                    }

                    curY += 4.5;
                }
            }
            finally
            {
                gfx.Dispose();
            }
        }, ct);
    }

    private sealed record RtfBlock(string Text, double FontSizePt, bool IsBold, bool IsItalic, bool IsUnderline, bool IsPageBreak = false);

    private struct RtfState
    {
        public bool Bold;
        public bool Italic;
        public bool Underline;
        public double FontSizePt;
        public int UnicodeSkipCount;
        public bool SkipGroup;
    }

    private static readonly HashSet<string> RtfIgnoredDestinations = new(StringComparer.OrdinalIgnoreCase)
    {
        "fonttbl", "colortbl", "stylesheet", "info", "pict", "object",
        "header", "headerl", "headerr", "headerf", "footer", "footerl", "footerr", "footerf",
        "listtable", "listoverridetable", "revtbl", "rsidtbl", "generator",
        "mmathPr", "themedata", "colorschememapping", "latentstyles", "datastore",
        "fldinst", "bkmkstart", "bkmkend", "xe", "tc", "rxe", "xmlnstbl", "pnseclvl",
        "pgdsctbl", "aftncn", "aftnsep", "aftnsepc", "annotation", "atnauthor", "atndate",
        "atnicn", "atnid", "atnparent", "atnref", "atntime", "atrfend", "atrfstart",
        "author", "background", "bkmkend", "bkmkstart", "blipuid", "buptim", "category",
        "company", "creatim", "datafield", "do", "doccomm", "docvar", "dptxbxtext",
        "ebcend", "ebcstart", "factoidname", "file", "filetbl", "fname", "fontemb",
        "fontfile", "ftncn", "ftnsep", "ftnsepc", "g", "htmltag", "hlinkbase",
        "keywords", "manager", "nextfile", "nonesttables", "objalias", "objclass",
        "objdata", "objname", "objsect", "objtime", "oldcprops", "oldpprops", "oldsprops",
        "oldtprops", "oleclsid", "operator", "panose", "password", "passwordhash",
        "pgp", "pgptbl", "picprop", "pn", "pnseclvl", "pntext", "pntxta", "pntxtb",
        "printim", "private", "propname", "protend", "protstart", "protusertbl",
        "pxe", "result", "revtim", "rxe", "shp", "shpgrp", "shpinst", "shppict",
        "sn", "sp", "staticval", "subject", "sv", "svb", "tc", "template", "title",
        "txe", "ud", "upr", "userprops", "wgrffmtfilter", "windowcaption", "writereservation",
        "writereservhash", "xe", "xform", "xmlattrname", "xmlattrvalue", "xmlclose", "xmlname", "xmlnstbl", "xmlopen"
    };

    private static List<RtfBlock> ParseRtfBlocks(string rtf)
    {
        var blocks = new List<RtfBlock>();
        if (string.IsNullOrEmpty(rtf)) return blocks;

        var stack = new Stack<RtfState>();
        var state = new RtfState
        {
            Bold = false,
            Italic = false,
            Underline = false,
            FontSizePt = 10.5,
            UnicodeSkipCount = 1,
            SkipGroup = false
        };

        var currentPara = new StringBuilder();
        var paraBold = false;
        var paraItalic = false;
        var paraUnderline = false;
        var paraFontSize = 10.5;
        var paraStyleCaptured = false;

        void CaptureStyleIfNeeded()
        {
            if (paraStyleCaptured) return;
            paraBold = state.Bold;
            paraItalic = state.Italic;
            paraUnderline = state.Underline;
            paraFontSize = state.FontSizePt;
            paraStyleCaptured = true;
        }

        void FlushParagraph()
        {
            var text = currentPara.ToString().TrimEnd();
            blocks.Add(new RtfBlock(text, paraFontSize, paraBold, paraItalic, paraUnderline));
            currentPara.Clear();
            paraStyleCaptured = false;
            paraFontSize = state.FontSizePt;
            paraBold = state.Bold;
            paraItalic = state.Italic;
            paraUnderline = state.Underline;
        }

        int i = 0;
        int len = rtf.Length;
        while (i < len)
        {
            var ch = rtf[i];

            if (ch == '{')
            {
                stack.Push(state);
                i++;
                continue;
            }

            if (ch == '}')
            {
                if (stack.Count > 0)
                    state = stack.Pop();
                i++;
                continue;
            }

            if (ch == '\r' || ch == '\n')
            {
                i++;
                continue;
            }

            if (ch == '\\')
            {
                i++;
                if (i >= len) break;
                var next = rtf[i];

                // Control symbols (non-ASCII-letter after backslash)
                if (!char.IsAsciiLetter(next))
                {
                    i++;
                    if (next == '*')
                    {
                        state.SkipGroup = true;
                    }
                    else if (next == '\'')
                    {
                        if (i + 1 < len &&
                            int.TryParse(rtf.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var byteVal))
                        {
                            i += 2;
                            if (!state.SkipGroup)
                            {
                                CaptureStyleIfNeeded();
                                currentPara.Append(DecodeWindows1252Byte((byte)byteVal));
                            }
                        }
                    }
                    else if (!state.SkipGroup)
                    {
                        switch (next)
                        {
                            case '\\':
                            case '{':
                            case '}':
                                CaptureStyleIfNeeded();
                                currentPara.Append(next);
                                break;
                            case '~':
                                CaptureStyleIfNeeded();
                                currentPara.Append(' ');
                                break;
                            case '_':
                                CaptureStyleIfNeeded();
                                currentPara.Append('-');
                                break;
                            case '\r':
                            case '\n':
                                FlushParagraph();
                                break;
                        }
                    }
                    continue;
                }

                // Read control word
                int wordStart = i;
                while (i < len && char.IsAsciiLetter(rtf[i])) i++;
                var word = rtf[wordStart..i];

                // Optional signed numeric parameter
                int? param = null;
                if (i < len && (rtf[i] == '-' || char.IsAsciiDigit(rtf[i])))
                {
                    int numStart = i;
                    if (rtf[i] == '-') i++;
                    while (i < len && char.IsAsciiDigit(rtf[i])) i++;
                    if (int.TryParse(rtf.AsSpan(numStart, i - numStart), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                        param = parsed;
                }

                // A single space delimiter after a control word is consumed by RTF syntax
                if (i < len && rtf[i] == ' ')
                    i++;

                if (RtfIgnoredDestinations.Contains(word))
                {
                    state.SkipGroup = true;
                    continue;
                }

                if (state.SkipGroup)
                    continue;

                switch (word)
                {
                    case "par":
                    case "line":
                        FlushParagraph();
                        break;
                    case "page":
                        if (currentPara.Length > 0) FlushParagraph();
                        blocks.Add(new RtfBlock(string.Empty, state.FontSizePt, false, false, false, IsPageBreak: true));
                        break;
                    case "tab":
                        CaptureStyleIfNeeded();
                        currentPara.Append("    ");
                        break;
                    case "b":
                        state.Bold = param != 0;
                        break;
                    case "i":
                        state.Italic = param != 0;
                        break;
                    case "ul":
                        state.Underline = param != 0;
                        break;
                    case "ulnone":
                        state.Underline = false;
                        break;
                    case "plain":
                        state.Bold = false;
                        state.Italic = false;
                        state.Underline = false;
                        state.FontSizePt = 10.5;
                        break;
                    case "fs":
                        if (param is > 0)
                            state.FontSizePt = Math.Clamp(param.Value / 2.0, 8.0, 36.0);
                        break;
                    case "uc":
                        if (param is >= 0)
                            state.UnicodeSkipCount = param.Value;
                        break;
                    case "u":
                        if (param.HasValue)
                        {
                            var code = param.Value < 0 ? param.Value + 65536 : param.Value;
                            if (code >= 0 && code <= 0xFFFF)
                            {
                                CaptureStyleIfNeeded();
                                currentPara.Append((char)code);
                            }
                            // Skip fallback ANSI characters following \uN
                            var skipRemaining = state.UnicodeSkipCount;
                            while (skipRemaining > 0 && i < len)
                            {
                                if (rtf[i] == '\\' && i + 3 < len && rtf[i + 1] == '\'')
                                {
                                    i += 4;
                                    skipRemaining--;
                                }
                                else if (rtf[i] == '{' || rtf[i] == '}')
                                {
                                    break;
                                }
                                else
                                {
                                    i++;
                                    skipRemaining--;
                                }
                            }
                        }
                        break;
                    case "emdash":
                        CaptureStyleIfNeeded();
                        currentPara.Append('\u2014');
                        break;
                    case "endash":
                        CaptureStyleIfNeeded();
                        currentPara.Append('\u2013');
                        break;
                    case "lquote":
                        CaptureStyleIfNeeded();
                        currentPara.Append('\u2018');
                        break;
                    case "rquote":
                        CaptureStyleIfNeeded();
                        currentPara.Append('\u2019');
                        break;
                    case "ldblquote":
                        CaptureStyleIfNeeded();
                        currentPara.Append('\u201C');
                        break;
                    case "rdblquote":
                        CaptureStyleIfNeeded();
                        currentPara.Append('\u201D');
                        break;
                    case "bullet":
                        CaptureStyleIfNeeded();
                        currentPara.Append('\u2022');
                        break;
                }
            }
            else
            {
                if (!state.SkipGroup)
                {
                    CaptureStyleIfNeeded();
                    currentPara.Append(ch);
                }
                i++;
            }
        }

        if (currentPara.Length > 0)
            FlushParagraph();

        return blocks;
    }

    private static char DecodeWindows1252Byte(byte b) => b switch
    {
        0x80 => '\u20AC', 0x82 => '\u201A', 0x83 => '\u0192', 0x84 => '\u201E',
        0x85 => '\u2026', 0x86 => '\u2020', 0x87 => '\u2021', 0x88 => '\u02C6',
        0x89 => '\u2030', 0x8A => '\u0160', 0x8B => '\u2039', 0x8C => '\u0152',
        0x8E => '\u017D', 0x91 => '\u2018', 0x92 => '\u2019', 0x93 => '\u201C',
        0x94 => '\u201D', 0x95 => '\u2022', 0x96 => '\u2013', 0x97 => '\u2014',
        0x98 => '\u02DC', 0x99 => '\u2122', 0x9A => '\u0161', 0x9B => '\u203A',
        0x9C => '\u0153', 0x9E => '\u017E', 0x9F => '\u0178',
        _ => (char)b
    };

    public static Task ConvertTextFileToPdfAsync(
        string sourceTextPath,
        string destinationPdfPath,
        PdfPaperSizePreset paperSize = PdfPaperSizePreset.Letter,
        CancellationToken ct = default)
    {
        return RunAtomicPdfSaveAsync(destinationPdfPath, doc =>
        {
            doc.Info.Title = Path.GetFileNameWithoutExtension(sourceTextPath);
            var ext = Path.GetExtension(sourceTextPath).ToLowerInvariant();
            var content = File.ReadAllText(sourceTextPath);
            var (pageW, pageH) = PdfPageOrganizeService.GetPaperSizePoints(paperSize);

            if (ext == ".csv")
            {
                var pW = Math.Max(pageW, pageH);
                var pH = Math.Min(pageW, pageH);
                const double mX = 36.0;
                const double mY = 40.0;
                var rows = ParseCsv(content);
                var page = CreateSizedPage(doc, pW, pH);
                var gfx = XGraphics.FromPdfPage(page);
                var curY = mY;
                void NewPage()
                {
                    gfx.Dispose();
                    page = CreateSizedPage(doc, pW, pH);
                    gfx = XGraphics.FromPdfPage(page);
                    curY = mY;
                }
                try
                {
                    if (rows.Count > 0)
                        DrawTablePaginated(rows, pW - mX * 2, mX, mY, pH, ref curY, () => { NewPage(); return gfx; }, () => gfx);
                }
                finally
                {
                    gfx.Dispose();
                }
                return;
            }

            const double marginX = 54.0;
            const double marginY = 54.0;
            var contentW = pageW - marginX * 2;
            var isMarkdown = ext == ".md";
            var rawLines = content.Replace("\r\n", "\n").Split('\n');

            var curPage = CreateSizedPage(doc, pageW, pageH);
            var curGfx = XGraphics.FromPdfPage(curPage);
            var y = marginY;

            void AddNewPage()
            {
                curGfx.Dispose();
                curPage = CreateSizedPage(doc, pageW, pageH);
                curGfx = XGraphics.FromPdfPage(curPage);
                y = marginY;
            }

            try
            {
                var bodyFont = new XFont("Arial", 10.5, XFontStyleEx.Regular);
                var h1Font = new XFont("Arial", 18, XFontStyleEx.Bold);
                var h2Font = new XFont("Arial", 14, XFontStyleEx.Bold);
                var h3Font = new XFont("Arial", 12, XFontStyleEx.Bold);

                foreach (var rawLine in rawLines)
                {
                    ct.ThrowIfCancellationRequested();
                    var line = rawLine;
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        y += 8.0;
                        if (y > pageH - marginY) AddNewPage();
                        continue;
                    }

                    var font = bodyFont;
                    var indent = 0.0;
                    if (isMarkdown)
                    {
                        var trimmed = line.TrimStart();
                        if (trimmed == "---" || trimmed == "***")
                        {
                            if (y + 14 > pageH - marginY) AddNewPage();
                            curGfx.DrawLine(new XPen(XColor.FromArgb(255, 200, 200, 200), 0.7), marginX, y + 6, pageW - marginX, y + 6);
                            y += 16.0;
                            continue;
                        }
                        if (trimmed.StartsWith("### ")) { font = h3Font; line = trimmed[4..]; y += 4; }
                        else if (trimmed.StartsWith("## ")) { font = h2Font; line = trimmed[3..]; y += 6; }
                        else if (trimmed.StartsWith("# ")) { font = h1Font; line = trimmed[2..]; y += 8; }
                        else if (trimmed.StartsWith("- ") || trimmed.StartsWith("* "))
                        {
                            line = "•  " + trimmed[2..];
                            indent = 14.0;
                        }
                    }

                    var lineH = font.Size * 1.4;
                    foreach (var wrapped in WrapText(curGfx, line, font, contentW - indent))
                    {
                        if (y + lineH > pageH - marginY) AddNewPage();
                        curGfx.DrawString(wrapped, font, XBrushes.Black, new XPoint(marginX + indent, y + font.Size));
                        y += lineH;
                    }
                    y += 2.5;
                }
            }
            finally
            {
                curGfx.Dispose();
            }
        }, ct);
    }

    private static void DrawTablePaginated(
        List<List<string>> rows,
        double contentW,
        double marginX,
        double marginY,
        double pageH,
        ref double curY,
        Func<XGraphics> nextPageGfx,
        Func<XGraphics> getCurrentGfx)
    {
        var maxCols = Math.Clamp(rows.Max(r => r.Count), 1, 14);
        var colW = contentW / maxCols;
        var cellFont = new XFont("Arial", 9.0, XFontStyleEx.Regular);
        var headerCellFont = new XFont("Arial", 9.0, XFontStyleEx.Bold);
        var borderPen = new XPen(XColor.FromArgb(255, 195, 200, 208), 0.6);
        var headerFill = new XSolidBrush(XColor.FromArgb(255, 238, 242, 247));

        for (var rIdx = 0; rIdx < rows.Count; rIdx++)
        {
            var row = rows[rIdx];
            var font = rIdx == 0 ? headerCellFont : cellFont;
            var gfx = getCurrentGfx();

            var wrappedCells = new List<List<string>>(maxCols);
            var maxLines = 1;
            for (var c = 0; c < maxCols; c++)
            {
                var cellText = c < row.Count ? row[c] : string.Empty;
                var lines = WrapText(gfx, cellText, font, Math.Max(18.0, colW - 8.0));
                if (lines.Count > maxLines) maxLines = lines.Count;
                wrappedCells.Add(lines);
            }

            var rowH = Math.Max(18.0, maxLines * 12.0 + 7.0);
            if (curY + rowH > pageH - marginY)
                gfx = nextPageGfx();

            for (var c = 0; c < maxCols; c++)
            {
                var cellRect = new XRect(marginX + c * colW, curY, colW, rowH);
                if (rIdx == 0)
                    gfx.DrawRectangle(borderPen, headerFill, cellRect);
                else
                    gfx.DrawRectangle(borderPen, cellRect);

                var cellY = curY + 4.0;
                foreach (var line in wrappedCells[c])
                {
                    gfx.DrawString(line, font, XBrushes.Black, new XPoint(cellRect.X + 4.0, cellY + 9.0));
                    cellY += 12.0;
                }
            }

            curY += rowH;
        }

        curY += 8.0;
    }

    private static List<List<string>> ExtractSpreadsheetRows(WorksheetPart wsPart, string[] sharedStrings)
    {
        var result = new List<List<string>>();
        var sheetData = wsPart.Worksheet?.GetFirstChild<S.SheetData>();
        if (sheetData is null) return result;

        foreach (var row in sheetData.Elements<S.Row>())
        {
            var cells = new List<string>();
            foreach (var cell in row.Elements<S.Cell>())
            {
                var colIdx = ParseCellColumnIndex(cell.CellReference?.Value);
                if (colIdx >= 0)
                {
                    while (cells.Count < colIdx)
                        cells.Add(string.Empty);
                }

                var val = ReadSpreadsheetCellValue(cell, sharedStrings);
                if (colIdx >= 0 && colIdx < cells.Count) cells[colIdx] = val;
                else cells.Add(val);
            }

            if (cells.Any(c => !string.IsNullOrWhiteSpace(c)))
                result.Add(cells);
        }

        return result;
    }

    private static string ReadSpreadsheetCellValue(S.Cell cell, string[] sharedStrings)
    {
        if (cell.DataType?.Value == S.CellValues.InlineString)
            return cell.InlineString?.InnerText ?? string.Empty;

        var raw = cell.CellValue?.InnerText ?? cell.InnerText ?? string.Empty;
        if (cell.DataType?.Value == S.CellValues.SharedString &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ssIdx) &&
            (uint)ssIdx < (uint)sharedStrings.Length)
        {
            return sharedStrings[ssIdx];
        }
        return raw;
    }

    private static int ParseCellColumnIndex(string? cellRef)
    {
        if (string.IsNullOrWhiteSpace(cellRef)) return -1;
        var col = 0;
        var found = false;
        foreach (var ch in cellRef)
        {
            if (char.IsLetter(ch))
            {
                col = col * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
                found = true;
            }
            else break;
        }
        return found ? col - 1 : -1;
    }

    private static List<List<string>> ParseCsv(string content)
    {
        var rows = new List<List<string>>();
        foreach (var rawLine in content.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            var cells = new List<string>();
            var sb = new StringBuilder();
            var inQuotes = false;
            for (var i = 0; i < rawLine.Length; i++)
            {
                var ch = rawLine[i];
                if (ch == '"')
                {
                    if (inQuotes && i + 1 < rawLine.Length && rawLine[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuotes = !inQuotes;
                }
                else if (ch == ',' && !inQuotes)
                {
                    cells.Add(sb.ToString().Trim());
                    sb.Clear();
                }
                else
                {
                    sb.Append(ch);
                }
            }
            cells.Add(sb.ToString().Trim());
            rows.Add(cells);
        }
        return rows;
    }

    private static string ExtractParagraphText(W.Paragraph para)
    {
        var sb = new StringBuilder();
        foreach (var node in para.Descendants())
        {
            if (node is W.Text t) sb.Append(t.Text);
            else if (node is W.TabChar) sb.Append("    ");
            else if (node is W.Break b && b.Type?.Value != W.BreakValues.Page) sb.Append(' ');
        }
        return sb.ToString().Trim();
    }

    private static double ResolveDocxFontSize(string styleId, W.RunProperties? runProps)
    {
        if (runProps?.FontSize?.Val?.Value is string halfPtsStr &&
            double.TryParse(halfPtsStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var halfPts) &&
            halfPts >= 10)
        {
            return Math.Clamp(halfPts / 2.0, 8.0, 36.0);
        }

        if (styleId.Equals("Title", StringComparison.OrdinalIgnoreCase)) return 20.0;
        if (styleId.Equals("Heading1", StringComparison.OrdinalIgnoreCase)) return 16.5;
        if (styleId.Equals("Heading2", StringComparison.OrdinalIgnoreCase)) return 13.5;
        if (styleId.Equals("Heading3", StringComparison.OrdinalIgnoreCase)) return 11.5;
        return 10.5;
    }

    private static List<string> WrapText(XGraphics gfx, string text, XFont font, double maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return [string.Empty];
        var words = text.Split(' ');
        var lines = new List<string>();
        var current = new StringBuilder();

        foreach (var word in words)
        {
            var candidate = current.Length == 0 ? word : $"{current} {word}";
            if (gfx.MeasureString(candidate, font).Width <= maxWidth || current.Length == 0)
            {
                current.Clear();
                current.Append(candidate);
            }
            else
            {
                lines.Add(current.ToString());
                current.Clear();
                current.Append(word);
            }
        }

        if (current.Length > 0)
            lines.Add(current.ToString());
        return lines;
    }

    private static PdfPage CreateSizedPage(PdfDocument doc, double w, double h)
    {
        var p = doc.AddPage();
        p.Width = XUnit.FromPoint(w);
        p.Height = XUnit.FromPoint(h);
        return p;
    }

    private static Task RunAtomicPdfSaveAsync(string destinationPdfPath, Action<PdfDocument> buildDoc, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var fullDst = Path.GetFullPath(destinationPdfPath);
            var dir = Path.GetDirectoryName(fullDst);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tempOut = Path.Combine(dir ?? Path.GetTempPath(), $".winpdf_imp_{Guid.NewGuid():N}.tmp");
            try
            {
                using var doc = new PdfDocument();
                buildDoc(doc);
                if (string.IsNullOrWhiteSpace(doc.Info.Author) &&
                    !string.IsNullOrWhiteSpace(AppSettingsStore.Current.DefaultPdfAuthor))
                {
                    doc.Info.Author = AppSettingsStore.Current.DefaultPdfAuthor.Trim();
                }
                if (doc.PageCount == 0) doc.AddPage();
                PdfMetadataHelper.SaveBranded(doc, tempOut);
                File.Move(tempOut, fullDst, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                throw;
            }
        }, ct);
    }
}
