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

            // 1. Standard save (preserves interactive sticky note + native Highlight annotation)
            await PdfAnnotationSaver.SaveAsync(draft.CacheFilePath, savedPath, items, [], [], flatten: false);
            using (var savedSession = await PdfiumDocumentSession.OpenAsync(savedPath))
            {
                var annots = await savedSession.GetAnnotationsAsync();
                Assert.Contains(annots, a => a.Contents == "Signed off");
                Assert.Contains(annots, a => a.Subtype == "Highlight");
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

    [Fact]
    public async Task PdfDocumentEditService_AppliesWatermarkPageNumbersHeaderFooterAttachAndPassword()
    {
        var draft = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
            "Edit Tools Test",
            BlankPaperType.Blank,
            PdfPaperSizePreset.A4,
            Landscape: false,
            PageCount: 2));

        var watermarked = Path.Combine(Path.GetTempPath(), $"winpdf_wm_{Guid.NewGuid():N}.pdf");
        var numbered = Path.Combine(Path.GetTempPath(), $"winpdf_num_{Guid.NewGuid():N}.pdf");
        var headered = Path.Combine(Path.GetTempPath(), $"winpdf_hf_{Guid.NewGuid():N}.pdf");
        var attached = Path.Combine(Path.GetTempPath(), $"winpdf_att_{Guid.NewGuid():N}.pdf");
        var locked = Path.Combine(Path.GetTempPath(), $"winpdf_lock_{Guid.NewGuid():N}.pdf");
        var unlocked = Path.Combine(Path.GetTempPath(), $"winpdf_unlock_{Guid.NewGuid():N}.pdf");
        var sampleAttachment = Path.Combine(Path.GetTempPath(), $"winpdf_note_{Guid.NewGuid():N}.txt");
        File.WriteAllText(sampleAttachment, "Embedded attachment payload");

        try
        {
            await PdfDocumentEditService.ApplyWatermarkAsync(draft.CacheFilePath, watermarked, new WatermarkOptions("INTERNAL-WM"));
            await PdfDocumentEditService.ApplyPageNumbersAsync(watermarked, numbered, new PageNumberOptions(PageNumberPosition.BottomCenter, PageNumberFormat.PageNumberOfTotal, 1));
            await PdfDocumentEditService.ApplyHeaderFooterAsync(numbered, headered, new HeaderFooterOptions(HeaderCenter: "WinPDF Spec", FooterRight: "Page {page}/{total}"));
            await PdfDocumentEditService.AttachFileAsync(headered, attached, sampleAttachment, 0, new PdfNormalizedRect(0.85, 0.08, 0.04, 0.04));

            using (var session = await PdfiumDocumentSession.OpenAsync(attached))
            {
                Assert.Equal(2, session.PageCount);
                Assert.NotEmpty(await session.SearchAsync("INTERNAL-WM"));
                Assert.NotEmpty(await session.SearchAsync("Page 1 of 2"));
                Assert.NotEmpty(await session.SearchAsync("WinPDF Spec"));
                var annots = await session.GetAnnotationsAsync();
                Assert.Contains(annots, a => a.Contents.Contains(Path.GetFileName(sampleAttachment), StringComparison.OrdinalIgnoreCase));
            }

            // Password protect & verify PDFium demands password, then unlock & verify opens without password
            await PdfDocumentEditService.ProtectWithPasswordAsync(attached, locked, "secret123");
            await Assert.ThrowsAsync<PdfPasswordRequiredException>(() => PdfiumDocumentSession.OpenAsync(locked));
            using (var lockedSession = await PdfiumDocumentSession.OpenAsync(locked, "secret123"))
            {
                Assert.Equal(2, lockedSession.PageCount);
            }

            await PdfDocumentEditService.RemovePasswordAsync(locked, unlocked, "secret123");
            using (var unlockedSession = await PdfiumDocumentSession.OpenAsync(unlocked))
            {
                Assert.Equal(2, unlockedSession.PageCount);
            }
        }
        finally
        {
            PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
            foreach (var f in new[] { watermarked, numbered, headered, attached, locked, unlocked, sampleAttachment })
            {
                if (File.Exists(f)) File.Delete(f);
            }
        }
    }

    [Fact]
    public async Task TextMarkup_SnapsStrictlyToPdfText_RejectsBlankMargins_AndSavesNativePdfMarkup()
    {
        var pdfPath = CreateSamplePdf(pageCount: 1);
        var savedPath = Path.Combine(Path.GetTempPath(), $"winpdf_textmarkup_{Guid.NewGuid():N}.pdf");

        try
        {
            using (var session = await PdfiumDocumentSession.OpenAsync(pdfPath))
            {
                // 1. Blank bottom-right corner of the page has NO text -> must return empty LineRects
                var blankHit = session.GetTextSelection(0, 0.70, 0.75, 0.92, 0.88);
                Assert.Empty(blankHit.LineRects);

                // 2. Drag across the sample text line at y ~ 140pt on a 792pt page (~0.16..0.20)
                var textHit = session.GetTextSelection(0, 0.14, 0.15, 0.65, 0.21);
                Assert.NotEmpty(textHit.LineRects);
                Assert.Contains("WinPDF", textHit.SelectedText, StringComparison.OrdinalIgnoreCase);

                // 3. Save native PDF /Highlight & /Underline annotations and verify PDFium reads them back
                var items = new List<AnnotationItem>
                {
                    new()
                    {
                        PageIndex = 0,
                        Kind = AnnotationToolKind.Highlight,
                        Bounds = textHit.LineRects[0],
                        TextRects = [.. textHit.LineRects],
                        ColorArgb = 0xFFFFD400,
                        Text = textHit.SelectedText
                    },
                    new()
                    {
                        PageIndex = 0,
                        Kind = AnnotationToolKind.Underline,
                        Bounds = textHit.LineRects[0],
                        TextRects = [.. textHit.LineRects],
                        ColorArgb = 0xFF0078D4,
                        Text = textHit.SelectedText
                    }
                };

                await PdfAnnotationSaver.SaveAsync(pdfPath, savedPath, items, [], [], flatten: false);
            }

            using (var reopened = await PdfiumDocumentSession.OpenAsync(savedPath))
            {
                var annots = await reopened.GetAnnotationsAsync();
                Assert.Contains(annots, a => a.Subtype == "Highlight");
                Assert.Contains(annots, a => a.Subtype == "Underline");
            }
        }
        finally
        {
            if (File.Exists(pdfPath)) File.Delete(pdfPath);
            if (File.Exists(savedPath)) File.Delete(savedPath);
        }
    }

    [Fact]
    public async Task Links_SupportOptionalDisplayText_AndResolveViaPdfiumHitTest()
    {
        var draft = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
            "Links Test",
            BlankPaperType.Blank,
            PdfPaperSizePreset.A4,
            Landscape: false,
            PageCount: 2));
        var savedPath = Path.Combine(Path.GetTempPath(), $"winpdf_links_{Guid.NewGuid():N}.pdf");

        try
        {
            var items = new List<AnnotationItem>
            {
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.Link,
                    Bounds = new PdfNormalizedRect(0.15, 0.20, 0.30, 0.05),
                    LinkUrl = "https://example.com/docs",
                    LinkDisplayText = "Open Documentation",
                    ColorArgb = 0xFF0066CC,
                    FontSize = 14
                },
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.Link,
                    Bounds = new PdfNormalizedRect(0.15, 0.40, 0.25, 0.05),
                    LinkPageIndex = 1,
                    LinkDisplayText = null // Invisible hotspot
                }
            };

            await PdfAnnotationSaver.SaveAsync(draft.CacheFilePath, savedPath, items, [], [], flatten: false);

            using var session = await PdfiumDocumentSession.OpenAsync(savedPath);

            // 1. Custom display text is rendered and searchable
            Assert.NotEmpty(await session.SearchAsync("Open Documentation"));

            // 2. Hit-testing the web link returns the exact URI
            var webHit = session.GetLinkAtPoint(0, 0.25, 0.22);
            Assert.NotNull(webHit);
            Assert.Equal("https://example.com/docs", webHit!.Url);

            // 3. Hit-testing the blank/invisible internal link resolves to page index 1
            var pageHit = session.GetLinkAtPoint(0, 0.25, 0.42);
            Assert.NotNull(pageHit);
            Assert.Equal(1, pageHit!.TargetPageIndex);

            // 4. Empty area has no link
            Assert.Null(session.GetLinkAtPoint(0, 0.85, 0.85));
        }
        finally
        {
            PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
            if (File.Exists(savedPath)) File.Delete(savedPath);
        }
    }

    [Fact]
    public async Task PasswordLockedPdf_OpensWithPassword_SupportsUnicodePath_AndSavesAnnotations()
    {
        var draft = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
            "Secret Doc",
            BlankPaperType.Blank,
            PdfPaperSizePreset.A4,
            Landscape: false,
            PageCount: 1));
        var lockedPath = Path.Combine(Path.GetTempPath(), $"winpdf_🔒_résumé_{Guid.NewGuid():N}.pdf");
        var annotatedPath = Path.Combine(Path.GetTempPath(), $"winpdf_locked_out_{Guid.NewGuid():N}.pdf");

        try
        {
            await PdfDocumentEditService.ProtectWithPasswordAsync(draft.CacheFilePath, lockedPath, "Pass#2026");

            // 1. Wrong/empty password throws PdfPasswordRequiredException
            await Assert.ThrowsAsync<PdfPasswordRequiredException>(() => PdfiumDocumentSession.OpenAsync(lockedPath));
            await Assert.ThrowsAsync<PdfPasswordRequiredException>(() => PdfiumDocumentSession.OpenAsync(lockedPath, "wrong"));

            // 2. Correct password opens cleanly (even on Unicode filename!)
            using (var session = await PdfiumDocumentSession.OpenAsync(lockedPath, "Pass#2026"))
            {
                Assert.True(session.IsPasswordProtected);
                Assert.Equal(1, session.PageCount);
            }

            // 3. Saving annotations on a password-protected PDF succeeds when password is supplied
            var items = new List<AnnotationItem>
            {
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.AddText,
                    Bounds = new PdfNormalizedRect(0.2, 0.2, 0.3, 0.05),
                    Text = "Unlocked & edited",
                    ColorArgb = 0xFF141416,
                    FontSize = 14
                }
            };
            await PdfAnnotationSaver.SaveAsync(lockedPath, annotatedPath, items, [], [], flatten: false, password: "Pass#2026");

            using (var reopened = await PdfiumDocumentSession.OpenAsync(annotatedPath, "Pass#2026"))
            {
                Assert.NotEmpty(await reopened.SearchAsync("Unlocked & edited"));
            }
        }
        finally
        {
            PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
            if (File.Exists(lockedPath)) File.Delete(lockedPath);
            if (File.Exists(annotatedPath)) File.Delete(annotatedPath);
        }
    }

    [Fact]
    public async Task PdfiumSession_HideAnnotationsFlag_OmitsEmbeddedPdfAnnotations()
    {
        var draft = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
            "Hide Annots Test",
            BlankPaperType.Blank,
            PdfPaperSizePreset.A4,
            Landscape: false,
            PageCount: 1));
        var savedPath = Path.Combine(Path.GetTempPath(), $"winpdf_hideannots_{Guid.NewGuid():N}.pdf");

        try
        {
            var items = new List<AnnotationItem>
            {
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.StickyNote,
                    Bounds = new PdfNormalizedRect(0.3, 0.3, 0.08, 0.08),
                    ColorArgb = 0xFFFFD400,
                    Author = "Reviewer",
                    Text = "Hidden when toggle is ON"
                }
            };

            await PdfAnnotationSaver.SaveAsync(draft.CacheFilePath, savedPath, items, [], [], flatten: false);

            using var session = await PdfiumDocumentSession.OpenAsync(savedPath);
            using var withAnnots = await session.RenderPageAsync(0, 400, ReadingTheme.Light, hideAnnotations: false);
            using var withoutAnnots = await session.RenderPageAsync(0, 400, ReadingTheme.Light, hideAnnotations: true);

            static int CountNonWhitePixels(RenderedPageBitmap bmp)
            {
                var count = 0;
                for (var i = 0; i < bmp.Pixels.Length; i += 4)
                {
                    if (bmp.Pixels[i] < 245 || bmp.Pixels[i + 1] < 245 || bmp.Pixels[i + 2] < 245)
                        count++;
                }
                return count;
            }

            Assert.True(CountNonWhitePixels(withAnnots) > 20);
            Assert.Equal(0, CountNonWhitePixels(withoutAnnots));
        }
        finally
        {
            PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
            if (File.Exists(savedPath)) File.Delete(savedPath);
        }
    }

    [Fact]
    public async Task Attachments_AttachMultipleIncludingOpenFile_ListExtractAndRemove()
    {
        var draft = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
            "Attachment Lifecycle",
            BlankPaperType.Blank,
            PdfPaperSizePreset.A4,
            Landscape: false,
            PageCount: 1));
        var step1 = Path.Combine(Path.GetTempPath(), $"winpdf_att1_{Guid.NewGuid():N}.pdf");
        var step2 = Path.Combine(Path.GetTempPath(), $"winpdf_att2_{Guid.NewGuid():N}.pdf");
        var step3 = Path.Combine(Path.GetTempPath(), $"winpdf_att3_{Guid.NewGuid():N}.pdf");
        var fileA = Path.Combine(Path.GetTempPath(), $"report_résumé_{Guid.NewGuid():N}.txt");
        var fileB = Path.Combine(Path.GetTempPath(), $"data_{Guid.NewGuid():N}.bin");
        var extractedA = Path.Combine(Path.GetTempPath(), $"extracted_{Guid.NewGuid():N}.txt");

        var payloadA = System.Text.Encoding.UTF8.GetBytes("Quarterly revenue table — 2026");
        var payloadB = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x42, 0x99 };
        File.WriteAllBytes(fileA, payloadA);
        File.WriteAllBytes(fileB, payloadB);

        try
        {
            // Keep fileA open for reading in another handle to prove FileShare.ReadWrite works!
            using (var lockStream = new FileStream(fileA, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                await PdfDocumentEditService.AttachFileAsync(draft.CacheFilePath, step1, fileA, 0, new PdfNormalizedRect(0.85, 0.08, 0.04, 0.04));
            }

            // Attach a second binary file onto a PDF that ALREADY has /Annots and /Names/EmbeddedFiles
            await PdfDocumentEditService.AttachFileAsync(step1, step2, fileB, 0, new PdfNormalizedRect(0.80, 0.08, 0.04, 0.04));

            var list = await PdfDocumentEditService.ListAttachmentsAsync(step2);
            Assert.Equal(2, list.Count);
            Assert.Contains(list, e => e.FileName == Path.GetFileName(fileA) && e.SizeBytes == payloadA.Length);
            Assert.Contains(list, e => e.FileName == Path.GetFileName(fileB) && e.SizeBytes == payloadB.Length);

            // Extract and verify byte-for-byte equality
            await PdfDocumentEditService.ExtractAttachmentAsync(step2, Path.GetFileName(fileA), extractedA);
            Assert.Equal(payloadA, File.ReadAllBytes(extractedA));

            // Remove fileA and confirm only fileB remains
            await PdfDocumentEditService.RemoveAttachmentAsync(step2, step3, Path.GetFileName(fileA));
            var remaining = await PdfDocumentEditService.ListAttachmentsAsync(step3);
            Assert.Single(remaining);
            Assert.Equal(Path.GetFileName(fileB), remaining[0].FileName);

            // Also verify batch multi-file AttachFilesToDocumentAsync + multiple pins + move + unpin!
            var multiOut = Path.Combine(Path.GetTempPath(), $"winpdf_multi_att_{Guid.NewGuid():N}.pdf");
            var pinnedOut = Path.Combine(Path.GetTempPath(), $"winpdf_pinned_att_{Guid.NewGuid():N}.pdf");
            var unpinnedOut = Path.Combine(Path.GetTempPath(), $"winpdf_unpinned_att_{Guid.NewGuid():N}.pdf");
            try
            {
                await PdfDocumentEditService.AttachFilesToDocumentAsync(draft.CacheFilePath, multiOut, [fileA, fileB]);
                var multiList = await PdfDocumentEditService.ListAttachmentsAsync(multiOut);
                Assert.Equal(2, multiList.Count);
                Assert.All(multiList, e => Assert.Null(e.PageIndex));

                // Place two separate paperclips for two different files on page 0
                await PdfDocumentEditService.PlaceAttachmentPinAsync(multiOut, pinnedOut, [Path.GetFileName(fileA), Path.GetFileName(fileB)], 0, 0.30, 0.50);
                var pinnedList = await PdfDocumentEditService.ListAttachmentsAsync(pinnedOut);
                Assert.Equal(2, pinnedList.Count);
                Assert.All(pinnedList, e => Assert.Equal(0, e.PageIndex));

                // Unpin fileA -> paperclip removed from page, but attached file stays in document
                await PdfDocumentEditService.RemoveAttachmentPinAsync(pinnedOut, unpinnedOut, Path.GetFileName(fileA));
                var afterUnpin = await PdfDocumentEditService.ListAttachmentsAsync(unpinnedOut);
                Assert.Equal(2, afterUnpin.Count);
                Assert.Contains(afterUnpin, e => e.FileName == Path.GetFileName(fileA) && e.PageIndex == null);
                Assert.Contains(afterUnpin, e => e.FileName == Path.GetFileName(fileB) && e.PageIndex == 0);
            }
            finally
            {
                if (File.Exists(multiOut)) File.Delete(multiOut);
                if (File.Exists(pinnedOut)) File.Delete(pinnedOut);
                if (File.Exists(unpinnedOut)) File.Delete(unpinnedOut);
            }
        }
        finally
        {
            PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
            foreach (var f in new[] { step1, step2, step3, fileA, fileB, extractedA })
            {
                if (File.Exists(f)) File.Delete(f);
            }
        }
    }
}
