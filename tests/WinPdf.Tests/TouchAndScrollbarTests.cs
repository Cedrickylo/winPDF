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
    public void ZoomAnchor_TallMixedSizeMultiPageDocument_StaysAnchoredAcrossFullRoundTrip()
    {
        // Build a 120-page document with mixed page sizes (letter, landscape, tall poster)
        const double pagesWidth = 868.0;
        const double spacing = 14.0;
        const double vw = 1200.0;
        const double vh = 800.0;

        var intervals = new List<(double Start, double Size)>(120);
        double cursorY = 18.0;
        for (var i = 0; i < 120; i++)
        {
            double pageH = (i % 7) switch
            {
                0 => 634.0,  // landscape
                3 => 1520.0, // tall legal/poster
                _ => 1061.0  // US Letter
            };
            intervals.Add((cursorY, pageH));
            cursorY += pageH + spacing;
        }
        var pagesHeight = (cursorY - spacing) + 32.0;

        // Start centered on Page 100 (index 99) at 0.25x zoom
        var page100 = intervals[99];
        var targetContentY = page100.Start + page100.Size * 0.5;
        var zoom = 0.25f;
        var h = 0.0;
        var v = PageLuminanceGrid.ClampScrollOffset(targetContentY * zoom - vh * 0.5, pagesHeight * zoom - vh);

        Assert.Equal(99, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, v, vh, pagesHeight * zoom - vh, zoom));

        // 1. Direct jumps: 0.25x -> 1.0x -> 5.0x -> 0.25x
        float[] directSteps = [1.0f, 5.0f, 0.25f];
        foreach (var nextTarget in directSteps)
        {
            (h, v, zoom) = PageLuminanceGrid.ComputeZoomAnchor(
                h, v, zoom, nextTarget,
                vw, vh, pagesWidth, pagesHeight,
                anchorX: vw * 0.5, anchorY: vh * 0.5,
                isHorizontallyCentered: true);

            var (cx, cy) = PageLuminanceGrid.ViewportToContentPoint(
                h, v, zoom, vw, vh, pagesWidth, pagesHeight,
                vw * 0.5, vh * 0.5, isHorizontallyCentered: true);

            Assert.Equal(nextTarget, zoom, 3);
            Assert.Equal(pagesWidth * 0.5, cx, 2);
            Assert.Equal(targetContentY, cy, 2);
            Assert.Equal(99, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, v, vh, pagesHeight * zoom - vh, zoom));
        }

        // 2. Rapid multi-step wheel burst: 0.25x -> 5.0x -> 0.25x using fractional touchpad deltas (+24 / -24)
        var startV = v;
        var anchorX = 680.0;
        var anchorY = 310.0;
        var (lockedX, lockedY) = PageLuminanceGrid.ViewportToContentPoint(
            h, v, zoom, vw, vh, pagesWidth, pagesHeight, anchorX, anchorY, isHorizontallyCentered: true);

        // Zoom all the way up to 5.0x in small touchpad increments
        for (var step = 0; step < 120 && zoom < 5.0f; step++)
        {
            var nextZ = PageLuminanceGrid.ComputeWheelZoomTarget(zoom, wheelDelta: 24, stepPerDetent: 0.15f);
            (h, v) = PageLuminanceGrid.ContentPointToScrollOffsets(
                lockedX, lockedY, nextZ, vw, vh, pagesWidth, pagesHeight, anchorX, anchorY, isHorizontallyCentered: true);
            zoom = nextZ;
        }
        Assert.Equal(5.0f, zoom, 3);
        var (at5xX, at5xY) = PageLuminanceGrid.ViewportToContentPoint(
            h, v, zoom, vw, vh, pagesWidth, pagesHeight, anchorX, anchorY, isHorizontallyCentered: true);
        Assert.Equal(lockedX, at5xX, 2);
        Assert.Equal(lockedY, at5xY, 2);

        // Zoom all the way back down to 0.25x
        for (var step = 0; step < 120 && zoom > 0.25f; step++)
        {
            var nextZ = PageLuminanceGrid.ComputeWheelZoomTarget(zoom, wheelDelta: -24, stepPerDetent: 0.15f);
            (h, v) = PageLuminanceGrid.ContentPointToScrollOffsets(
                lockedX, lockedY, nextZ, vw, vh, pagesWidth, pagesHeight, anchorX, anchorY, isHorizontallyCentered: true);
            zoom = nextZ;
        }
        Assert.Equal(0.25f, zoom, 3);
        Assert.Equal(0.0, h, 2);
        Assert.Equal(startV, v, 2);
        Assert.Equal(99, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, v, vh, pagesHeight * zoom - vh, zoom));
    }

    [Fact]
    public void PinchAnchor_CenteredAndClamped_KeepsTallDocumentAnchored()
    {
        const double vw = 1200.0;
        const double vh = 800.0;
        const double pagesWidth = 868.0;
        const double pagesHeight = 130_000.0;

        // At 0.25x, scaled width is 217 <= 1200 (centered at H=0).
        // Pinching to 0.50x (scaled width 434 <= 1200) must keep H=0 while anchoring page 100 vertically.
        var page100CenterY = 107_000.0;
        var v025 = page100CenterY * 0.25 - 400.0;
        var (h050, v050, z050) = PageLuminanceGrid.ComputePinchAnchor(
            currentHorizontalOffset: 0.0,
            currentVerticalOffset: v025,
            currentZoom: 0.25f,
            prevMidX: 600.0,
            prevMidY: 400.0,
            curMidX: 600.0,
            curMidY: 400.0,
            zoomRatio: 2.0,
            viewportWidth: vw,
            viewportHeight: vh,
            pagesWidth: pagesWidth,
            pagesHeight: pagesHeight,
            isHorizontallyCentered: true);

        Assert.Equal(0.50f, z050, 3);
        Assert.Equal(0.0, h050, 3);
        Assert.Equal(page100CenterY * 0.50 - 400.0, v050, 2);

        // Pinching from 0.50x -> 2.0x with midpoint panning down by +50px and right by +40px
        var (h200, v200, z200) = PageLuminanceGrid.ComputePinchAnchor(
            currentHorizontalOffset: h050,
            currentVerticalOffset: v050,
            currentZoom: z050,
            prevMidX: 600.0,
            prevMidY: 400.0,
            curMidX: 640.0,
            curMidY: 450.0,
            zoomRatio: 4.0,
            viewportWidth: vw,
            viewportHeight: vh,
            pagesWidth: pagesWidth,
            pagesHeight: pagesHeight,
            isHorizontallyCentered: true);

        Assert.Equal(2.0f, z200, 3);
        Assert.InRange(h200, 0.0, pagesWidth * 2.0 - vw);
        Assert.InRange(v200, 0.0, pagesHeight * 2.0 - vh);
        var (anchoredX, anchoredY) = PageLuminanceGrid.ViewportToContentPoint(
            h200, v200, z200, vw, vh, pagesWidth, pagesHeight, 640.0, 450.0, isHorizontallyCentered: true);
        Assert.Equal(pagesWidth * 0.5, anchoredX, 2);
        Assert.Equal(page100CenterY, anchoredY, 2);

        // Pinching past bottom edge clamps cleanly to ScrollableHeight / ScrollableWidth
        var (hClamp, vClamp, zClamp) = PageLuminanceGrid.ComputePinchAnchor(
            currentHorizontalOffset: pagesWidth * 2.0 - vw,
            currentVerticalOffset: pagesHeight * 2.0 - vh,
            currentZoom: 2.0f,
            prevMidX: 1100.0,
            prevMidY: 750.0,
            curMidX: 50.0,
            curMidY: 50.0,
            zoomRatio: 5.0,
            viewportWidth: vw,
            viewportHeight: vh,
            pagesWidth: pagesWidth,
            pagesHeight: pagesHeight,
            isHorizontallyCentered: true);

        Assert.Equal(5.0f, zClamp, 3);
        Assert.Equal(pagesWidth * 5.0 - vw, hClamp, 2);
        Assert.Equal(pagesHeight * 5.0 - vh, vClamp, 2);

        // Horizontal scroll mode (vertically centered): short pages stay at V=0 when scaledH <= vh
        var (hHoriz, vHoriz, zHoriz) = PageLuminanceGrid.ComputePinchAnchor(
            currentHorizontalOffset: 25_000.0,
            currentVerticalOffset: 0.0,
            currentZoom: 0.5f,
            prevMidX: 600.0,
            prevMidY: 400.0,
            curMidX: 600.0,
            curMidY: 400.0,
            zoomRatio: 1.5,
            viewportWidth: vw,
            viewportHeight: vh,
            pagesWidth: 100_000.0,
            pagesHeight: 1000.0,
            isHorizontallyCentered: false,
            isVerticallyCentered: true);

        Assert.Equal(0.75f, zHoriz, 3);
        Assert.Equal(0.0, vHoriz, 3); // 1000 * 0.75 = 750 <= 800
        Assert.Equal((25_000.0 + 600.0) * 1.5 - 600.0, hHoriz, 2);
    }

    [Fact]
    public void WheelZoomTarget_ScalesProportionallyForMouseAndPrecisionTouchpad()
    {
        // Standard discrete mouse wheel detent (+120 / -120) is symmetric
        var zUp = PageLuminanceGrid.ComputeWheelZoomTarget(1.0f, 120, stepPerDetent: 0.15f);
        Assert.Equal(1.15f, zUp, 4);
        var zBack = PageLuminanceGrid.ComputeWheelZoomTarget(zUp, -120, stepPerDetent: 0.15f);
        Assert.Equal(1.0f, zBack, 4);

        // 10 Precision Touchpad events of +12 equal 1 standard +120 notch
        var zPad = 1.0f;
        for (var i = 0; i < 10; i++)
            zPad = PageLuminanceGrid.ComputeWheelZoomTarget(zPad, 12, stepPerDetent: 0.15f);
        Assert.Equal(1.15f, zPad, 3);

        // Tiny touchpad delta at 0.25x still advances zoom smoothly
        var zTiny = PageLuminanceGrid.ComputeWheelZoomTarget(0.25f, 4, stepPerDetent: 0.15f);
        Assert.True(zTiny > 0.2505f && zTiny < 0.26f);

        // Bounds & NaN safety
        Assert.Equal(5.0f, PageLuminanceGrid.ComputeWheelZoomTarget(4.9f, 120, 0.15f), 3);
        Assert.Equal(0.25f, PageLuminanceGrid.ComputeWheelZoomTarget(0.26f, -120, 0.15f), 3);
        Assert.Equal(1.0f, PageLuminanceGrid.ComputeWheelZoomTarget(float.NaN, 0, 0.15f), 3);
    }

    [Fact]
    public void CurrentPageIndicator_StaysStableAtLowZoomAndBoundaries()
    {
        var intervals = Enumerable.Range(0, 100)
            .Select(i => (Start: 18.0 + i * 1075.0, Size: 1061.0))
            .ToArray();
        var pagesHeight = 18.0 + 100 * 1075.0 - 14.0 + 32.0;
        const double vh = 800.0;

        // At 0.25x, top of document (offset 0) reports page 0 even though viewport center is on page 1
        Assert.Equal(0, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, 0.0, vh, pagesHeight * 0.25 - vh, 0.25f));

        // Bottom of document reports last page (index 99)
        var maxScroll = pagesHeight * 0.25 - vh;
        Assert.Equal(99, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, maxScroll, vh, maxScroll, 0.25f));

        // Mid-document with 5px sliver of page 49 at top edge, page 50 centered -> reports page 50 (index 50)
        var page50CenterY = intervals[50].Start + intervals[50].Size * 0.5;
        var offsetAt025 = page50CenterY * 0.25 - vh * 0.5;
        Assert.Equal(50, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, offsetAt025, vh, maxScroll, 0.25f));

        // With DPI layout rounding scale (e.g. 1.004x actual height), scaled offset still resolves exact page 50
        var dpiScaledOffset = (page50CenterY * 1.004) * 0.25 - vh * 0.5;
        Assert.Equal(50, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, dpiScaledOffset, vh, maxScroll * 1.004, 0.25f, layoutScale: 1.004));
    }

    [Fact]
    public void ClampedZoomBoundaries_ZoomingPastMinOrMaxProducesNoOffsetJumpOrRerender()
    {
        const float minZoom = 0.25f;
        const float maxZoom = 5.0f;
        const double vw = 1200.0;
        const double vh = 800.0;
        const double pagesWidth = 868.0;

        var intervals = Enumerable.Range(0, 100)
            .Select(i => (Start: 18.0 + i * 1075.0, Size: 1061.0))
            .ToArray();
        var pagesHeight = 18.0 + 100 * 1075.0 - 14.0 + 32.0;
        var page50CenterY = intervals[50].Start + intervals[50].Size * 0.5;

        // 1. Floor (0.25x): repeated zoom-out wheel deltas and pinch-out ratios must stay at 0.25x with zero offset jump
        var floorH = 0.0;
        var floorV = PageLuminanceGrid.ClampScrollOffset(page50CenterY * minZoom - vh * 0.5, pagesHeight * minZoom - vh);
        var lastZoomRendered = minZoom;

        foreach (var wheelDelta in new[] { -120, -24, -4, -240 })
        {
            var nextZ = PageLuminanceGrid.ComputeWheelZoomTarget(minZoom, wheelDelta, stepPerDetent: 0.15f, minZoom, maxZoom);
            Assert.Equal(minZoom, nextZ, 4);
            Assert.True(Math.Abs(nextZ - minZoom) < 0.0002f);

            var (nextH, nextV, clampedZ) = PageLuminanceGrid.ComputeZoomAnchor(
                floorH, floorV, minZoom, nextZ,
                vw, vh, pagesWidth, pagesHeight,
                anchorX: 760.0, anchorY: 250.0,
                isHorizontallyCentered: true);
            Assert.Equal(minZoom, clampedZ, 4);
            Assert.Equal(floorH, nextH, 3);
            Assert.Equal(floorV, nextV, 3);
        }

        foreach (var pinchRatio in new[] { 0.85, 0.5, 0.2 })
        {
            var (nextH, nextV, clampedZ) = PageLuminanceGrid.ComputePinchAnchor(
                floorH, floorV, minZoom,
                prevMidX: 600.0, prevMidY: 400.0,
                curMidX: 600.0, curMidY: 400.0,
                zoomRatio: pinchRatio,
                viewportWidth: vw, viewportHeight: vh,
                pagesWidth: pagesWidth, pagesHeight: pagesHeight,
                isHorizontallyCentered: true,
                minZoom: minZoom, maxZoom: maxZoom);
            Assert.Equal(minZoom, clampedZ, 4);
            Assert.Equal(floorH, nextH, 3);
            Assert.Equal(floorV, nextV, 3);
        }

        // Simulated DirectManipulation rubber-band below 0.25x (0.25 -> 0.18 -> 0.22 -> 0.25):
        // clamping effective zoom keeps offsets, page index, and rerender trigger completely stable.
        var (floorContentX, floorContentY) = PageLuminanceGrid.ViewportToContentPoint(
            floorH, floorV, minZoom, vw, vh, pagesWidth, pagesHeight, vw * 0.5, vh * 0.5, isHorizontallyCentered: true);
        foreach (var rawZoom in new[] { 0.18f, 0.22f, 0.25f })
        {
            var clampedZoom = Math.Clamp(rawZoom, minZoom, maxZoom);
            Assert.False(Math.Abs(clampedZoom - lastZoomRendered) > 0.06f);
            var (nextH, nextV) = PageLuminanceGrid.ContentPointToScrollOffsets(
                floorContentX, floorContentY, clampedZoom, vw, vh, pagesWidth, pagesHeight,
                vw * 0.5, vh * 0.5, isHorizontallyCentered: true);
            Assert.Equal(floorH, nextH, 3);
            Assert.Equal(floorV, nextV, 3);
            Assert.Equal(50, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, nextV, vh, pagesHeight * clampedZoom - vh, clampedZoom));
        }

        // 2. Ceiling (5.0x): repeated zoom-in wheel deltas, pinch ratios, and rubber-band over-zoom (> 5.0x)
        // must produce zero offset jump and never trigger a redundant rerender (> 0.06 delta).
        var ceilH = PageLuminanceGrid.ClampScrollOffset(pagesWidth * 0.5 * maxZoom - vw * 0.5, pagesWidth * maxZoom - vw);
        var ceilV = PageLuminanceGrid.ClampScrollOffset(page50CenterY * maxZoom - vh * 0.5, pagesHeight * maxZoom - vh);
        lastZoomRendered = maxZoom;

        foreach (var wheelDelta in new[] { 120, 24, 4, 240 })
        {
            var nextZ = PageLuminanceGrid.ComputeWheelZoomTarget(maxZoom, wheelDelta, stepPerDetent: 0.15f, minZoom, maxZoom);
            Assert.Equal(maxZoom, nextZ, 4);
            Assert.True(Math.Abs(nextZ - maxZoom) < 0.0002f);

            var (nextH, nextV, clampedZ) = PageLuminanceGrid.ComputeZoomAnchor(
                ceilH, ceilV, maxZoom, nextZ,
                vw, vh, pagesWidth, pagesHeight,
                anchorX: 340.0, anchorY: 520.0,
                isHorizontallyCentered: true);
            Assert.Equal(maxZoom, clampedZ, 4);
            Assert.Equal(ceilH, nextH, 3);
            Assert.Equal(ceilV, nextV, 3);
        }

        foreach (var pinchRatio in new[] { 1.15, 2.0, 4.0 })
        {
            var (nextH, nextV, clampedZ) = PageLuminanceGrid.ComputePinchAnchor(
                ceilH, ceilV, maxZoom,
                prevMidX: 600.0, prevMidY: 400.0,
                curMidX: 600.0, curMidY: 400.0,
                zoomRatio: pinchRatio,
                viewportWidth: vw, viewportHeight: vh,
                pagesWidth: pagesWidth, pagesHeight: pagesHeight,
                isHorizontallyCentered: true,
                minZoom: minZoom, maxZoom: maxZoom);
            Assert.Equal(maxZoom, clampedZ, 4);
            Assert.Equal(ceilH, nextH, 3);
            Assert.Equal(ceilV, nextV, 3);
        }

        var (ceilContentX, ceilContentY) = PageLuminanceGrid.ViewportToContentPoint(
            ceilH, ceilV, maxZoom, vw, vh, pagesWidth, pagesHeight, vw * 0.5, vh * 0.5, isHorizontallyCentered: true);
        foreach (var rawZoom in new[] { 5.08f, 5.20f, 5.0f })
        {
            var clampedZoom = Math.Clamp(rawZoom, minZoom, maxZoom);
            Assert.False(Math.Abs(clampedZoom - lastZoomRendered) > 0.06f);
            var (nextH, nextV) = PageLuminanceGrid.ContentPointToScrollOffsets(
                ceilContentX, ceilContentY, clampedZoom, vw, vh, pagesWidth, pagesHeight,
                vw * 0.5, vh * 0.5, isHorizontallyCentered: true);
            Assert.Equal(ceilH, nextH, 3);
            Assert.Equal(ceilV, nextV, 3);
            Assert.Equal(50, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, nextV, vh, pagesHeight * clampedZoom - vh, clampedZoom));
        }
    }

    [Fact]
    public void ZoomingInOnPage_KeepsCurrentPageIndicatorStableWithAdjacentTopEdgeSliver()
    {
        const double vw = 1200.0;
        const double vh = 800.0;
        const double pagesWidth = 868.0;
        var intervals = Enumerable.Range(0, 40)
            .Select(i => (Start: 18.0 + i * 1075.0, Size: 1061.0))
            .ToArray();
        var pagesHeight = 18.0 + 40 * 1075.0 - 14.0 + 32.0;

        // Position viewport so a 1px sliver of page 9's bottom edge touches the top of the viewport,
        // while page 10 fills almost the entire viewport (including the viewport center).
        var zoom = 1.0f;
        var h = 0.0;
        var page9Bottom = intervals[9].Start + intervals[9].Size;
        var v = (page9Bottom - 1.0) * zoom;
        Assert.Equal(10, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, v, vh, pagesHeight * zoom - vh, zoom));

        foreach (var nextZoom in new[] { 1.15f, 1.5f, 2.5f, 4.0f, 5.0f })
        {
            (h, v, zoom) = PageLuminanceGrid.ComputeZoomAnchor(
                h, v, zoom, nextZoom,
                vw, vh, pagesWidth, pagesHeight,
                anchorX: vw * 0.5, anchorY: vh * 0.5,
                isHorizontallyCentered: true);

            Assert.Equal(10, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, v, vh, pagesHeight * zoom - vh, zoom));
        }
    }

    [Fact]
    public void LastPageAt25Percent_RubberBandRecoveryKeepsLastPagePinnedInView()
    {
        const float minZoom = 0.25f;
        const double vw = 1200.0;
        const double vh = 800.0;
        const double pagesWidth = 868.0;

        var intervals = Enumerable.Range(0, 20)
            .Select(i => (Start: 18.0 + i * 1075.0, Size: 1061.0))
            .ToArray();
        var pagesHeight = 18.0 + 20 * 1075.0 - 14.0 + 32.0;

        // Start at the bottom of the last page (index 19) at 0.25x
        var maxV025 = pagesHeight * minZoom - vh;
        var lastValidH = 0.0;
        var lastValidV = maxV025;
        var lastValidZoom = minZoom;

        Assert.Equal(19, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, lastValidV, vh, maxV025, minZoom));

        // DirectManipulation rubber-band below 0.25x (e.g. 0.245x, 0.18x) recovers using the last valid view
        // and keeps the last page pinned cleanly at maxV025 with zero upward/off-screen jump.
        foreach (var rawZoom in new[] { 0.245f, 0.20f, 0.15f })
        {
            var clampedZoom = Math.Clamp(rawZoom, minZoom, 5.0f);
            var (safeH, safeV, safeZ) = PageLuminanceGrid.ComputeZoomAnchor(
                lastValidH, lastValidV, lastValidZoom, clampedZoom,
                vw, vh, pagesWidth, pagesHeight,
                anchorX: vw * 0.5, anchorY: vh * 0.5,
                isHorizontallyCentered: true);

            Assert.Equal(minZoom, safeZ, 4);
            Assert.Equal(0.0, safeH, 3);
            Assert.Equal(maxV025, safeV, 3);
            Assert.Equal(19, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, safeV, vh, maxV025, safeZ));
        }

        // Fast pinch from 0.35x on the last page overshooting past 0.25x clamps directly to bottom of last page at 0.25x
        var maxV035 = pagesHeight * 0.35f - vh;
        var (fastH, fastV, fastZ) = PageLuminanceGrid.ComputeZoomAnchor(
            0.0, maxV035, 0.35f, minZoom,
            vw, vh, pagesWidth, pagesHeight,
            anchorX: vw * 0.5, anchorY: vh * 0.5,
            isHorizontallyCentered: true);
        Assert.Equal(minZoom, fastZ, 4);
        Assert.Equal(0.0, fastH, 3);
        Assert.Equal(maxV025, fastV, 3);
        Assert.Equal(19, PageLuminanceGrid.ResolveCurrentPageIndex(intervals, fastV, vh, maxV025, fastZ));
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

    [Fact]
    public void TitleBarPassthroughRect_ClipsToViewportAndScalesForHiDpi()
    {
        // Normal button inside title bar at 150% DPI (leaves top 6 DIPs draggable)
        var home = DisplayScaleMath.ComputeTitleBarPassthroughRectPx(
            leftDip: 2.0,
            topDip: 6.0,
            widthDip: 36.0,
            heightDip: 34.0,
            titleBarWidthDip: 600.0,
            titleBarHeightDip: 40.0,
            scaleFactor: 1.5);
        Assert.NotNull(home);
        Assert.Equal((3, 9, 54, 51), home!.Value);

        // Tab partially scrolled past the left edge of the TabView ScrollViewer clips cleanly
        var clippedTab = DisplayScaleMath.ComputeTitleBarPassthroughRectPx(
            leftDip: 40.0,
            topDip: 8.0,
            widthDip: 120.0,
            heightDip: 32.0,
            titleBarWidthDip: 600.0,
            titleBarHeightDip: 40.0,
            scaleFactor: 1.0,
            clipLeftDip: 80.0,
            clipRightDip: 300.0);
        Assert.Equal((80, 8, 80, 32), clippedTab!.Value);

        // Fully off-screen scrolled tab produces null (never creates invisible dead zones)
        var offscreenTab = DisplayScaleMath.ComputeTitleBarPassthroughRectPx(
            leftDip: 320.0,
            topDip: 8.0,
            widthDip: 120.0,
            heightDip: 32.0,
            titleBarWidthDip: 600.0,
            titleBarHeightDip: 40.0,
            scaleFactor: 1.25,
            clipLeftDip: 80.0,
            clipRightDip: 300.0);
        Assert.Null(offscreenTab);
    }

    [Fact]
    public void WindowDragThreshold_DistinguishesTapFromDragForMouseAndTouch()
    {
        // Small jitter does not trigger window drag
        Assert.False(DisplayScaleMath.HasExceededWindowDragThreshold(5.0, 5.0, isTouchInput: false));
        Assert.False(DisplayScaleMath.HasExceededWindowDragThreshold(6.0, 6.0, isTouchInput: true));

        // Deliberate movement triggers drag (8 DIP mouse, 10 DIP touch)
        Assert.True(DisplayScaleMath.HasExceededWindowDragThreshold(8.0, 0.0, isTouchInput: false));
        Assert.False(DisplayScaleMath.HasExceededWindowDragThreshold(8.0, 0.0, isTouchInput: true));
        Assert.True(DisplayScaleMath.HasExceededWindowDragThreshold(0.0, 10.0, isTouchInput: true));

        // Touch long-press detection distinguishes quick tap from hold
        Assert.False(DisplayScaleMath.IsTouchLongPress(200));
        Assert.True(DisplayScaleMath.IsTouchLongPress(450));
        Assert.True(DisplayScaleMath.IsTouchLongPress(1200));
    }

    [Fact]
    public void RestoredWindowPositionForDrag_AnchorsUnderPointerAndClampsY()
    {
        // Dragging from center (ratio 0.5) of maximized window keeps restored 1000px window centered on pointer
        var (x, y) = DisplayScaleMath.ComputeRestoredWindowPositionForDrag(
            pointerScreenX: 960,
            pointerScreenY: 20,
            horizontalRatio: 0.5,
            restoredWidthPx: 1000,
            dragOffsetYPx: 16,
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidthPx: 1920,
            workAreaHeightPx: 1040);
        Assert.Equal(460, x);
        Assert.Equal(4, y);

        // Extreme left ratio clamps to 0.1 so window stays reachable
        var (leftX, clampedY) = DisplayScaleMath.ComputeRestoredWindowPositionForDrag(
            pointerScreenX: 100,
            pointerScreenY: 5,
            horizontalRatio: 0.0,
            restoredWidthPx: 1000,
            dragOffsetYPx: 20,
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidthPx: 1920,
            workAreaHeightPx: 1040);
        Assert.Equal(0, leftX);
        Assert.Equal(0, clampedY);
    }

    [Fact]
    public void TouchPinchArbitration_BlocksSingleFingerObjectHitDuringMultiTouchOrPen()
    {
        // Clean first touch on an idle page slot is allowed to begin single-finger tap/drag immediately
        Assert.False(TouchPinchArbitration.ShouldIgnoreSingleFingerTouchStart(
            isPenDown: false,
            isTwoFingerGesture: false,
            activeTouchContactCount: 0,
            isExistingContact: false));

        // Finger 2 landing while Finger 1 is already tracked in _touchContacts MUST be ignored
        Assert.True(TouchPinchArbitration.ShouldIgnoreSingleFingerTouchStart(
            isPenDown: false,
            isTwoFingerGesture: false,
            activeTouchContactCount: 1,
            isExistingContact: false));

        // Touch during an active 2-finger gesture or while stylus is down MUST be ignored
        Assert.True(TouchPinchArbitration.ShouldIgnoreSingleFingerTouchStart(
            isPenDown: false,
            isTwoFingerGesture: true,
            activeTouchContactCount: 1,
            isExistingContact: true));
        Assert.True(TouchPinchArbitration.ShouldIgnoreSingleFingerTouchStart(
            isPenDown: true,
            isTwoFingerGesture: false,
            activeTouchContactCount: 0,
            isExistingContact: false));
    }

    [Fact]
    public void TouchPinchArbitration_SelectsNativeVsManualPinchSafely()
    {
        // Select tool (System manipulation), no child capture, all contacts on DM-compatible surfaces -> native 120fps pinch
        Assert.True(TouchPinchArbitration.ShouldUseNativeTwoFingerPinch(
            isReflowMode: false,
            slotUsesSystemManipulation: true,
            wasChildCapturingTouch: false,
            allContactsSupportNativePinch: true));

        // Finger 1 landed on a movable object and captured slot.Grid -> must use manual pinch takeover
        Assert.False(TouchPinchArbitration.ShouldUseNativeTwoFingerPinch(
            isReflowMode: false,
            slotUsesSystemManipulation: true,
            wasChildCapturingTouch: true,
            allContactsSupportNativePinch: true));

        // Either finger landed on a non-DM element (e.g. selected adorner, pin, or form control) -> manual pinch
        Assert.False(TouchPinchArbitration.ShouldUseNativeTwoFingerPinch(
            isReflowMode: false,
            slotUsesSystemManipulation: true,
            wasChildCapturingTouch: false,
            allContactsSupportNativePinch: false));

        // Active annotation/drawing tool (ManipulationModes.None) or Reflow mode -> manual pinch
        Assert.False(TouchPinchArbitration.ShouldUseNativeTwoFingerPinch(
            isReflowMode: false,
            slotUsesSystemManipulation: false,
            wasChildCapturingTouch: false,
            allContactsSupportNativePinch: true));
        Assert.False(TouchPinchArbitration.ShouldUseNativeTwoFingerPinch(
            isReflowMode: true,
            slotUsesSystemManipulation: true,
            wasChildCapturingTouch: false,
            allContactsSupportNativePinch: true));
    }

    [Fact]
    public void TouchPinchArbitration_BodySlopAndRightClickHoldTimingAreSnappy()
    {
        // Sub-slop micro-jitter while placing 2nd finger does not nudge an object
        Assert.False(TouchPinchArbitration.HasExceededBodyTouchMoveSlop(3.0, 4.0)); // dist 5 < 6
        Assert.True(TouchPinchArbitration.HasExceededBodyTouchMoveSlop(6.0, 0.0));
        Assert.False(TouchPinchArbitration.HasExceededBodyTouchMoveSlop(double.NaN, 10.0));

        // Touch right-click long-press is snappy (350ms, far faster than ~900ms Windows default)
        Assert.InRange(TouchPinchArbitration.TouchRightClickHoldMs, 280.0, 400.0);
    }

    [Fact]
    public void TouchPinchArbitration_CaptureLostRemovesContactUnlessSuppressed()
    {
        // Suppressed capture loss during internal rollback/handoff keeps the finger tracked for pinch
        Assert.False(TouchPinchArbitration.ShouldRemoveContactOnCaptureLost(suppressCaptureLossRemoval: true));

        // Any unsuppressed capture loss removes the contact so ghost fingers can never block subsequent taps
        Assert.True(TouchPinchArbitration.ShouldRemoveContactOnCaptureLost(suppressCaptureLossRemoval: false));
    }

    [Fact]
    public void TouchPinchArbitration_AdornerHitBoxAlwaysEnclosesTouchHitRadiusAcrossAllZoomLevels()
    {
        foreach (var zoom in new[] { 0.25, 0.5, 0.75, 1.0, 1.5, 2.5, 5.0 })
        {
            var m = TouchPinchArbitration.ComputeAdornerTouchMetrics(zoom, isTouch: true);

            // Visual ManipulationMode=None hit box half-size must strictly exceed the touch hit-test radius
            // so every matched touch press on a resize/rotation handle lands on the non-DM visual target.
            Assert.True(m.RotHitSize * 0.5 > m.RotHitRadius, $"RotHitSize too small at zoom {zoom}");
            Assert.True(m.HandleHitSize * 0.5 > m.HandleHitRadius, $"HandleHitSize too small at zoom {zoom}");

            // At standard zoom levels (0.5x–1.5x), screen-space touch footprint remains generous (~52–56 DIP)
            if (zoom is >= 0.5 and <= 1.5)
            {
                Assert.InRange(m.RotHitSize * zoom, 50.0, 62.0);
                Assert.InRange(m.HandleHitSize * zoom, 46.0, 58.0);
            }
        }
    }
}
