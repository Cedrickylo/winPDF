using PdfSharp.Pdf;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using Xunit;

namespace WinPdf.Tests;

public sealed class TouchAndScrollbarTests
{
    [Fact]
    public void PageLuminanceGrid_ComputesBlackWhiteAndMixedAccurately()
    {
        const int w = 64;
        const int h = 64;
        var bgra = new byte[w * h * 4];

        // Solid black
        var blackGrid = PageLuminanceGrid.FromBgra(bgra, w, h);
        Assert.InRange(blackGrid.SampleNormalizedRegion(0, 0, 1, 1), 0.0, 0.01);

        // Solid white
        Array.Fill(bgra, (byte)255);
        var whiteGrid = PageLuminanceGrid.FromBgra(bgra, w, h);
        Assert.InRange(whiteGrid.SampleNormalizedRegion(0, 0, 1, 1), 0.99, 1.0);

        // Left half black, right half white
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w / 2; x++)
            {
                var idx = (y * w + x) * 4;
                bgra[idx] = 0;
                bgra[idx + 1] = 0;
                bgra[idx + 2] = 0;
                bgra[idx + 3] = 255;
            }
        }
        var mixedGrid = PageLuminanceGrid.FromBgra(bgra, w, h);
        Assert.InRange(mixedGrid.SampleNormalizedRegion(0.0, 0.0, 0.45, 1.0), 0.0, 0.05);
        Assert.InRange(mixedGrid.SampleNormalizedRegion(0.55, 0.0, 0.45, 1.0), 0.95, 1.0);
        Assert.InRange(mixedGrid.SampleNormalizedRegion(0.0, 0.0, 1.0, 1.0), 0.45, 0.55);
    }

    [Fact]
    public void ScrollbarContrast_AppliesHysteresis()
    {
        // Dark background -> light thumb
        Assert.True(PageLuminanceGrid.ResolveUseLightThumb(0.40, currentlyLightThumb: false));
        // Mid-gray band holds previous state
        Assert.True(PageLuminanceGrid.ResolveUseLightThumb(0.50, currentlyLightThumb: true));
        Assert.False(PageLuminanceGrid.ResolveUseLightThumb(0.50, currentlyLightThumb: false));
        // Light background -> dark thumb
        Assert.False(PageLuminanceGrid.ResolveUseLightThumb(0.60, currentlyLightThumb: true));
    }

    [Fact]
    public void PinchAnchor_KeepsMidpointContentFixedAndClampsZoom()
    {
        var (h, v, z) = PageLuminanceGrid.ComputePinchAnchor(
            currentHorizontalOffset: 100,
            currentVerticalOffset: 200,
            currentZoom: 1.0f,
            prevMidX: 300,
            prevMidY: 400,
            curMidX: 300,
            curMidY: 400,
            zoomRatio: 2.0);

        Assert.Equal(2.0f, z, 3);
        Assert.Equal(500.0, h, 3); // (100+300)*2 - 300
        Assert.Equal(800.0, v, 3); // (200+400)*2 - 400

        // Extreme zoom clamps cleanly and guards NaN
        var (_, _, clampedHigh) = PageLuminanceGrid.ComputePinchAnchor(0, 0, 2.0f, 0, 0, 0, 0, 10.0);
        var (_, _, clampedLow) = PageLuminanceGrid.ComputePinchAnchor(0, 0, 1.0f, 0, 0, 0, 0, 0.05);
        Assert.Equal(5.0f, clampedHigh, 3);
        Assert.Equal(0.25f, clampedLow, 3);
        Assert.Equal(0.0, PageLuminanceGrid.ClampScrollOffset(double.NaN, 500));
        Assert.Equal(0.0, PageLuminanceGrid.ClampScrollOffset(double.PositiveInfinity, 500));
        Assert.Equal(500.0, PageLuminanceGrid.ClampScrollOffset(999, 500));
    }

    [Fact]
    public void ZoomAnchor_KeepsCenteredPagesCenteredAcrossZoomInAndOut()
    {
        // Viewport 1000x800, unscaled page host 600x2000 centered horizontally.
        // At 1.0x the host spans 1000px (H = 0). Zooming in to 2.0x makes content 1200px wide -> centered H = 100.
        var (hIn, _, zIn) = PageLuminanceGrid.ComputeZoomAnchor(
            currentHorizontalOffset: 0,
            currentVerticalOffset: 0,
            currentZoom: 1.0f,
            targetZoom: 2.0f,
            viewportWidth: 1000,
            viewportHeight: 800,
            pagesWidth: 600,
            pagesHeight: 2000,
            anchorX: 500,
            anchorY: 400,
            isHorizontallyCentered: true);
        Assert.Equal(2.0f, zIn, 3);
        Assert.Equal(100.0, hIn, 3);

        // Zooming back out from 2.0x (H = 100) to 1.0x returns H = 0 (centered).
        var (hOut, _, zOut) = PageLuminanceGrid.ComputeZoomAnchor(
            currentHorizontalOffset: hIn,
            currentVerticalOffset: 0,
            currentZoom: 2.0f,
            targetZoom: 1.0f,
            viewportWidth: 1000,
            viewportHeight: 800,
            pagesWidth: 600,
            pagesHeight: 2000,
            anchorX: 500,
            anchorY: 400,
            isHorizontallyCentered: true);
        Assert.Equal(1.0f, zOut, 3);
        Assert.Equal(0.0, hOut, 3);

        // Zooming further out to 0.5x keeps H = 0.
        var (hFarOut, _, zFarOut) = PageLuminanceGrid.ComputeZoomAnchor(
            currentHorizontalOffset: 0,
            currentVerticalOffset: 0,
            currentZoom: 1.0f,
            targetZoom: 0.5f,
            viewportWidth: 1000,
            viewportHeight: 800,
            pagesWidth: 600,
            pagesHeight: 2000,
            anchorX: 500,
            anchorY: 400,
            isHorizontallyCentered: true);
        Assert.Equal(0.5f, zFarOut, 3);
        Assert.Equal(0.0, hFarOut, 3);

        // Pointer-anchored zoom (cursor at X=700, right of center) keeps that page point under X=700.
        // At 1.0x centered in 1000px, pageX = 300 + (700 - 500) = 500. At 2.0x, contentX*2 - 700 = 300 -> clamped to max scroll 200.
        var (hPtr, _, zPtr) = PageLuminanceGrid.ComputeZoomAnchor(
            currentHorizontalOffset: 0,
            currentVerticalOffset: 0,
            currentZoom: 1.0f,
            targetZoom: 2.0f,
            viewportWidth: 1000,
            viewportHeight: 800,
            pagesWidth: 600,
            pagesHeight: 2000,
            anchorX: 700,
            anchorY: 400,
            isHorizontallyCentered: true);
        Assert.Equal(2.0f, zPtr, 3);
        Assert.Equal(200.0, hPtr, 3);

        // Cursor slightly right of center (X=520) at 1.0x -> pageX = 320 -> at 2.0x, H = 320*2 - 520 = 120 (within [0, 200]).
        var (hPtrMid, _, _) = PageLuminanceGrid.ComputeZoomAnchor(
            currentHorizontalOffset: 0,
            currentVerticalOffset: 0,
            currentZoom: 1.0f,
            targetZoom: 2.0f,
            viewportWidth: 1000,
            viewportHeight: 800,
            pagesWidth: 600,
            pagesHeight: 2000,
            anchorX: 520,
            anchorY: 400,
            isHorizontallyCentered: true);
        Assert.Equal(120.0, hPtrMid, 3);
    }

    [Fact]
    public void BoundedPdfBitmapSize_CapsTotalMegapixels()
    {
        var (w, h) = DisplayScaleMath.ComputeBoundedPdfBitmapSize(
            pageWidthPts: 612,
            pageHeightPts: 792,
            targetWidthPx: 4096,
            maxWidthPx: 3200,
            maxHeightPx: 4800,
            maxMegapixels: 12.0);

        Assert.True(w <= 3200);
        Assert.True(h <= 4800);
        Assert.True((double)w * h <= 12_000_000.0);
    }

    [Fact]
    public void AnnotationRotationMath_NormalizesSnapsAndRotates()
    {
        Assert.Equal(0.0, AnnotationRotationMath.NormalizeAngle(360.0), 3);
        Assert.Equal(-90.0, AnnotationRotationMath.NormalizeAngle(270.0), 3);
        Assert.Equal(180.0, AnnotationRotationMath.NormalizeAngle(-180.0), 3);

        // Soft cardinal snap within ±4°
        Assert.Equal(90.0, AnnotationRotationMath.SnapAngle(93.0, snapToStep15: false), 3);
        Assert.Equal(45.0, AnnotationRotationMath.SnapAngle(45.0, snapToStep15: false), 3);

        // Strict 15° snap when Shift held
        Assert.Equal(30.0, AnnotationRotationMath.SnapAngle(36.0, snapToStep15: true), 3);
        Assert.Equal(45.0, AnnotationRotationMath.SnapAngle(38.0, snapToStep15: true), 3);

        // Rotate (1, 0) around (0, 0) by 90° CW -> (0, 1)
        var (rx, ry) = AnnotationRotationMath.RotatePoint(1, 0, 0, 0, 90);
        Assert.Equal(0.0, rx, 3);
        Assert.Equal(1.0, ry, 3);

        // 90° rotated rectangle swaps width and height in AABB
        var (_, _, rw, rh) = AnnotationRotationMath.ComputeRotatedAabb(10, 20, 100, 40, 90);
        Assert.Equal(40.0, rw, 2);
        Assert.Equal(100.0, rh, 2);
    }

    [Fact]
    public void AnnotationSnapshot_CapturesAndRestoresRotation()
    {
        var item = new AnnotationItem
        {
            PageIndex = 0,
            Kind = AnnotationToolKind.AddText,
            Bounds = new PdfNormalizedRect(0.2, 0.2, 0.2, 0.05),
            Text = "Rotated",
            RotationDegrees = 0.0
        };

        var before = AnnotationStore.CaptureSnapshot(item);
        item.RotationDegrees = 35.0;
        var after = AnnotationStore.CaptureSnapshot(item);
        Assert.False(before.HasSameState(after));

        before.ApplyTo(item);
        Assert.Equal(0.0, item.RotationDegrees, 3);
    }

    [Fact]
    public async Task RotatedAnnotation_RoundTripsThroughPdfSaveAndLoad()
    {
        var src = Path.Combine(Path.GetTempPath(), $"winpdf_rot_elem_{Guid.NewGuid():N}.pdf");
        var dst = Path.Combine(Path.GetTempPath(), $"winpdf_rot_elem_out_{Guid.NewGuid():N}.pdf");
        try
        {
            using (var doc = new PdfDocument())
            {
                doc.AddPage();
                doc.Save(src);
            }

            var items = new List<AnnotationItem>
            {
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.AddText,
                    Bounds = new PdfNormalizedRect(0.25, 0.3, 0.25, 0.06),
                    Text = "Angled Text",
                    FontSize = 14,
                    ColorArgb = 0xFF141416,
                    RotationDegrees = 30.0
                },
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.Rectangle,
                    Bounds = new PdfNormalizedRect(0.4, 0.5, 0.2, 0.1),
                    ColorArgb = 0xFF0078D4,
                    RotationDegrees = -45.0
                }
            };

            await PdfAnnotationSaver.SaveAsync(src, dst, items, [], [], flatten: false);
            var loaded = await PdfEditableAnnotationService.LoadEditableAnnotationsAsync(dst);

            Assert.Equal(2, loaded.Items.Count);
            var text = Assert.Single(loaded.Items, i => i.Kind == AnnotationToolKind.AddText);
            Assert.Equal(30.0, text.RotationDegrees, 2);

            var rect = Assert.Single(loaded.Items, i => i.Kind == AnnotationToolKind.Rectangle);
            Assert.Equal(-45.0, rect.RotationDegrees, 2);
        }
        finally
        {
            if (File.Exists(src)) File.Delete(src);
            if (File.Exists(dst)) File.Delete(dst);
        }
    }
}
