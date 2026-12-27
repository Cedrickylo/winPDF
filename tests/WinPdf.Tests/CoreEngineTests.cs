using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Annotations;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;
using Xunit;

namespace WinPdf.Tests;

public sealed class CoreEngineTests
{
    static CoreEngineTests()
    {
        GlobalFontSettings.UseWindowsFontsUnderWindows = true;
    }

    private static string CreateSamplePdf(int pageCount, bool withAnnotation = false)
    {
        var path = Path.Combine(Path.GetTempPath(), $"winpdf_test_{Guid.NewGuid():N}.pdf");
        using var doc = new PdfDocument();
        doc.Info.Title = "WinPDF Test Document";
        doc.Info.Author = "WinPDF Suite";

        var font = new XFont("Arial", 16, XFontStyleEx.Regular);
        for (var i = 0; i < pageCount; i++)
        {
            var page = doc.AddPage();
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawString($"WinPDF Page {i + 1}: Native PDFium rendering and search test.", font, XBrushes.Black, new XPoint(100, 140));
            if (i == 2)
            {
                gfx.DrawString("Special Needle Token: QUANTUM-PDF-42", font, XBrushes.Black, new XPoint(100, 190));
            }

            if (withAnnotation && i == 0)
            {
                var note = new PdfTextAnnotation
                {
                    Title = "Reviewer",
                    Contents = "Check paragraph spacing on page 1",
                    Rectangle = new PdfRectangle(new XRect(100, 620, 40, 40))
                };
                page.Annotations.Add(note);
            }
        }

        doc.Save(path);
        return path;
    }

    [Fact]
    public async Task PdfiumSession_RendersAllThemesIncludingCustomAndCrop_AndReadsAnnotations()
    {
        var pdfPath = CreateSamplePdf(pageCount: 5, withAnnotation: true);
        try
        {
            using var session = await PdfiumDocumentSession.OpenAsync(pdfPath);
            Assert.Equal(5, session.PageCount);
            Assert.Equal("WinPDF Test Document", session.Info.Title);

            using var light = await session.RenderPageAsync(0, 400, ReadingTheme.Light);
            using var dark = await session.RenderPageAsync(0, 400, ReadingTheme.Dark);
            using var sepia = await session.RenderPageAsync(0, 400, ReadingTheme.Sepia);
            using var custom = await session.RenderPageAsync(0, 400, ReadingTheme.Custom, customPalette: new ReadingColorPalette(0xFF1B2632, 0xFFE3ECF5));
            using var cropped = await session.RenderPageAsync(0, 400, ReadingTheme.Light, cropMargins: true);

            Assert.Equal(400, light.PixelWidth);
            Assert.True(light.Pixels[0] > 240);
            Assert.True(dark.Pixels[0] < 50);
            Assert.True(sepia.Pixels[2] > sepia.Pixels[0]);
            // Custom slate background should have B > R (0x32 > 0x1B)
            Assert.True(custom.Pixels[0] > custom.Pixels[2]);
            // Cropped page removes blank whitespace margins -> smaller dimensions than full 400x518 page
            Assert.True(cropped.PixelHeight < light.PixelHeight);

            var matches = await session.SearchAsync("QUANTUM-PDF-42");
            Assert.Single(matches);
            Assert.Equal(2, matches[0].PageIndex);
            Assert.Equal(3, matches[0].PageNumber);
            Assert.NotEmpty(matches[0].Rects);

            var annots = await session.GetAnnotationsAsync();
            Assert.Single(annots);
            Assert.Equal("Note", annots[0].Subtype);
            Assert.Equal("Check paragraph spacing on page 1", annots[0].Contents);
            Assert.Equal("Reviewer", annots[0].Author);
        }
        finally
        {
            if (File.Exists(pdfPath)) File.Delete(pdfPath);
        }
    }

    [Fact]
    public async Task ViewportPageCache_DisposesOffScreenPagesImmediately()
    {
        var pdfPath = CreateSamplePdf(pageCount: 6);
        try
        {
            using var session = await PdfiumDocumentSession.OpenAsync(pdfPath);
            using var cache = new ViewportPageCache(session, prefetchMargin: 1);

            var page0 = await cache.GetOrRenderAsync(0, 320, ReadingTheme.Light);
            var page1 = await cache.GetOrRenderAsync(1, 320, ReadingTheme.Light);
            var page2 = await cache.GetOrRenderAsync(2, 320, ReadingTheme.Light);
            Assert.NotNull(page0);
            Assert.NotNull(page1);
            Assert.NotNull(page2);
            Assert.Equal(3, cache.CachedPageCount);

            var evicted = cache.TrimToViewport(4, 5);
            Assert.Equal(3, evicted.Count);
            Assert.Equal(0, cache.CachedPageCount);
            Assert.True(page0!.IsDisposed);
            Assert.True(page1!.IsDisposed);
            Assert.True(page2!.IsDisposed);
        }
        finally
        {
            if (File.Exists(pdfPath)) File.Delete(pdfPath);
        }
    }

    [Fact]
    public async Task PdfCreatorService_CreatesPatternedLandscapeDraftInCache_AndDeletesCleanly()
    {
        var draft = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
            "Meeting Notes",
            BlankPaperType.Isometric,
            PdfPaperSizePreset.A4,
            Landscape: true,
            PageCount: 3));

        Assert.Equal("Meeting Notes.pdf", draft.DisplayTitle);
        Assert.True(File.Exists(draft.CacheFilePath));

        using (var session = await PdfiumDocumentSession.OpenAsync(draft.CacheFilePath))
        {
            Assert.Equal(3, session.PageCount);
            // Landscape Letter: width > height
            Assert.True(session.Pages[0].WidthPoints > session.Pages[0].HeightPoints);
        }

        PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
        Assert.False(File.Exists(draft.CacheFilePath));
    }

    [Fact]
    public async Task PdfFormAndCommentService_SavesCommentsIntoPdf_ReadableByPdfium()
    {
        var draft = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
            "Comment Test",
            BlankPaperType.Blank,
            PdfPaperSizePreset.A4,
            Landscape: false,
            PageCount: 1));
        var savedPath = Path.Combine(Path.GetTempPath(), $"winpdf_commented_{Guid.NewGuid():N}.pdf");

        try
        {
            await PdfFormAndCommentService.SaveChangesAsync(
                draft.CacheFilePath,
                savedPath,
                [],
                [new PdfCommentDraft("c1", 0, new PdfNormalizedRect(0.2, 0.2, 0.04, 0.04), "Alice", "Verify signature line", DateTimeOffset.UtcNow)]);

            using var session = await PdfiumDocumentSession.OpenAsync(savedPath);
            var annots = await session.GetAnnotationsAsync();
            Assert.Single(annots);
            Assert.Equal("Verify signature line", annots[0].Contents);
            Assert.Equal("Alice", annots[0].Author);
        }
        finally
        {
            PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
            if (File.Exists(savedPath)) File.Delete(savedPath);
        }
    }

    [Fact]
    public void AnnotationStore_SupportsAddRemoveUndoRedo()
    {
        var store = new AnnotationStore();
        Assert.False(store.CanUndo);
        Assert.False(store.CanRedo);

        var a1 = new AnnotationItem
        {
            PageIndex = 0,
            Kind = AnnotationToolKind.Highlight,
            Bounds = new PdfNormalizedRect(0.1, 0.2, 0.3, 0.04)
        };
        var a2 = new AnnotationItem
        {
            PageIndex = 0,
            Kind = AnnotationToolKind.Rectangle,
            Bounds = new PdfNormalizedRect(0.4, 0.5, 0.2, 0.1)
        };

        store.Add(a1);
        store.Add(a2);
        Assert.Equal(2, store.Items.Count);
        Assert.True(store.CanUndo);

        Assert.True(store.Undo());
        Assert.Single(store.Items);
        Assert.True(store.CanRedo);

        Assert.True(store.Redo());
        Assert.Equal(2, store.Items.Count);

        Assert.True(store.RemoveById(a1.Id));
        Assert.Single(store.Items);
        Assert.True(store.Undo());
        Assert.Equal(2, store.Items.Count);
    }

    [Fact]
    public async Task PdfAnnotationSaver_SavesAndFlattensAllM2AnnotationsCleanly()
    {
        var draft = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
            "Annotate Test",
            BlankPaperType.Blank,
            PdfPaperSizePreset.A4,
            Landscape: false,
            PageCount: 1));
        var savedPath = Path.Combine(Path.GetTempPath(), $"winpdf_annot_{Guid.NewGuid():N}.pdf");
        var flattenedPath = Path.Combine(Path.GetTempPath(), $"winpdf_flat_{Guid.NewGuid():N}.pdf");

        try
        {
            var items = new List<AnnotationItem>
            {
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.Highlight,
                    Bounds = new PdfNormalizedRect(0.1, 0.1, 0.4, 0.05),
                    ColorArgb = 0xFFFFD400,
                    Opacity = 0.45
                },
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.Ink,
                    Bounds = new PdfNormalizedRect(0.1, 0.25, 0.3, 0.1),
                    ColorArgb = 0xFFD93025,
                    StrokeWidth = 3.0,
                    Strokes =
                    [
                        [new NormalizedPoint(0.1, 0.25), new NormalizedPoint(0.25, 0.30), new NormalizedPoint(0.4, 0.35)]
                    ]
                },
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.Arrow,
                    Bounds = new PdfNormalizedRect(0.5, 0.2, 0.2, 0.15),
                    Strokes = [[new NormalizedPoint(0.5, 0.2), new NormalizedPoint(0.7, 0.35)]],
                    ColorArgb = 0xFF0078D4,
                    StrokeWidth = 2.5
                },
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.TextBox,
                    Bounds = new PdfNormalizedRect(0.1, 0.45, 0.35, 0.06),
                    ColorArgb = 0xFF141416,
                    FontSize = 14,
                    Text = "Approved for Q4 release"
                },
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.StickyNote,
                    Bounds = new PdfNormalizedRect(0.8, 0.15, 0.04, 0.04),
                    ColorArgb = 0xFFFFD400,
                    Author = "QA",
                    Text = "Signed off"
                },
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.Signature,
                    Bounds = new PdfNormalizedRect(0.15, 0.65, 0.25, 0.08),
                    ColorArgb = 0xFF0B3B8C,
                    StrokeWidth = 2.2,
                    Text = "My Signature",
                    Strokes =
                    [
                        [new NormalizedPoint(0.15, 0.70), new NormalizedPoint(0.25, 0.66), new NormalizedPoint(0.40, 0.72)]
                    ]
                }
            };

            // 1. Standard save (preserves interactive sticky note annotation + vector markup)
            await PdfAnnotationSaver.SaveAsync(draft.CacheFilePath, savedPath, items, [], [], flatten: false);
            using (var savedSession = await PdfiumDocumentSession.OpenAsync(savedPath))
            {
                var annots = await savedSession.GetAnnotationsAsync();
                Assert.Single(annots);
                Assert.Equal("Signed off", annots[0].Contents);
                var matches = await savedSession.SearchAsync("Approved for Q4 release");
                Assert.Single(matches);
            }

            // 2. Flatten save (burns all annotations into content stream and strips interactive /Annots)
            await PdfAnnotationSaver.SaveAsync(savedPath, flattenedPath, items, [], [], flatten: true);
            using (var flatSession = await PdfiumDocumentSession.OpenAsync(flattenedPath))
            {
                var annots = await flatSession.GetAnnotationsAsync();
                Assert.Empty(annots);

                // Verify flattened pixels are visibly rendered on the blank page (non-white pixels exist)
                using var bmp = await flatSession.RenderPageAsync(0, 400, ReadingTheme.Light);
                var hasInkPixels = false;
                for (var i = 0; i < bmp.Pixels.Length; i += 4)
                {
                    if (bmp.Pixels[i] < 230 || bmp.Pixels[i + 1] < 230 || bmp.Pixels[i + 2] < 230)
                    {
                        hasInkPixels = true;
                        break;
                    }
                }
                Assert.True(hasInkPixels);
            }
        }
        finally
        {
            PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
            if (File.Exists(savedPath)) File.Delete(savedPath);
            if (File.Exists(flattenedPath)) File.Delete(flattenedPath);
        }
    }
}
