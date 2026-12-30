using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;
using Xunit;

namespace WinPdf.Tests;

public sealed class RotationAndEditTests
{
    private static string MakeRotatedPdf(int rotate)
    {
        var path = Path.Combine(Path.GetTempPath(), $"winpdf_rot_{Guid.NewGuid():N}.pdf");
        using var doc = new PdfDocument();
        var page = doc.AddPage();
        page.Rotate = rotate;
        doc.Save(path);
        return path;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task EditableAnnotations_RoundTripOnRotatedPages(int rotate)
    {
        var src = MakeRotatedPdf(rotate);
        var dst = Path.Combine(Path.GetTempPath(), $"winpdf_rot_out_{Guid.NewGuid():N}.pdf");
        try
        {
            var bounds = new PdfNormalizedRect(0.2, 0.3, 0.3, 0.08);
            var items = new List<AnnotationItem>
            {
                new() { PageIndex = 0, Kind = AnnotationToolKind.AddText, Bounds = bounds, Text = "Hello Rotated", FontSize = 16, ColorArgb = 0xFF141416 },
                new() { PageIndex = 0, Kind = AnnotationToolKind.Rectangle, Bounds = new PdfNormalizedRect(0.5, 0.5, 0.2, 0.1), ColorArgb = 0xFFD93025 },
                new() { PageIndex = 0, Kind = AnnotationToolKind.StickyNote, Bounds = new PdfNormalizedRect(0.7, 0.1, 0.04, 0.04), Text = "note" }
            };
            await PdfAnnotationSaver.SaveAsync(src, dst, items, [], [], flatten: false);

            var loaded = await PdfEditableAnnotationService.LoadEditableAnnotationsAsync(dst);
            Assert.Equal(3, loaded.Items.Count);
            var text = Assert.Single(loaded.Items, i => i.Kind == AnnotationToolKind.AddText);
            Assert.Equal("Hello Rotated", text.Text);
            Assert.Equal(bounds.X, text.Bounds.X, 3);
            Assert.Equal(bounds.Y, text.Bounds.Y, 3);

            var note = Assert.Single(loaded.Items, i => i.Kind == AnnotationToolKind.StickyNote);
            Assert.Equal(0.7, note.Bounds.X, 1);
            Assert.Equal(0.1, note.Bounds.Y, 1);

            using var session = await PdfiumDocumentSession.OpenAsync(dst);
            Assert.NotEmpty(await session.SearchAsync("Hello Rotated"));

            // Rectangle outline must be drawn at its visual location on the displayed (rotated) page
            using var bmp = await session.RenderPageAsync(0, 600, ReadingTheme.Light);
            int redInRegion = 0;
            var x0 = (int)(0.5 * bmp.PixelWidth); var x1 = (int)(0.7 * bmp.PixelWidth) + 6;
            var y0 = (int)(0.5 * bmp.PixelHeight); var y1 = (int)(0.6 * bmp.PixelHeight) + 6;
            for (var y = y0 - 6; y < Math.Min(y1, bmp.PixelHeight); y++)
                for (var x = x0 - 6; x < Math.Min(x1, bmp.PixelWidth); x++)
                {
                    var i = (y * bmp.PixelWidth + x) * 4;
                    if (bmp.Pixels[i + 2] > 180 && bmp.Pixels[i + 1] < 110) redInRegion++;
                }
            Assert.True(redInRegion > 30, $"rotate={rotate} red={redInRegion}");
        }
        finally
        {
            File.Delete(src);
            if (File.Exists(dst)) File.Delete(dst);
        }
    }

    private static PdfDictionary? ResolveDict(PdfItem? item) =>
        item is PdfReference r ? r.Value as PdfDictionary : item as PdfDictionary;

    private static PdfArray? ResolveArray(PdfItem? item) =>
        item is PdfReference r ? r.Value as PdfArray : item as PdfArray;

    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task StickyNote_OnRotatedLandscapePage_SetsNoRotateFlagsAndPrunesPopupOnResave(int rotate)
    {
        var src = MakeRotatedPdf(rotate);
        var dst1 = Path.Combine(Path.GetTempPath(), $"winpdf_note1_{Guid.NewGuid():N}.pdf");
        var dst2 = Path.Combine(Path.GetTempPath(), $"winpdf_note2_{Guid.NewGuid():N}.pdf");
        try
        {
            var items = new List<AnnotationItem>
            {
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.StickyNote,
                    Bounds = new PdfNormalizedRect(0.4, 0.7, 0.03, 0.03),
                    Author = "TestUser",
                    Text = "Sample sticky note"
                }
            };

            await PdfAnnotationSaver.SaveAsync(src, dst1, items, [], [], flatten: false);

            using (var doc = PdfSharp.Pdf.IO.PdfReader.Open(dst1, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import))
            {
                var annots = ResolveArray(doc.Pages[0].Elements["/Annots"]);
                Assert.NotNull(annots);
                var dicts = annots!.Elements.Select(ResolveDict).Where(d => d is not null).ToList();
                var textAnnot = Assert.Single(dicts, d => d!.Elements.GetName("/Subtype") == "/Text")!;
                var popupAnnot = Assert.Single(dicts, d => d!.Elements.GetName("/Subtype") == "/Popup")!;

                Assert.Equal(28, textAnnot.Elements.GetInteger("/F")); // Print | NoZoom | NoRotate
                Assert.Equal(28, popupAnnot.Elements.GetInteger("/F"));
                Assert.NotNull(textAnnot.Elements["/Popup"]);
            }

            // Re-save with replacement and verify no orphaned /Popup remains
            var loaded = await PdfEditableAnnotationService.LoadEditableAnnotationsAsync(dst1);
            var replaceMap = loaded.LoadedAnnotIndicesByPage.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<int>)kv.Value);
            await PdfAnnotationSaver.SaveAsync(dst1, dst2, [], [], [], flatten: false, replaceAnnotIndicesByPage: replaceMap);

            using (var doc2 = PdfSharp.Pdf.IO.PdfReader.Open(dst2, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import))
            {
                var annots2 = ResolveArray(doc2.Pages[0].Elements["/Annots"]);
                var remainingCount = annots2?.Elements.Count ?? 0;
                Assert.Equal(0, remainingCount);
            }
        }
        finally
        {
            File.Delete(src);
            if (File.Exists(dst1)) File.Delete(dst1);
            if (File.Exists(dst2)) File.Delete(dst2);
        }
    }

    [Fact]
    public async Task CompactRotatedTextBox_PreservesCompactSizeWithout96PtInflation()
    {
        var src = MakeRotatedPdf(90); // 792x612 visual landscape
        var dst = Path.Combine(Path.GetTempPath(), $"winpdf_tb_{Guid.NewGuid():N}.pdf");
        try
        {
            // ~46pt x 22pt compact "test" box rotated -20 degrees
            var item = new AnnotationItem
            {
                PageIndex = 0,
                Kind = AnnotationToolKind.TextBox,
                Bounds = new PdfNormalizedRect(0.45, 0.45, 46.0 / 792.0, 22.0 / 612.0),
                Text = "test",
                FontSize = 14,
                ColorArgb = 0xFFD93025,
                RotationDegrees = -20.0
            };

            await PdfAnnotationSaver.SaveAsync(src, dst, [item], [], [], flatten: false);

            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(dst, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            var page = doc.Pages[0];
            var transform = new PdfPageCoordinateTransform(page);
            var annots = ResolveArray(page.Elements["/Annots"]);
            Assert.NotNull(annots);
            var ft = ResolveDict(annots!.Elements[0])!;
            Assert.Equal("/FreeText", ft.Elements.GetName("/Subtype"));

            var rectArr = ResolveArray(ft.Elements["/Rect"])!;
            var pdfRect = new PdfRectangle(
                new XPoint(((PdfReal)rectArr.Elements[0]).Value, ((PdfReal)rectArr.Elements[1]).Value),
                new XPoint(((PdfReal)rectArr.Elements[2]).Value, ((PdfReal)rectArr.Elements[3]).Value));
            var visNorm = transform.PdfRectangleToVisualNormalizedRect(pdfRect);
            var visWidthPt = visNorm.Width * transform.VisualWidth;

            // Rotated 46x22 box AABB is ~51pt + padding (~59pt), definitely NOT inflated to >= 96pt!
            Assert.InRange(visWidthPt, 46.0, 72.0);
        }
        finally
        {
            File.Delete(src);
            if (File.Exists(dst)) File.Delete(dst);
        }
    }

    [Theory]
    [InlineData(0, 0.0)]
    [InlineData(1, 0.0)]
    [InlineData(2, 0.0)]
    [InlineData(3, 0.0)]
    [InlineData(0, 30.0)]
    [InlineData(1, -25.0)]
    [InlineData(2, 45.0)]
    [InlineData(3, -60.0)]
    public void AnnotationResizeMath_AnchoredRect_PinsOppositeCornerWithoutDrift(int corner, double rotationDegrees)
    {
        var orig = new PdfNormalizedRect(0.30, 0.35, 0.24, 0.08);
        var origCx = orig.X + orig.Width * 0.5;
        var origCy = orig.Y + orig.Height * 0.5;

        var anchorLocalX = (corner is 0 or 2) ? (orig.X + orig.Width) : orig.X;
        var anchorLocalY = (corner is 0 or 1) ? (orig.Y + orig.Height) : orig.Y;
        var expectedAnchor = AnnotationRotationMath.RotatePoint(anchorLocalX, anchorLocalY, origCx, origCy, rotationDegrees);

        // Simulate clamping at max font size (or min font size) where measured dimensions stop changing
        var resized = AnnotationResizeMath.ComputeAnchoredRect(orig, corner, newWidth: 0.42, newHeight: 0.14, rotationDegrees);
        var newCx = resized.X + resized.Width * 0.5;
        var newCy = resized.Y + resized.Height * 0.5;
        var actualAnchorLocalX = (corner is 0 or 2) ? (resized.X + resized.Width) : resized.X;
        var actualAnchorLocalY = (corner is 0 or 1) ? (resized.Y + resized.Height) : resized.Y;
        var actualAnchor = AnnotationRotationMath.RotatePoint(actualAnchorLocalX, actualAnchorLocalY, newCx, newCy, rotationDegrees);

        Assert.Equal(expectedAnchor.X, actualAnchor.X, precision: 6);
        Assert.Equal(expectedAnchor.Y, actualAnchor.Y, precision: 6);

        // Dragging further past the limit produces the exact same clamped rect (zero movement/drift)
        var resizedAgain = AnnotationResizeMath.ComputeAnchoredRect(orig, corner, newWidth: 0.42, newHeight: 0.14, rotationDegrees);
        Assert.Equal(resized, resizedAgain);
    }

    [Fact]
    public void AnnotationResizeMath_DraggingPastMinOrMaxLimit_ProducesStationaryClampedFontSize()
    {
        var orig = new PdfNormalizedRect(0.35, 0.35, 0.20, 0.06);
        const double origFontSize = 48.0;

        // Dragging NW corner far past the top-left limit clamps cleanly at SliderMaxFontSize
        var scaleFarOut1 = AnnotationResizeMath.ComputeAnchoredTextScale(orig, corner: 0, new NormalizedPoint(0.01, 0.01));
        var scaleFarOut2 = AnnotationResizeMath.ComputeAnchoredTextScale(orig, corner: 0, new NormalizedPoint(-0.50, -0.50));
        var fsOut1 = Math.Clamp(origFontSize * scaleFarOut1, AnnotationLimits.SliderMinFontSize, AnnotationLimits.SliderMaxFontSize);
        var fsOut2 = Math.Clamp(origFontSize * scaleFarOut2, AnnotationLimits.SliderMinFontSize, AnnotationLimits.SliderMaxFontSize);
        Assert.Equal(AnnotationLimits.SliderMaxFontSize, fsOut1);
        Assert.Equal(fsOut1, fsOut2);

        // Dragging NW corner past the opposite SE corner clamps cleanly at SliderMinFontSize without sliding
        var scalePastAnchor1 = AnnotationResizeMath.ComputeAnchoredTextScale(orig, corner: 0, new NormalizedPoint(0.75, 0.75));
        var scalePastAnchor2 = AnnotationResizeMath.ComputeAnchoredTextScale(orig, corner: 0, new NormalizedPoint(0.99, 0.99));
        var fsMin1 = Math.Clamp(origFontSize * scalePastAnchor1, AnnotationLimits.SliderMinFontSize, AnnotationLimits.SliderMaxFontSize);
        var fsMin2 = Math.Clamp(origFontSize * scalePastAnchor2, AnnotationLimits.SliderMinFontSize, AnnotationLimits.SliderMaxFontSize);
        Assert.Equal(AnnotationLimits.SliderMinFontSize, fsMin1);
        Assert.Equal(fsMin1, fsMin2);
    }

    [Fact]
    public async Task LargeFontSizeTextBox_RoundTripsAbovePreviousCap()
    {
        var src = MakeRotatedPdf(0);
        var dst = Path.Combine(Path.GetTempPath(), $"winpdf_bigfont_{Guid.NewGuid():N}.pdf");
        try
        {
            var item = new AnnotationItem
            {
                PageIndex = 0,
                Kind = AnnotationToolKind.TextBox,
                Bounds = new PdfNormalizedRect(0.10, 0.15, 0.70, 0.25),
                Text = "BIG",
                FontSize = 128.0,
                ColorArgb = 0xFF141416
            };

            await PdfAnnotationSaver.SaveAsync(src, dst, [item], [], [], flatten: false);

            var loaded = await PdfEditableAnnotationService.LoadEditableAnnotationsAsync(dst);
            Assert.Single(loaded.Items);
            Assert.Equal(128.0, loaded.Items[0].FontSize, precision: 1);
            Assert.True(AnnotationLimits.SliderMaxFontSize >= 120.0);
        }
        finally
        {
            File.Delete(src);
            if (File.Exists(dst)) File.Delete(dst);
        }
    }

    [Fact]
    public void NumericInputParser_AndOrganizeZoomMarqueeMath_HandleCustomValuesAndDirections()
    {
        Assert.True(DisplayScaleMath.TryParseNumericInput("120 pt", " pt", 6, 200, out var fontVal));
        Assert.Equal(120.0, fontVal);

        Assert.True(DisplayScaleMath.TryParseNumericInput("3.5pt", " pt", 0.5, 40, out var strokeVal));
        Assert.Equal(3.5, strokeVal);

        Assert.True(DisplayScaleMath.TryParseNumericInput("65%", "%", 1, 100, out var opacityVal));
        Assert.Equal(65.0, opacityVal);

        Assert.True(DisplayScaleMath.TryParseNumericInput("500", " pt", 6, 200, out var clampedHigh));
        Assert.Equal(200.0, clampedHigh);

        Assert.False(DisplayScaleMath.TryParseNumericInput("abc", "%", 1, 100, out _));

        // Organize zoom percentage <-> card width
        Assert.Equal(100, DisplayScaleMath.CardWidthToOrganizeZoomPercent(DisplayScaleMath.OrganizeDefaultCardWidth));
        Assert.Equal(DisplayScaleMath.OrganizeDefaultCardWidth, DisplayScaleMath.OrganizeZoomPercentToCardWidth(100));
        Assert.Equal(200, DisplayScaleMath.CardWidthToOrganizeZoomPercent(DisplayScaleMath.OrganizeMaxCardWidth));
        Assert.Equal(DisplayScaleMath.OrganizeMinCardWidth, DisplayScaleMath.OrganizeZoomPercentToCardWidth(10));

        // Marquee rect normalization (bottom-right to top-left drag)
        var (l, t, w, h) = DisplayScaleMath.ComputeMarqueeRect(300, 240, 100, 40);
        Assert.Equal(100, l);
        Assert.Equal(40, t);
        Assert.Equal(200, w);
        Assert.Equal(200, h);
        Assert.True(DisplayScaleMath.RectsIntersect(l, t, w, h, 250, 200, 100, 100));
        Assert.False(DisplayScaleMath.RectsIntersect(l, t, w, h, 310, 250, 100, 100));

        // Marquee selection modes: Replace, Shift-Add, Ctrl-Toggle
        var initial = new[] { 0, 2 };
        var hit = new[] { 2, 3 };
        Assert.Equal([2, 3], DisplayScaleMath.ComputeMarqueeSelectionIndices(initial, hit, isCtrlHeld: false, isShiftHeld: false).OrderBy(x => x));
        Assert.Equal([0, 2, 3], DisplayScaleMath.ComputeMarqueeSelectionIndices(initial, hit, isCtrlHeld: false, isShiftHeld: true).OrderBy(x => x));
        Assert.Equal([0, 3], DisplayScaleMath.ComputeMarqueeSelectionIndices(initial, hit, isCtrlHeld: true, isShiftHeld: false).OrderBy(x => x));

        // Touch vs mouse marquee activation threshold
        Assert.False(DisplayScaleMath.HasExceededMarqueeDragThreshold(3, 2, isTouchInput: false));
        Assert.True(DisplayScaleMath.HasExceededMarqueeDragThreshold(4, 0, isTouchInput: false));
        Assert.False(DisplayScaleMath.HasExceededMarqueeDragThreshold(5, 5, isTouchInput: true));
        Assert.True(DisplayScaleMath.HasExceededMarqueeDragThreshold(6, 6, isTouchInput: true));
    }
}
