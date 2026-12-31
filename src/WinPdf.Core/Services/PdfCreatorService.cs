using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace WinPdf.Core.Services;

public enum BlankPaperType
{
    Blank = 0,
    Lined = 1,
    Grid = 2,
    Dotted = 3,
    Graph = 4,
    Isometric = 5,
    Music = 6
}

public enum PdfPaperSizePreset
{
    Letter = 0,
    Folio = 1,
    Legal = 2,
    Tabloid = 3,
    Executive = 4,
    Statement = 5,
    A0 = 6,
    A1 = 7,
    A2 = 8,
    A3 = 9,
    A4 = 10,
    A5 = 11,
    A6 = 12,
    B4 = 13,
    B5 = 14
}

public sealed record CreateBlankPdfOptions(
    string Title,
    BlankPaperType PaperType,
    PdfPaperSizePreset PageSize,
    bool Landscape,
    int PageCount,
    string? Author = null,
    string? Subject = null,
    string? Keywords = null);

public sealed record CreatedDraftResult(string CacheFilePath, string DisplayTitle);

/// <summary>
/// Creates new blank/patterned PDFs and Image-to-PDF documents strictly in a temporary cache folder
/// (never permanently saved until the user explicitly saves).
/// </summary>
public static class PdfCreatorService
{
    static PdfCreatorService()
    {
        GlobalFontSettings.UseWindowsFontsUnderWindows = true;
    }

    private static string AppDataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPdf");

    public static string DraftCacheDirectory
    {
        get
        {
            var dir = Path.Combine(AppDataRoot, "Cache", "Drafts");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string LegacyDraftDirectory => Path.Combine(AppDataRoot, "Drafts");

    public static string EditStageCacheDirectory => Path.Combine(AppDataRoot, "DraftCache");

    public static bool IsLegacyDraftPath(string? filePath) => IsPathInsideDirectory(filePath, LegacyDraftDirectory);

    public static bool IsInternalDraftPath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        return IsPathInsideDirectory(filePath, DraftCacheDirectory)
            || IsPathInsideDirectory(filePath, LegacyDraftDirectory)
            || IsPathInsideDirectory(filePath, EditStageCacheDirectory)
            || IsPathInsideDirectory(filePath, RecoveryStore.RecoveryRootDirectory);
    }

    private static bool IsPathInsideDirectory(string? filePath, string directory)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        try
        {
            var fullFile = Path.GetFullPath(filePath);
            var fullDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullFile.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static long GetDraftCacheSizeBytes()
    {
        long total = 0;
        foreach (var dir in new[] { DraftCacheDirectory, EditStageCacheDirectory })
        {
            try
            {
                if (Directory.Exists(dir))
                    total += Directory.EnumerateFiles(dir).Sum(f => new FileInfo(f).Length);
            }
            catch
            {
            }
        }
        return total;
    }

    public static int ClearUnusedDraftCache()
    {
        var deleted = 0;
        foreach (var dir in new[] { DraftCacheDirectory, EditStageCacheDirectory })
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    try
                    {
                        File.Delete(file);
                        deleted++;
                    }
                    catch
                    {
                        // Skip files locked by currently open tabs
                    }
                }
            }
            catch
            {
            }
        }
        return deleted;
    }

    public static CreatedDraftResult CreateBlankDraft(CreateBlankPdfOptions options)
    {
        var title = string.IsNullOrWhiteSpace(options.Title) ? "Untitled" : SanitizeTitle(options.Title);
        var pageCount = Math.Clamp(options.PageCount, 1, 500);
        var cachePath = Path.Combine(DraftCacheDirectory, $"{Guid.NewGuid():N}.pdf");

        using var doc = new PdfDocument();
        PdfMetadataHelper.ApplyCreationMetadata(doc, title, options.Author, options.Subject, options.Keywords);

        var (ptW, ptH) = GetPaperSizePoints(options.PageSize);

        for (var i = 0; i < pageCount; i++)
        {
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(options.Landscape ? ptH : ptW);
            page.Height = XUnit.FromPoint(options.Landscape ? ptW : ptH);

            if (options.PaperType != BlankPaperType.Blank)
            {
                using var gfx = XGraphics.FromPdfPage(page);
                DrawPaperPattern(gfx, page.Width.Point, page.Height.Point, options.PaperType);
            }
        }

        PdfMetadataHelper.SaveBranded(doc, cachePath);
        return new CreatedDraftResult(cachePath, $"{title}.pdf");
    }

    private static (double WidthPt, double HeightPt) GetPaperSizePoints(PdfPaperSizePreset preset)
    {
        const double mm = 72.0 / 25.4;
        return preset switch
        {
            PdfPaperSizePreset.Letter => (612, 792),              // 8.5 x 11 in
            PdfPaperSizePreset.Folio => (612, 936),               // 8.5 x 13 in
            PdfPaperSizePreset.Legal => (612, 1008),              // 8.5 x 14 in
            PdfPaperSizePreset.Tabloid => (792, 1224),            // 11 x 17 in
            PdfPaperSizePreset.Executive => (522, 756),           // 7.25 x 10.5 in
            PdfPaperSizePreset.Statement => (396, 612),           // 5.5 x 8.5 in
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

    public static async Task<CreatedDraftResult> CreateFromImageDraftAsync(
        string imagePath,
        string title,
        string? author = null,
        string? subject = null,
        string? keywords = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);
        if (!File.Exists(imagePath))
            throw new FileNotFoundException("Image file not found.", imagePath);

        var safeTitle = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(imagePath) : SanitizeTitle(title);
        var cachePath = Path.Combine(DraftCacheDirectory, $"{Guid.NewGuid():N}.pdf");

        byte[] pngBytes;
        int pixelW;
        int pixelH;
        {
            var storageFile = await StorageFile.GetFileFromPathAsync(imagePath);
            using var inStream = await storageFile.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(inStream);
            pixelW = (int)decoder.PixelWidth;
            pixelH = (int)decoder.PixelHeight;

            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            using var memStream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, memStream);
            encoder.SetSoftwareBitmap(softwareBitmap);
            await encoder.FlushAsync();

            memStream.Seek(0);
            pngBytes = new byte[memStream.Size];
            using var reader = new DataReader(memStream);
            await reader.LoadAsync((uint)pngBytes.Length);
            reader.ReadBytes(pngBytes);
        }

        await Task.Run(() =>
        {
            using var doc = new PdfDocument();
            PdfMetadataHelper.ApplyCreationMetadata(doc, safeTitle, author, subject, keywords);
            var page = doc.AddPage();

            const double maxDim = 792.0;
            double scale = Math.Min(maxDim / Math.Max(1, pixelW), maxDim / Math.Max(1, pixelH));
            double ptW = Math.Max(72.0, pixelW * scale);
            double ptH = Math.Max(72.0, pixelH * scale);
            page.Width = XUnit.FromPoint(ptW);
            page.Height = XUnit.FromPoint(ptH);

            using var ms = new MemoryStream(pngBytes, writable: false);
            using var xImg = XImage.FromStream(ms);
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawImage(xImg, 0, 0, ptW, ptH);

            PdfMetadataHelper.SaveBranded(doc, cachePath);
        });

        return new CreatedDraftResult(cachePath, $"{safeTitle}.pdf");
    }

    public static void TryDeleteDraftFile(string? cacheFilePath)
    {
        if (string.IsNullOrWhiteSpace(cacheFilePath)) return;
        try
        {
            if ((IsPathInsideDirectory(cacheFilePath, DraftCacheDirectory) ||
                 IsPathInsideDirectory(cacheFilePath, EditStageCacheDirectory)) &&
                File.Exists(cacheFilePath))
            {
                File.Delete(cacheFilePath);
            }
        }
        catch
        {
        }
    }

    public static void TryDeleteLegacyDraftFile(string? legacyDraftPath)
    {
        if (string.IsNullOrWhiteSpace(legacyDraftPath)) return;
        try
        {
            if (IsLegacyDraftPath(legacyDraftPath) && File.Exists(legacyDraftPath))
            {
                File.Delete(legacyDraftPath);
            }
        }
        catch
        {
        }
    }

    private static string SanitizeTitle(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(title.Trim().Where(c => !invalid.Contains(c)).ToArray());
        if (cleaned.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[..^4];
        return string.IsNullOrWhiteSpace(cleaned) ? "Untitled" : cleaned;
    }

    private static void DrawPaperPattern(XGraphics gfx, double w, double h, BlankPaperType type)
    {
        const double margin = 36.0;
        var lightPen = new XPen(XColor.FromArgb(255, 205, 214, 224), 0.6);
        var accentPen = new XPen(XColor.FromArgb(255, 224, 154, 154), 0.8);
        var boldGridPen = new XPen(XColor.FromArgb(255, 175, 190, 208), 0.9);
        var dotBrush = new XSolidBrush(XColor.FromArgb(255, 170, 178, 188));

        switch (type)
        {
            case BlankPaperType.Lined:
                gfx.DrawLine(accentPen, margin + 28, 0, margin + 28, h);
                for (double y = margin + 36; y < h - margin; y += 24)
                    gfx.DrawLine(lightPen, margin, y, w - margin, y);
                break;

            case BlankPaperType.Grid:
                for (double x = margin; x <= w - margin; x += 18)
                    gfx.DrawLine(lightPen, x, margin, x, h - margin);
                for (double y = margin; y <= h - margin; y += 18)
                    gfx.DrawLine(lightPen, margin, y, w - margin, y);
                break;

            case BlankPaperType.Graph:
                int col = 0;
                for (double x = margin; x <= w - margin; x += 12, col++)
                    gfx.DrawLine(col % 5 == 0 ? boldGridPen : lightPen, x, margin, x, h - margin);
                int row = 0;
                for (double y = margin; y <= h - margin; y += 12, row++)
                    gfx.DrawLine(row % 5 == 0 ? boldGridPen : lightPen, margin, y, w - margin, y);
                break;

            case BlankPaperType.Dotted:
                for (double y = margin; y <= h - margin; y += 18)
                    for (double x = margin; x <= w - margin; x += 18)
                        gfx.DrawEllipse(dotBrush, x - 0.8, y - 0.8, 1.6, 1.6);
                break;

            case BlankPaperType.Isometric:
            {
                // Clip cleanly inside printable margin box and draw 30°/150°/vertical isometric engineering grid
                gfx.Save();
                var clipRect = new XRect(margin, margin, Math.Max(10, w - 2 * margin), Math.Max(10, h - 2 * margin));
                gfx.IntersectClip(clipRect);

                const double step = 20.0;
                double dx = step * Math.Sqrt(3) / 2.0; // horizontal spacing between vertical lines
                double slope = 1.0 / Math.Sqrt(3);    // tan(30°)

                for (double x = clipRect.Left; x <= clipRect.Right + dx; x += dx)
                    gfx.DrawLine(lightPen, x, clipRect.Top, x, clipRect.Bottom);

                double spanX = clipRect.Width;
                double maxOffset = clipRect.Height + spanX * slope;
                for (double y0 = -spanX * slope; y0 <= maxOffset; y0 += step)
                {
                    gfx.DrawLine(lightPen, clipRect.Left, clipRect.Top + y0, clipRect.Right, clipRect.Top + y0 + spanX * slope);
                    gfx.DrawLine(lightPen, clipRect.Left, clipRect.Top + y0 + spanX * slope, clipRect.Right, clipRect.Top + y0);
                }

                gfx.Restore();
                break;
            }

            case BlankPaperType.Music:
                var staffPen = new XPen(XColor.FromArgb(255, 110, 118, 128), 0.65);
                for (double top = margin + 24; top + 32 < h - margin; top += 68)
                {
                    for (int line = 0; line < 5; line++)
                    {
                        double y = top + line * 6.5;
                        gfx.DrawLine(staffPen, margin, y, w - margin, y);
                    }
                }
                break;
        }
    }
}
