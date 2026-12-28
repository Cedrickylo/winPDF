using System.Xml.Linq;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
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
    public void AnnotationStore_SupportsMoveResizePropertyEditBatchAndNoOpMutations()
    {
        var store = new AnnotationStore();
        var ink = new AnnotationItem
        {
            PageIndex = 0,
            Kind = AnnotationToolKind.Ink,
            Bounds = new PdfNormalizedRect(0.10, 0.20, 0.20, 0.10),
            ColorArgb = 0xFFD93025,
            StrokeWidth = 2.5,
            Opacity = 1.0,
            FontSize = 13.0,
            Text = "Initial",
            Strokes = [[new NormalizedPoint(0.10, 0.20), new NormalizedPoint(0.30, 0.30)]]
        };
        store.Add(ink);

        // No-op mutation must not push onto Undo stack
        var noopSnap = AnnotationStore.CaptureSnapshot(ink);
        Assert.False(store.RecordMutation(ink, noopSnap, "No-op"));
        Assert.Equal($"Add {ink.DisplayKind}", store.UndoDescription);

        // Move (bounds + stroke points)
        var beforeMove = AnnotationStore.CaptureSnapshot(ink);
        ink.Bounds = new PdfNormalizedRect(0.40, 0.50, 0.20, 0.10);
        ink.Strokes[0][0] = new NormalizedPoint(0.40, 0.50);
        ink.Strokes[0][1] = new NormalizedPoint(0.60, 0.60);
        Assert.True(store.RecordMutation(ink, beforeMove, "Move Ink"));
        Assert.Equal("Move Ink", store.UndoDescription);

        // Resize + FontSize
        var beforeResize = AnnotationStore.CaptureSnapshot(ink);
        ink.Bounds = new PdfNormalizedRect(0.40, 0.50, 0.35, 0.20);
        ink.FontSize = 20.0;
        Assert.True(store.RecordMutation(ink, beforeResize, "Resize Ink"));

        // Color / Opacity / Text
        var beforeStyle = AnnotationStore.CaptureSnapshot(ink);
        ink.ColorArgb = 0xFF0078D4;
        ink.Opacity = 0.5;
        ink.Text = "Updated";
        Assert.True(store.RecordMutation(ink, beforeStyle, "Edit Style"));

        // Undo style
        Assert.True(store.Undo());
        Assert.Equal(0xFFD93025u, ink.ColorArgb);
        Assert.Equal(1.0, ink.Opacity);
        Assert.Equal("Initial", ink.Text);

        // Undo resize
        Assert.True(store.Undo());
        Assert.Equal(new PdfNormalizedRect(0.40, 0.50, 0.20, 0.10), ink.Bounds);
        Assert.Equal(13.0, ink.FontSize);

        // Undo move (both bounds AND stroke points revert cleanly)
        Assert.True(store.Undo());
        Assert.Equal(new PdfNormalizedRect(0.10, 0.20, 0.20, 0.10), ink.Bounds);
        Assert.Equal(new NormalizedPoint(0.10, 0.20), ink.Strokes[0][0]);
        Assert.Equal(new NormalizedPoint(0.30, 0.30), ink.Strokes[0][1]);

        // Redo move -> verify re-applies cleanly
        Assert.True(store.Redo());
        Assert.Equal(new PdfNormalizedRect(0.40, 0.50, 0.20, 0.10), ink.Bounds);
        Assert.Equal(new NormalizedPoint(0.40, 0.50), ink.Strokes[0][0]);

        // New action after Undo clears Redo stack
        var beforeColor = AnnotationStore.CaptureSnapshot(ink);
        ink.ColorArgb = 0xFF1E7E34;
        Assert.True(store.RecordMutation(ink, beforeColor, "Change Color"));
        Assert.False(store.CanRedo);

        // Coalesced text edits collapse into a single undo entry
        var beforeT1 = AnnotationStore.CaptureSnapshot(ink);
        ink.Text = "A";
        store.RecordMutation(ink, beforeT1, "Edit Text", coalesceKey: "text");
        var beforeT2 = AnnotationStore.CaptureSnapshot(ink);
        ink.Text = "AB";
        store.RecordMutation(ink, beforeT2, "Edit Text", coalesceKey: "text");
        Assert.True(store.Undo());
        Assert.Equal("Initial", ink.Text);

        // Batch eraser delete undoes all erased items in a single Undo call
        var extra1 = new AnnotationItem { PageIndex = 0, Kind = AnnotationToolKind.Rectangle, Bounds = new PdfNormalizedRect(0.1, 0.1, 0.1, 0.1) };
        var extra2 = new AnnotationItem { PageIndex = 0, Kind = AnnotationToolKind.Ellipse, Bounds = new PdfNormalizedRect(0.2, 0.2, 0.1, 0.1) };
        store.Add(extra1);
        store.Add(extra2);
        Assert.Equal(3, store.Count);

        store.BeginBatch("Erase");
        store.RemoveById(extra1.Id);
        store.RemoveById(extra2.Id);
        store.CommitBatch();
        Assert.Single(store.Items);
        Assert.Equal("Erase", store.UndoDescription);

        Assert.True(store.Undo());
        Assert.Equal(3, store.Count);
        Assert.True(store.Redo());
        Assert.Single(store.Items);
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

    [Fact]
    public async Task InPlaceSave_SucceedsWhilePdfiumSessionIsOpen_AndSupportsSequentialSaves()
    {
        var pdfPath = CreateSamplePdf(pageCount: 2);
        try
        {
            // Open the PDF with PdfiumDocumentSession — should NOT hold an OS file lock for standard-size PDFs
            using var session = await PdfiumDocumentSession.OpenAsync(pdfPath);
            Assert.False(session.HoldsFileHandle);

            var firstAnnot = new AnnotationItem
            {
                PageIndex = 0,
                Kind = AnnotationToolKind.StickyNote,
                Bounds = new PdfNormalizedRect(0.2, 0.2, 0.04, 0.04),
                Author = "Tester",
                Text = "First in-place save"
            };

            // Save directly back onto the currently open file path!
            await PdfAnnotationSaver.SaveAsync(pdfPath, pdfPath, [firstAnnot], [], [], flatten: false);

            // Reopen and verify first annotation persisted, then perform a second in-place save
            using var session2 = await PdfiumDocumentSession.OpenAsync(pdfPath);
            var annots1 = await session2.GetAnnotationsAsync();
            Assert.Contains(annots1, a => a.Contents == "First in-place save");

            var secondAnnot = new AnnotationItem
            {
                PageIndex = 1,
                Kind = AnnotationToolKind.StickyNote,
                Bounds = new PdfNormalizedRect(0.5, 0.5, 0.04, 0.04),
                Author = "Tester",
                Text = "Second in-place save"
            };

            await PdfAnnotationSaver.SaveAsync(pdfPath, pdfPath, [secondAnnot], [], [], flatten: false);

            using var session3 = await PdfiumDocumentSession.OpenAsync(pdfPath);
            var annots2 = await session3.GetAnnotationsAsync();
            Assert.Contains(annots2, a => a.Contents == "First in-place save");
            Assert.Contains(annots2, a => a.Contents == "Second in-place save");
        }
        finally
        {
            if (File.Exists(pdfPath)) File.Delete(pdfPath);
        }
    }

    [Fact]
    public void PdfCreatorService_DetectsInternalAndLegacyDraftPathsCorrectly()
    {
        var cacheDraft = Path.Combine(PdfCreatorService.DraftCacheDirectory, "temp_draft.pdf");
        var legacyDraft = Path.Combine(PdfCreatorService.LegacyDraftDirectory, "Untitled 1.pdf");
        var stageEdit = Path.Combine(PdfCreatorService.EditStageCacheDirectory, "edit_123.pdf");
        var recoveryPdf = Path.Combine(RecoveryStore.RecoveryRootDirectory, "abc123", "base.pdf");
        var normalUserPdf = Path.Combine(Path.GetTempPath(), "UserDoc.pdf");

        Assert.True(PdfCreatorService.IsInternalDraftPath(cacheDraft));
        Assert.False(PdfCreatorService.IsLegacyDraftPath(cacheDraft));

        Assert.True(PdfCreatorService.IsInternalDraftPath(legacyDraft));
        Assert.True(PdfCreatorService.IsLegacyDraftPath(legacyDraft));

        Assert.True(PdfCreatorService.IsInternalDraftPath(stageEdit));
        Assert.True(PdfCreatorService.IsInternalDraftPath(recoveryPdf));

        Assert.False(PdfCreatorService.IsInternalDraftPath(normalUserPdf));
        Assert.False(PdfCreatorService.IsLegacyDraftPath(normalUserPdf));
    }

    [Fact]
    public async Task RecoveryStore_PersistsRestoresAndCleansUpUnsavedDraftsAndEdits()
    {
        var recoveryRoot = Path.Combine(Path.GetTempPath(), $"winpdf_recovery_test_{Guid.NewGuid():N}");
        var volatileImg = Path.Combine(Path.GetTempPath(), $"winpdf_temp_img_{Guid.NewGuid():N}.png");
        var draft = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
            "Crash Recovery Draft",
            BlankPaperType.Grid,
            PdfPaperSizePreset.Letter,
            Landscape: false,
            PageCount: 2));

        try
        {
            File.WriteAllBytes(volatileImg, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            var recId = $"rec_{Guid.NewGuid():N}";
            var manifest = new RecoveryManifest
            {
                RecoveryId = recId,
                DisplayTitle = draft.DisplayTitle,
                IsUnsavedDraft = true,
                HasBakedDocumentEdits = false,
                PageCount = 2,
                CurrentPageNumber = 2,
                OwnerProcessId = -1, // simulates a terminated/crashed process
                Annotations =
                [
                    new AnnotationItem
                    {
                        PageIndex = 0,
                        Kind = AnnotationToolKind.Ink,
                        Bounds = new PdfNormalizedRect(0.1, 0.2, 0.3, 0.15),
                        ColorArgb = 0xFFD93025,
                        StrokeWidth = 3.0,
                        Strokes = [[new NormalizedPoint(0.1, 0.2, 0.7f), new NormalizedPoint(0.4, 0.35, 0.8f)]]
                    },
                    new AnnotationItem
                    {
                        PageIndex = 1,
                        Kind = AnnotationToolKind.Highlight,
                        Bounds = new PdfNormalizedRect(0.15, 0.3, 0.4, 0.05),
                        ColorArgb = 0xFFFFD400,
                        TextRects = [new PdfNormalizedRect(0.15, 0.3, 0.4, 0.05)],
                        Text = "Highlighted passage"
                    },
                    new AnnotationItem
                    {
                        PageIndex = 0,
                        Kind = AnnotationToolKind.Image,
                        Bounds = new PdfNormalizedRect(0.5, 0.5, 0.2, 0.2),
                        ImagePath = volatileImg,
                        Text = "capture.png"
                    }
                ],
                FormFieldValues =
                [
                    new RecoveryFormFieldValue { Name = "FullName", Kind = PdfFormFieldKind.Text, TextValue = "Ada Lovelace" },
                    new RecoveryFormFieldValue { Name = "AgreeTerms", Kind = PdfFormFieldKind.CheckBox, BoolValue = true }
                ],
                PendingComments =
                [
                    new PdfCommentDraft("c1", 1, new PdfNormalizedRect(0.7, 0.2, 0.04, 0.04), "Author", "Check totals", DateTimeOffset.UtcNow)
                ]
            };

            RecoveryStore.SaveSnapshot(manifest, draft.CacheFilePath, forceCopyBasePdf: true, rootDir: recoveryRoot);

            // Simulate original temp draft & temp image being lost after crash
            PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
            File.Delete(volatileImg);
            Assert.False(File.Exists(draft.CacheFilePath));
            Assert.False(File.Exists(volatileImg));

            // Exclude active IDs check
            var excluded = RecoveryStore.LoadRecoverableEntries(excludeRecoveryIds: [recId], ignoreActiveProcessCheck: true, rootDir: recoveryRoot);
            Assert.Empty(excluded);

            // Load recoverable entries as next launch would
            var entries = RecoveryStore.LoadRecoverableEntries(ignoreActiveProcessCheck: true, rootDir: recoveryRoot);
            Assert.Single(entries);

            var recovered = entries[0];
            Assert.Equal(recId, recovered.RecoveryId);
            Assert.Equal("Crash Recovery Draft.pdf", recovered.DisplayTitle);
            Assert.True(recovered.IsUnsavedDraft);
            Assert.Equal(2, recovered.Manifest.CurrentPageNumber);
            Assert.Equal(3, recovered.Manifest.Annotations.Count);
            Assert.Equal(2, recovered.Manifest.FormFieldValues.Count);
            Assert.Single(recovered.Manifest.PendingComments);

            // Verify self-contained recovered base PDF opens cleanly in PDFium
            using (var session = await PdfiumDocumentSession.OpenAsync(recovered.BasePdfPath))
            {
                Assert.Equal(2, session.PageCount);
            }

            // Verify volatile image asset was preserved inside the recovery folder
            var imgAnnot = recovered.Manifest.Annotations.Single(a => a.Kind == AnnotationToolKind.Image);
            Assert.NotNull(imgAnnot.ImagePath);
            Assert.True(File.Exists(imgAnnot.ImagePath));

            // Verify clean deletion after save/discard
            RecoveryStore.Delete(recId, rootDir: recoveryRoot);
            Assert.Empty(RecoveryStore.LoadRecoverableEntries(ignoreActiveProcessCheck: true, rootDir: recoveryRoot));
        }
        finally
        {
            PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
            if (File.Exists(volatileImg)) File.Delete(volatileImg);
            if (Directory.Exists(recoveryRoot)) Directory.Delete(recoveryRoot, recursive: true);
        }
    }

    [Fact]
    public void PdfPageOrganizeService_ParsesPageRangesAndSplitGroups()
    {
        Assert.Equal([0, 2, 3, 4], PdfPageOrganizeService.ParsePageRange("1, 3-5", 6));
        Assert.Equal([0, 2, 4], PdfPageOrganizeService.ParsePageRange("odd", 6));
        Assert.Equal([1, 3, 5], PdfPageOrganizeService.ParsePageRange("even", 6));
        Assert.Equal([0, 1, 2, 3], PdfPageOrganizeService.ParsePageRange("all", 4));

        var groups = PdfPageOrganizeService.ParseSplitGroups("1-2; 3, 5; 6", 6);
        Assert.Equal(3, groups.Count);
        Assert.Equal([0, 1], groups[0]);
        Assert.Equal([2, 4], groups[1]);
        Assert.Equal([5], groups[2]);
    }

    [Fact]
    public async Task PdfPageOrganizeService_ReordersRotatesDuplicatesDeletesInsertsAndReplacesPages()
    {
        var pdfA = CreateSamplePdf(pageCount: 4);
        var pdfB = CreateSamplePdf(pageCount: 2);
        var tmpDir = Path.Combine(Path.GetTempPath(), $"winpdf_m3_ops_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);

        try
        {
            var reordered = Path.Combine(tmpDir, "reordered.pdf");
            var reversed = Path.Combine(tmpDir, "reversed.pdf");
            var duplicated = Path.Combine(tmpDir, "duplicated.pdf");
            var deleted = Path.Combine(tmpDir, "deleted.pdf");
            var rotated = Path.Combine(tmpDir, "rotated.pdf");
            var insertedBlank = Path.Combine(tmpDir, "inserted_blank.pdf");
            var insertedPdf = Path.Combine(tmpDir, "inserted_pdf.pdf");
            var replaced = Path.Combine(tmpDir, "replaced.pdf");

            // 1. Reorder: move page 3 (0-based 2, containing QUANTUM-PDF-42) to position 0
            await PdfPageOrganizeService.ReorderPagesAsync(pdfA, reordered, [2, 0, 1, 3]);
            using (var s = await PdfiumDocumentSession.OpenAsync(reordered))
            {
                Assert.Equal(4, s.PageCount);
                var matches = await s.SearchAsync("QUANTUM-PDF-42");
                Assert.Single(matches);
                Assert.Equal(0, matches[0].PageIndex);
            }

            // 2. Reverse: QUANTUM-PDF-42 moves from index 0 to index 3
            await PdfPageOrganizeService.ReversePagesAsync(reordered, reversed);
            using (var s = await PdfiumDocumentSession.OpenAsync(reversed))
            {
                var matches = await s.SearchAsync("QUANTUM-PDF-42");
                Assert.Single(matches);
                Assert.Equal(3, matches[0].PageIndex);
            }

            // 3. Duplicate page 0 -> 5 pages total
            await PdfPageOrganizeService.DuplicatePagesAsync(pdfA, duplicated, [0]);
            using (var s = await PdfiumDocumentSession.OpenAsync(duplicated))
                Assert.Equal(5, s.PageCount);

            // 4. Delete pages 0 & 1 -> 2 pages remain; deleting all pages throws
            await PdfPageOrganizeService.DeletePagesAsync(pdfA, deleted, [0, 1]);
            using (var s = await PdfiumDocumentSession.OpenAsync(deleted))
                Assert.Equal(2, s.PageCount);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PdfPageOrganizeService.DeletePagesAsync(deleted, Path.Combine(tmpDir, "empty.pdf"), [0, 1]));

            // 5. Rotate page 0 by +90° -> width & height swap
            double origW, origH;
            using (var s = await PdfiumDocumentSession.OpenAsync(pdfA))
            {
                origW = s.Pages[0].WidthPoints;
                origH = s.Pages[0].HeightPoints;
            }
            await PdfPageOrganizeService.RotatePagesAsync(pdfA, rotated, [0], 90);
            using (var s = await PdfiumDocumentSession.OpenAsync(rotated))
            {
                Assert.True(Math.Abs(s.Pages[0].WidthPoints - origH) < 1.0);
                Assert.True(Math.Abs(s.Pages[0].HeightPoints - origW) < 1.0);
                // Page 1 remains untouched
                Assert.True(Math.Abs(s.Pages[1].WidthPoints - origW) < 1.0);
            }

            // 6. Insert 2 patterned pages at index 1 -> 6 pages total
            await PdfPageOrganizeService.InsertBlankPagesAsync(pdfA, insertedBlank, insertAtIndex: 1, count: 2, BlankPaperType.Grid);
            using (var s = await PdfiumDocumentSession.OpenAsync(insertedBlank))
                Assert.Equal(6, s.PageCount);

            // 7. Insert 1 page from pdfB into pdfA -> 5 pages total
            await PdfPageOrganizeService.InsertPagesFromPdfAsync(pdfA, insertedPdf, pdfB, insertAtIndex: 2, insertPageIndices: [0]);
            using (var s = await PdfiumDocumentSession.OpenAsync(insertedPdf))
                Assert.Equal(5, s.PageCount);

            // 8. Replace page 1 with all 2 pages of pdfB -> 4 - 1 + 2 = 5 pages
            await PdfPageOrganizeService.ReplacePagesFromPdfAsync(pdfA, replaced, [1], pdfB);
            using (var s = await PdfiumDocumentSession.OpenAsync(replaced))
                Assert.Equal(5, s.PageCount);
        }
        finally
        {
            if (File.Exists(pdfA)) File.Delete(pdfA);
            if (File.Exists(pdfB)) File.Delete(pdfB);
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task PdfPageOrganizeService_MergesSplitsExtractsCropsResizesAndCompresses()
    {
        var pdfA = CreateSamplePdf(pageCount: 3);
        var pdfB = CreateSamplePdf(pageCount: 2);
        var tmpDir = Path.Combine(Path.GetTempPath(), $"winpdf_m3_adv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);

        try
        {
            var merged = Path.Combine(tmpDir, "merged.pdf");
            var extracted = Path.Combine(tmpDir, "extracted.pdf");
            var splitEveryDir = Path.Combine(tmpDir, "split_every2");
            var splitRangeDir = Path.Combine(tmpDir, "split_ranges");
            var cropped = Path.Combine(tmpDir, "cropped.pdf");
            var uncropped = Path.Combine(tmpDir, "uncropped.pdf");
            var resized = Path.Combine(tmpDir, "resized_a5.pdf");
            var compressedLow = Path.Combine(tmpDir, "compressed_low.pdf");
            var compressedHigh = Path.Combine(tmpDir, "compressed_high.pdf");

            // 1. Merge 3 + 2 = 5 pages
            await PdfPageOrganizeService.MergePdfsAsync([new PdfMergeSource(pdfA), new PdfMergeSource(pdfB)], merged);
            using (var s = await PdfiumDocumentSession.OpenAsync(merged))
                Assert.Equal(5, s.PageCount);

            // 2. Extract pages 1 & 3 (0-based 0 & 2)
            await PdfPageOrganizeService.ExtractPagesAsync(merged, extracted, [0, 2]);
            using (var s = await PdfiumDocumentSession.OpenAsync(extracted))
            {
                Assert.Equal(2, s.PageCount);
                Assert.Single(await s.SearchAsync("QUANTUM-PDF-42"));
            }

            // 3. Split every 2 pages -> 3 parts (2 + 2 + 1)
            var parts = await PdfPageOrganizeService.SplitByEveryNPagesAsync(merged, splitEveryDir, "Doc", 2);
            Assert.Equal(3, parts.Count);
            using (var s0 = await PdfiumDocumentSession.OpenAsync(parts[0])) Assert.Equal(2, s0.PageCount);
            using (var s2 = await PdfiumDocumentSession.OpenAsync(parts[2])) Assert.Equal(1, s2.PageCount);

            // 4. Split by custom ranges -> 2 parts
            var rangeParts = await PdfPageOrganizeService.SplitByRangesAsync(merged, splitRangeDir, "Custom", [[0, 1], [2, 3, 4]]);
            Assert.Equal(2, rangeParts.Count);
            using (var s1 = await PdfiumDocumentSession.OpenAsync(rangeParts[1])) Assert.Equal(3, s1.PageCount);

            // 5. Crop page 0 by 72pt on all sides -> width & height shrink by ~144pt, then reset restores original
            double origW, origH;
            using (var s = await PdfiumDocumentSession.OpenAsync(pdfA))
            {
                origW = s.Pages[0].WidthPoints;
                origH = s.Pages[0].HeightPoints;
            }
            await PdfPageOrganizeService.CropPagesAsync(pdfA, cropped, [0], new PageCropMargins(72, 72, 72, 72));
            using (var s = await PdfiumDocumentSession.OpenAsync(cropped))
            {
                Assert.True(s.Pages[0].WidthPoints < origW - 140);
                Assert.True(s.Pages[0].HeightPoints < origH - 140);
            }
            await PdfPageOrganizeService.CropPagesAsync(cropped, uncropped, [0], new PageCropMargins(0, 0, 0, 0), resetToFullMediaBox: true);
            using (var s = await PdfiumDocumentSession.OpenAsync(uncropped))
            {
                Assert.True(Math.Abs(s.Pages[0].WidthPoints - origW) < 1.0);
                Assert.True(Math.Abs(s.Pages[0].HeightPoints - origH) < 1.0);
            }

            // 6. Vector Resize to A5 portrait -> exact A5 dimensions AND searchable text remains crisp
            var (a5W, a5H) = PdfPageOrganizeService.GetPaperSizePoints(PdfPaperSizePreset.A5);
            await PdfPageOrganizeService.ResizePagesAsync(pdfA, resized, [], new PageResizeOptions(PdfPaperSizePreset.A5, Landscape: false, AutoMatchOrientation: false, PreserveAspectRatio: true));
            using (var s = await PdfiumDocumentSession.OpenAsync(resized))
            {
                Assert.Equal(3, s.PageCount);
                Assert.True(Math.Abs(s.Pages[0].WidthPoints - a5W) < 1.5);
                Assert.True(Math.Abs(s.Pages[0].HeightPoints - a5H) < 1.5);
                Assert.Single(await s.SearchAsync("QUANTUM-PDF-42"));
            }

            // 7. Compress (Low & High) -> valid PDFs, never larger than original
            var lowRes = await PdfPageOrganizeService.CompressPdfAsync(merged, compressedLow, PdfCompressionLevel.Low);
            Assert.True(lowRes.CompressedBytes <= lowRes.OriginalBytes);
            using (var s = await PdfiumDocumentSession.OpenAsync(compressedLow))
                Assert.Equal(5, s.PageCount);

            var highRes = await PdfPageOrganizeService.CompressPdfAsync(merged, compressedHigh, PdfCompressionLevel.High);
            Assert.True(highRes.CompressedBytes <= highRes.OriginalBytes);
            using (var s = await PdfiumDocumentSession.OpenAsync(compressedHigh))
                Assert.Equal(5, s.PageCount);
        }
        finally
        {
            if (File.Exists(pdfA)) File.Delete(pdfA);
            if (File.Exists(pdfB)) File.Delete(pdfB);
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task PdfExportAndImport_RoundTripsWordExcelPowerPointImagesMarkdownAndCsvOffline()
    {
        var samplePdf = CreateSamplePdf(pageCount: 3);
        var tmpDir = Path.Combine(Path.GetTempPath(), $"winpdf_m4_conv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);

        try
        {
            var docxPath = Path.Combine(tmpDir, "export.docx");
            var docxBackPdf = Path.Combine(tmpDir, "from_docx.pdf");
            var xlsxPath = Path.Combine(tmpDir, "export.xlsx");
            var xlsxBackPdf = Path.Combine(tmpDir, "from_xlsx.pdf");
            var pptxPath = Path.Combine(tmpDir, "export.pptx");
            var pptxBackPdf = Path.Combine(tmpDir, "from_pptx.pdf");
            var imgDir = Path.Combine(tmpDir, "images");
            var imgBackPdf = Path.Combine(tmpDir, "from_images.pdf");
            var txtPath = Path.Combine(tmpDir, "export.txt");
            var mdPath = Path.Combine(tmpDir, "export.md");
            var htmlPath = Path.Combine(tmpDir, "export.html");
            var mdBackPdf = Path.Combine(tmpDir, "from_md.pdf");
            var csvPath = Path.Combine(tmpDir, "table.csv");
            var csvBackPdf = Path.Combine(tmpDir, "from_csv.pdf");

            // 1. PDF -> Word (.docx) -> PDF
            await PdfExportService.ConvertPdfToDocxAsync(samplePdf, docxPath, useOcrFallback: false);
            Assert.True(File.Exists(docxPath) && new FileInfo(docxPath).Length > 0);
            await PdfImportService.ConvertFileToPdfAsync(docxPath, docxBackPdf);
            using (var s = await PdfiumDocumentSession.OpenAsync(docxBackPdf))
            {
                Assert.True(s.PageCount >= 3);
                Assert.NotEmpty(await s.SearchAsync("QUANTUM-PDF-42"));
            }

            // 2. PDF -> Excel (.xlsx) -> PDF
            await PdfExportService.ConvertPdfToXlsxAsync(samplePdf, xlsxPath, useOcrFallback: false);
            Assert.True(File.Exists(xlsxPath) && new FileInfo(xlsxPath).Length > 0);
            await PdfImportService.ConvertFileToPdfAsync(xlsxPath, xlsxBackPdf);
            using (var s = await PdfiumDocumentSession.OpenAsync(xlsxBackPdf))
            {
                Assert.Equal(3, s.PageCount);
                Assert.NotEmpty(await s.SearchAsync("QUANTUM-PDF-42"));
            }

            // 3. PDF -> PowerPoint (.pptx) -> PDF
            await PdfExportService.ConvertPdfToPptxAsync(samplePdf, pptxPath, pageIndices: [0, 1], dpi: 100);
            Assert.True(File.Exists(pptxPath) && new FileInfo(pptxPath).Length > 0);
            await PdfImportService.ConvertFileToPdfAsync(pptxPath, pptxBackPdf);
            using (var s = await PdfiumDocumentSession.OpenAsync(pptxBackPdf))
            {
                Assert.Equal(2, s.PageCount);
            }

            // 4. PDF -> PNG images -> Batch multi-image PDF (fitted to A4)
            var exportedImages = await PdfExportService.ConvertPdfToImagesAsync(samplePdf, imgDir, "Sample", PdfImageExportFormat.Png, dpi: 100, pageIndices: [0, 2]);
            Assert.Equal(2, exportedImages.Count);
            await PdfImportService.ConvertImagesToPdfAsync(exportedImages, imgBackPdf, fitToPaperSize: PdfPaperSizePreset.A4);
            using (var s = await PdfiumDocumentSession.OpenAsync(imgBackPdf))
            {
                Assert.Equal(2, s.PageCount);
            }

            // 5. PDF -> TXT / MD / HTML / XML / RTF + MD/CSV/RTF -> PDF
            var xmlPath = Path.Combine(tmpDir, "export.xml");
            var rtfPath = Path.Combine(tmpDir, "export.rtf");
            var rtfBackPdf = Path.Combine(tmpDir, "from_rtf.pdf");
            var richRtfPath = Path.Combine(tmpDir, "rich_input.rtf");
            var richRtfPdf = Path.Combine(tmpDir, "from_rich_rtf.pdf");

            await PdfExportService.ConvertPdfToTextFileAsync(samplePdf, txtPath, PdfTextExportFormat.PlainText, useOcrFallback: false);
            await PdfExportService.ConvertPdfToTextFileAsync(samplePdf, mdPath, PdfTextExportFormat.Markdown, useOcrFallback: false);
            await PdfExportService.ConvertPdfToTextFileAsync(samplePdf, htmlPath, PdfTextExportFormat.Html, useOcrFallback: false);
            await PdfExportService.ConvertPdfToXmlAsync(samplePdf, xmlPath, useOcrFallback: false);
            await PdfExportService.ConvertPdfToRtfAsync(samplePdf, rtfPath, useOcrFallback: false);

            Assert.Contains("QUANTUM-PDF-42", File.ReadAllText(txtPath));
            Assert.Contains("QUANTUM-PDF-42", File.ReadAllText(mdPath));
            Assert.Contains("QUANTUM-PDF-42", File.ReadAllText(htmlPath));

            var xmlDoc = XDocument.Load(xmlPath);
            Assert.Equal("document", xmlDoc.Root?.Name.LocalName);
            Assert.Equal("3", xmlDoc.Root?.Attribute("pageCount")?.Value);
            Assert.Contains("QUANTUM-PDF-42", xmlDoc.ToString());

            var rtfRaw = File.ReadAllText(rtfPath);
            Assert.StartsWith(@"{\rtf1", rtfRaw);
            Assert.Contains("QUANTUM-PDF-42", rtfRaw);

            await PdfImportService.ConvertFileToPdfAsync(rtfPath, rtfBackPdf);
            using (var s = await PdfiumDocumentSession.OpenAsync(rtfBackPdf))
            {
                Assert.Equal(3, s.PageCount);
                Assert.NotEmpty(await s.SearchAsync("QUANTUM-PDF-42"));
            }

            // Rich RTF with font table, ignored destination, hex escapes, Unicode escape, and page break
            File.WriteAllText(richRtfPath,
                @"{\rtf1\ansi\ansicpg1252{\fonttbl{\f0 Arial;}}{\*\generator WinPDF Test}\fs28\b Caf\'e9 Report \u8212? Q4\b0\par\fs20 Line two content.\page\fs22 Second page text.\par}");
            await PdfImportService.ConvertFileToPdfAsync(richRtfPath, richRtfPdf);
            using (var s = await PdfiumDocumentSession.OpenAsync(richRtfPdf))
            {
                Assert.Equal(2, s.PageCount);
                Assert.NotEmpty(await s.SearchAsync("Report"));
                Assert.NotEmpty(await s.SearchAsync("Second page text"));
            }

            await PdfImportService.ConvertFileToPdfAsync(mdPath, mdBackPdf);
            using (var s = await PdfiumDocumentSession.OpenAsync(mdBackPdf))
                Assert.NotEmpty(await s.SearchAsync("QUANTUM-PDF-42"));

            File.WriteAllText(csvPath, "Item,Qty,Price\nNotebook,4,12.50\nPen,10,1.25\n");
            await PdfImportService.ConvertFileToPdfAsync(csvPath, csvBackPdf);
            using (var s = await PdfiumDocumentSession.OpenAsync(csvBackPdf))
                Assert.NotEmpty(await s.SearchAsync("Notebook"));
        }
        finally
        {
            if (File.Exists(samplePdf)) File.Delete(samplePdf);
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task PdfOcrService_RecognizesScannedImagePdf_AndCreatesSearchablePdf()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"winpdf_m4_ocr_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);

        try
        {
            // 1. Build a PDF with large crisp text, export to PNG, and wrap PNG into a pure image-only scanned PDF
            var sourceTextPdf = Path.Combine(tmpDir, "source_text.pdf");
            using (var doc = new PdfDocument())
            {
                var page = doc.AddPage();
                using var gfx = XGraphics.FromPdfPage(page);
                var font = new XFont("Arial", 28, XFontStyleEx.Bold);
                gfx.DrawString("WINPDF OFFLINE OCR TEST 2026", font, XBrushes.Black, new XPoint(60, 180));
                doc.Save(sourceTextPdf);
            }

            var exportedImgs = await PdfExportService.ConvertPdfToImagesAsync(sourceTextPdf, tmpDir, "scan", PdfImageExportFormat.Png, dpi: 180);
            var scannedPdf = Path.Combine(tmpDir, "scanned_image_only.pdf");
            await PdfImportService.ConvertImagesToPdfAsync(exportedImgs, scannedPdf);

            // Confirm the image-only PDF has ZERO searchable text before OCR
            using (var before = await PdfiumDocumentSession.OpenAsync(scannedPdf))
            {
                Assert.Empty(await before.SearchAsync("OFFLINE"));
            }

            // 2. Run offline Windows OCR (if OCR language packs exist on this machine)
            var langs = PdfOcrService.GetAvailableLanguages();
            Assert.NotEmpty(langs);

            var ocrDoc = await PdfOcrService.RecognizeDocumentAsync(scannedPdf);
            Assert.True(ocrDoc.TotalWords > 0);
            Assert.Contains("OFFLINE", ocrDoc.CombinedText, StringComparison.OrdinalIgnoreCase);

            // 3. Embed invisible searchable text layer and verify PDFium SearchAsync finds "OFFLINE"!
            var searchablePdf = Path.Combine(tmpDir, "searchable.pdf");
            var makeRes = await PdfOcrService.MakeSearchablePdfAsync(scannedPdf, searchablePdf, skipPagesWithExistingText: false);
            Assert.True(makeRes.TotalWordsEmbedded > 0);

            using (var after = await PdfiumDocumentSession.OpenAsync(searchablePdf))
            {
                var matches = await after.SearchAsync("OFFLINE");
                Assert.NotEmpty(matches);
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task PdfFormAndCommentService_LoadsEditsSavesAndFlattensAllAcroFormFieldTypes()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"winpdf_forms_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        var formPdf = Path.Combine(tmpDir, "form_src.pdf");
        var filledPdf = Path.Combine(tmpDir, "form_filled.pdf");
        var flatPdf = Path.Combine(tmpDir, "form_flat.pdf");

        try
        {
            // Build a multi-type AcroForm PDF: Text, CheckBox, ComboBox, ListBox, and a 2-option RadioButton group
            using (var doc = new PdfDocument())
            {
                var page = doc.AddPage();
                var annots = new PdfArray(doc);
                page.Elements["/Annots"] = annots;

                var fieldsArr = new PdfArray(doc);

                PdfDictionary MakeWidget(string name, string ft, int ff, double x1, double y1, double x2, double y2)
                {
                    var d = new PdfDictionary(doc);
                    d.Elements["/Type"] = new PdfName("/Annot");
                    d.Elements["/Subtype"] = new PdfName("/Widget");
                    d.Elements["/FT"] = new PdfName(ft);
                    d.Elements["/T"] = new PdfString(name);
                    d.Elements["/Ff"] = new PdfInteger(ff);
                    d.Elements["/Rect"] = new PdfRectangle(new XPoint(x1, y1), new XPoint(x2, y2));
                    d.Elements["/P"] = page.Reference!;
                    doc.Internals.AddObject(d);
                    annots.Elements.Add(d.Reference!);
                    fieldsArr.Elements.Add(d.Reference!);
                    return d;
                }

                // 1. Text field
                var txtField = MakeWidget("FullName", "/Tx", 0, 72, 700, 280, 724);
                txtField.Elements["/V"] = new PdfString("Initial Name");

                // 2. CheckBox
                var cbField = MakeWidget("AcceptTerms", "/Btn", 0, 72, 650, 92, 670);
                cbField.Elements["/V"] = new PdfName("/Off");
                cbField.Elements["/AS"] = new PdfName("/Off");

                // 3. ComboBox (/Ch with FlagCombo = 1 << 17 = 131072)
                var comboField = MakeWidget("Country", "/Ch", 131072, 72, 600, 220, 624);
                var comboOpt = new PdfArray(doc);
                comboOpt.Elements.Add(new PdfString("USA"));
                comboOpt.Elements.Add(new PdfString("Canada"));
                comboOpt.Elements.Add(new PdfString("Japan"));
                comboField.Elements["/Opt"] = comboOpt;
                comboField.Elements["/V"] = new PdfString("USA");

                // 4. ListBox (/Ch without FlagCombo)
                var listField = MakeWidget("Role", "/Ch", 0, 72, 510, 220, 580);
                var listOpt = new PdfArray(doc);
                listOpt.Elements.Add(new PdfString("Engineer"));
                listOpt.Elements.Add(new PdfString("Designer"));
                listOpt.Elements.Add(new PdfString("Manager"));
                listField.Elements["/Opt"] = listOpt;
                listField.Elements["/V"] = new PdfString("Engineer");

                // 5. RadioButton group (/Btn with FlagRadio = 1 << 15 = 32768) + 2 kids widgets
                var radioGroup = new PdfDictionary(doc);
                radioGroup.Elements["/FT"] = new PdfName("/Btn");
                radioGroup.Elements["/T"] = new PdfString("Plan");
                radioGroup.Elements["/Ff"] = new PdfInteger(32768);
                radioGroup.Elements["/V"] = new PdfName("/Basic");
                var radioKids = new PdfArray(doc);
                var radioOpt = new PdfArray(doc);
                radioOpt.Elements.Add(new PdfString("Basic"));
                radioOpt.Elements.Add(new PdfString("Pro"));
                radioGroup.Elements["/Opt"] = radioOpt;
                radioGroup.Elements["/Kids"] = radioKids;
                doc.Internals.AddObject(radioGroup);
                fieldsArr.Elements.Add(radioGroup.Reference!);

                PdfDictionary MakeRadioKid(string onState, double x1, double y1, bool active)
                {
                    var kid = new PdfDictionary(doc);
                    kid.Elements["/Type"] = new PdfName("/Annot");
                    kid.Elements["/Subtype"] = new PdfName("/Widget");
                    kid.Elements["/Parent"] = radioGroup.Reference!;
                    kid.Elements["/Rect"] = new PdfRectangle(new XPoint(x1, y1), new XPoint(x1 + 18, y1 + 18));
                    kid.Elements["/P"] = page.Reference!;
                    kid.Elements["/AS"] = new PdfName(active ? "/" + onState : "/Off");
                    var nDict = new PdfDictionary(doc);
                    nDict.Elements["/" + onState] = new PdfDictionary(doc);
                    nDict.Elements["/Off"] = new PdfDictionary(doc);
                    var apDict = new PdfDictionary(doc);
                    apDict.Elements["/N"] = nDict;
                    kid.Elements["/AP"] = apDict;
                    doc.Internals.AddObject(kid);
                    annots.Elements.Add(kid.Reference!);
                    radioKids.Elements.Add(kid.Reference!);
                    return kid;
                }

                MakeRadioKid("Basic", 72, 460, active: true);
                MakeRadioKid("Pro", 140, 460, active: false);

                var acroForm = new PdfDictionary(doc);
                acroForm.Elements["/Fields"] = fieldsArr;
                acroForm.Elements["/NeedAppearances"] = new PdfBoolean(true);
                doc.Internals.AddObject(acroForm);
                doc.Internals.Catalog.Elements["/AcroForm"] = acroForm.Reference!;

                doc.Save(formPdf);
            }

            // 1. Load & verify all 6 interactive widgets are discovered
            var loaded = await PdfFormAndCommentService.LoadFormFieldsAsync(formPdf);
            Assert.Equal(6, loaded.Count);

            var fText = Assert.Single(loaded, f => f.Kind == PdfFormFieldKind.Text && f.EffectiveFieldName == "FullName");
            var fCheck = Assert.Single(loaded, f => f.Kind == PdfFormFieldKind.CheckBox && f.EffectiveFieldName == "AcceptTerms");
            var fCombo = Assert.Single(loaded, f => f.Kind == PdfFormFieldKind.Choice && f.EffectiveFieldName == "Country");
            var fList = Assert.Single(loaded, f => f.Kind == PdfFormFieldKind.ListBox && f.EffectiveFieldName == "Role");
            var fRadioBasic = Assert.Single(loaded, f => f.Kind == PdfFormFieldKind.RadioButton && f.OptionValue == "Basic");
            var fRadioPro = Assert.Single(loaded, f => f.Kind == PdfFormFieldKind.RadioButton && f.OptionValue == "Pro");

            Assert.Equal("Initial Name", fText.TextValue);
            Assert.False(fCheck.BoolValue);
            Assert.Equal("USA", fCombo.TextValue);
            Assert.Equal("Engineer", fList.TextValue);
            Assert.True(fRadioBasic.BoolValue);
            Assert.False(fRadioPro.BoolValue);

            // 2. Edit every field type and save interactively
            fText.TextValue = "Grace Hopper";
            fCheck.BoolValue = true;
            fCombo.TextValue = "Japan";
            fList.TextValue = "Manager";
            fRadioBasic.BoolValue = false;
            fRadioPro.BoolValue = true;

            await PdfAnnotationSaver.SaveAsync(formPdf, filledPdf, [], loaded, [], flatten: false);

            // 3. Reload saved PDF and verify all values persisted
            var reloaded = await PdfFormAndCommentService.LoadFormFieldsAsync(filledPdf);
            Assert.Equal("Grace Hopper", reloaded.Single(f => f.EffectiveFieldName == "FullName").TextValue);
            Assert.True(reloaded.Single(f => f.EffectiveFieldName == "AcceptTerms").BoolValue);
            Assert.Equal("Japan", reloaded.Single(f => f.EffectiveFieldName == "Country").TextValue);
            Assert.Equal("Manager", reloaded.Single(f => f.EffectiveFieldName == "Role").TextValue);
            Assert.False(reloaded.Single(f => f.Kind == PdfFormFieldKind.RadioButton && f.OptionValue == "Basic").BoolValue);
            Assert.True(reloaded.Single(f => f.Kind == PdfFormFieldKind.RadioButton && f.OptionValue == "Pro").BoolValue);

            // 4. Flatten form -> AcroForm removed & filled text burned into page content
            await PdfAnnotationSaver.SaveAsync(filledPdf, flatPdf, [], reloaded, [], flatten: true);
            Assert.Empty(await PdfFormAndCommentService.LoadFormFieldsAsync(flatPdf));
            using (var flatSession = await PdfiumDocumentSession.OpenAsync(flatPdf))
            {
                Assert.NotEmpty(await flatSession.SearchAsync("Grace Hopper"));
                Assert.NotEmpty(await flatSession.SearchAsync("Japan"));
                Assert.NotEmpty(await flatSession.SearchAsync("Manager"));
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void DisplayScaleMath_AutoScalesInitialAndMinimumWindowBoundsAcrossDpiScalesAndMonitors()
    {
        // 1. 4K display (3840x2112 work area) at 200% scaling -> exact 2x physical pixels, centered
        var bounds4k = DisplayScaleMath.ComputeInitialWindowBounds(
            desiredWidthDip: 1360, desiredHeightDip: 880,
            minWidthDip: 560, minHeightDip: 440,
            workAreaX: 0, workAreaY: 0, workAreaWidthPx: 3840, workAreaHeightPx: 2112,
            scaleFactor: 2.0);
        Assert.Equal(2720, bounds4k.WidthPx);
        Assert.Equal(1760, bounds4k.HeightPx);
        Assert.Equal((3840 - 2720) / 2, bounds4k.X);
        Assert.Equal((2112 - 1760) / 2, bounds4k.Y);

        // 2. 1080p laptop (1920x1032 work area) at 150% scaling -> desired 2040x1320 would overflow,
        //    so it auto-clamps comfortably within 92% of the work area and stays fully on-screen
        var bounds1080p150 = DisplayScaleMath.ComputeInitialWindowBounds(
            desiredWidthDip: 1360, desiredHeightDip: 880,
            minWidthDip: 560, minHeightDip: 440,
            workAreaX: 0, workAreaY: 0, workAreaWidthPx: 1920, workAreaHeightPx: 1032,
            scaleFactor: 1.5);
        Assert.InRange(bounds1080p150.WidthPx, 840, 1920);
        Assert.InRange(bounds1080p150.HeightPx, 660, 1032);
        Assert.True(bounds1080p150.WidthPx <= (int)Math.Round(1920 * 0.92));
        Assert.True(bounds1080p150.HeightPx <= (int)Math.Round(1032 * 0.92));

        // 3. Minimum window size scales to physical pixels and never exceeds small monitor work area
        var min200 = DisplayScaleMath.ComputeMinimumWindowSizePx(560, 440, 3840, 2112, 2.0);
        Assert.Equal(1120, min200.MinWidthPx);
        Assert.Equal(880, min200.MinHeightPx);

        var minTiny = DisplayScaleMath.ComputeMinimumWindowSizePx(800, 600, 1024, 700, 2.0);
        Assert.Equal(1024, minTiny.MinWidthPx);
        Assert.Equal(700, minTiny.MinHeightPx);

        // 4. Negative multi-monitor coordinates (monitor positioned to the left of primary) are preserved
        var (clampedX, clampedY) = DisplayScaleMath.ClampWindowPositionToWorkArea(
            desiredX: -1950, desiredY: -50,
            windowWidthPx: 1200, windowHeightPx: 800,
            workAreaX: -1920, workAreaY: 0, workAreaWidthPx: 1920, workAreaHeightPx: 1040);
        Assert.Equal(-1920, clampedX);
        Assert.Equal(0, clampedY);
    }

    [Fact]
    public void DisplayScaleMath_ComputesCrispHiDpiRenderTargetsAndPreservesTallPageAspectRatio()
    {
        // Viewport PDF render width scales natively with zoom and RasterizationScale up to 4096px
        Assert.Equal(820, DisplayScaleMath.ComputePdfRenderWidthPx(820, 1.0, 1.0));
        Assert.Equal(1230, DisplayScaleMath.ComputePdfRenderWidthPx(820, 1.0, 1.5));
        Assert.Equal(1640, DisplayScaleMath.ComputePdfRenderWidthPx(820, 1.0, 2.0));
        Assert.Equal(4096, DisplayScaleMath.ComputePdfRenderWidthPx(820, 3.0, 2.0));

        // Thumbnails use >= 1.25x floor on 100% and full native scale on HiDPI
        Assert.Equal(250, DisplayScaleMath.ComputeThumbnailRenderWidthPx(200, 1.0));
        Assert.Equal(400, DisplayScaleMath.ComputeThumbnailRenderWidthPx(200, 2.0));
        Assert.Equal(500, DisplayScaleMath.ComputeThumbnailRenderWidthPx(200, 2.5));

        // 4K 200% fullscreen slideshow renders widescreen slides at native 3840px and portrait slides height-fitted
        var slide4kWide = DisplayScaleMath.ComputeSlideRenderWidthPx(1920, 1080, 1600, 900, 2.0);
        Assert.Equal(3840, slide4kWide);

        var slide4kPortrait = DisplayScaleMath.ComputeSlideRenderWidthPx(1920, 1080, 612, 792, 2.0);
        Assert.Equal((int)Math.Round(2160.0 * (612.0 / 792.0)), slide4kPortrait);

        // Tall page hitting 6144px max height scales width proportionally to preserve aspect ratio
        var (w, h) = DisplayScaleMath.ComputeAspectPreservingBitmapSize(400, 1200, targetWidthPx: 3000, maxWidthPx: 4096, maxHeightPx: 6144);
        Assert.Equal(6144, h);
        Assert.Equal(2048, w);

        // Organize pinch-to-zoom bounds always preserve MinZoomFactor < 1.0 < MaxZoomFactor
        var (minDefault, maxDefault) = DisplayScaleMath.ComputePinchZoomLimits(188, 120, 320);
        Assert.True(minDefault < 1.0f && maxDefault > 1.0f);
        Assert.Equal(120.0, DisplayScaleMath.ComputePinchedCardWidth(188, minDefault, 120, 320));
        Assert.Equal(320.0, DisplayScaleMath.ComputePinchedCardWidth(188, maxDefault, 120, 320));

        var (minAtFloor, maxAtFloor) = DisplayScaleMath.ComputePinchZoomLimits(120, 120, 320);
        Assert.True(minAtFloor < 1.0f && maxAtFloor > 1.0f);

        var (minAtCeil, maxAtCeil) = DisplayScaleMath.ComputePinchZoomLimits(320, 120, 320);
        Assert.True(minAtCeil < 1.0f && maxAtCeil > 1.0f);
    }

    [Fact]
    public async Task ViewportPageCache_CancelledRendersAndConcurrentInvalidation_NeverThrowObjectDisposed()
    {
        var pdfPath = CreateSamplePdf(pageCount: 6);
        try
        {
            using var session = await PdfiumDocumentSession.OpenAsync(pdfPath);
            using var cache = new ViewportPageCache(session, prefetchMargin: 1);

            // 1. Pre-cancelled external token leaves no disposed CTS in _inFlight
            using (var preCancelled = new CancellationTokenSource())
            {
                preCancelled.Cancel();
                var res = await cache.GetOrRenderAsync(0, 400, ReadingTheme.Light, externalCt: preCancelled.Token);
                Assert.Null(res);
            }

            // Previously, InvalidateAll() / Dispose() threw ObjectDisposedException ("The CancellationTokenSource has been disposed.")
            cache.InvalidateAll();

            // 2. Rapid overlapping renders + concurrent TrimToViewport + InvalidateAll + Dispose must never throw
            var tasks = new List<Task<RenderedPageBitmap?>>();
            for (var i = 0; i < 6; i++)
            {
                tasks.Add(cache.GetOrRenderAsync(i, 600, ReadingTheme.Light));
                tasks.Add(cache.GetOrRenderAsync(i, 800, ReadingTheme.Dark));
            }
            cache.TrimToViewport(4, 5);
            cache.InvalidateAll();
            await Task.WhenAll(tasks);

            // Explicit second Dispose (mirrors SaveToPathAsync releasing oldCache) must remain clean
            cache.Dispose();
        }
        finally
        {
            if (File.Exists(pdfPath)) File.Delete(pdfPath);
        }
    }

    [Fact]
    public async Task BatchCoreExtensions_MergeWithPageRanges_AndStitchedGrayscalePdfToImage_AndImageMargins()
    {
        var pdfA = CreateSamplePdf(pageCount: 4);
        var pdfB = CreateSamplePdf(pageCount: 3);
        var tempDir = Path.Combine(Path.GetTempPath(), $"winpdf_batch_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1. Merge with per-file page ranges: 2 pages from A + 1 page from B = 3 pages total
            var mergedPath = Path.Combine(tempDir, "merged_ranges.pdf");
            await PdfPageOrganizeService.MergePdfsAsync(
                [
                    new PdfMergeSource(pdfA, PageIndices: [0, 3]),
                    new PdfMergeSource(pdfB, PageIndices: [1])
                ],
                mergedPath);

            using (var mergedSession = await PdfiumDocumentSession.OpenAsync(mergedPath))
            {
                Assert.Equal(3, mergedSession.PageCount);
            }

            // 2. PDF to single stitched grayscale image
            var stitched = await PdfExportService.ConvertPdfToImagesAsync(
                mergedPath,
                tempDir,
                "stitched_gray",
                PdfImageExportFormat.Png,
                dpi: 96,
                grayscale: true,
                includeAnnotations: false,
                combineIntoSingleImage: true);

            Assert.Single(stitched);
            Assert.True(File.Exists(stitched[0]));

            // 3. Image to PDF with explicit zero margin vs normal margin
            var imgPdfNoMargin = Path.Combine(tempDir, "img_nomargin.pdf");
            var imgPdfMargin = Path.Combine(tempDir, "img_margin.pdf");
            await PdfImportService.ConvertImagesToPdfAsync([stitched[0]], imgPdfNoMargin, fitToPaperSize: null, marginPoints: 0);
            await PdfImportService.ConvertImagesToPdfAsync([stitched[0]], imgPdfMargin, fitToPaperSize: null, marginPoints: 36);

            using var sNoMargin = await PdfiumDocumentSession.OpenAsync(imgPdfNoMargin);
            using var sMargin = await PdfiumDocumentSession.OpenAsync(imgPdfMargin);
            Assert.True(sMargin.Pages[0].WidthPoints > sNoMargin.Pages[0].WidthPoints + 60);
            Assert.True(sMargin.Pages[0].HeightPoints > sNoMargin.Pages[0].HeightPoints + 60);
        }
        finally
        {
            if (File.Exists(pdfA)) File.Delete(pdfA);
            if (File.Exists(pdfB)) File.Delete(pdfB);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
