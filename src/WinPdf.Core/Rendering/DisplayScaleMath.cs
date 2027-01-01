using WinPdf.Core.Services;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Pure, platform-agnostic DPI and display auto-scaling calculations for Per-Monitor V2 HiDPI support.
/// Converts between device-independent pixels (DIPs, 1/96 in) and physical screen pixels, clamps window
/// sizes/positions to display work areas (including negative multi-monitor coordinates), and computes
/// crisp native-resolution render targets for PDF pages, slides, and thumbnails.
/// </summary>
public static class DisplayScaleMath
{
    public const double MinScaleFactor = 0.5;
    public const double MaxScaleFactor = 5.0;

    public static double NormalizeScale(double scaleFactor)
    {
        if (double.IsNaN(scaleFactor) || double.IsInfinity(scaleFactor) || scaleFactor <= 0.0)
            return 1.0;

        return Math.Clamp(scaleFactor, MinScaleFactor, MaxScaleFactor);
    }

    public static int DipToPhysicalPixels(double dip, double scaleFactor)
    {
        var scale = NormalizeScale(scaleFactor);
        return (int)Math.Round(dip * scale, MidpointRounding.AwayFromZero);
    }

    public static double PhysicalPixelsToDip(double physicalPx, double scaleFactor)
    {
        var scale = NormalizeScale(scaleFactor);
        return physicalPx / scale;
    }

    /// <summary>
    /// Converts logical minimum window dimensions (DIPs) into physical pixels for OverlappedPresenter,
    /// clamped so the minimum never exceeds the target monitor's usable work area.
    /// </summary>
    public static (int MinWidthPx, int MinHeightPx) ComputeMinimumWindowSizePx(
        double minWidthDip,
        double minHeightDip,
        int workAreaWidthPx,
        int workAreaHeightPx,
        double scaleFactor)
    {
        var scale = NormalizeScale(scaleFactor);
        var minW = Math.Max(200, DipToPhysicalPixels(minWidthDip, scale));
        var minH = Math.Max(160, DipToPhysicalPixels(minHeightDip, scale));

        if (workAreaWidthPx > 0)
            minW = Math.Min(minW, Math.Max(200, workAreaWidthPx));
        if (workAreaHeightPx > 0)
            minH = Math.Min(minH, Math.Max(160, workAreaHeightPx));

        return (minW, minH);
    }

    /// <summary>
    /// Computes an initial physical-pixel window rectangle scaled for the monitor's DPI,
    /// auto-clamped to fit comfortably within the monitor's work area (up to 92% when the desired
    /// logical size would overflow high-scaled screens like 1080p @ 150%/175%), and centered inside
    /// the work area (preserving negative multi-monitor coordinates).
    /// </summary>
    public static (int X, int Y, int WidthPx, int HeightPx) ComputeInitialWindowBounds(
        double desiredWidthDip,
        double desiredHeightDip,
        double minWidthDip,
        double minHeightDip,
        int workAreaX,
        int workAreaY,
        int workAreaWidthPx,
        int workAreaHeightPx,
        double scaleFactor)
    {
        var scale = NormalizeScale(scaleFactor);
        var desiredW = Math.Max(200, DipToPhysicalPixels(desiredWidthDip, scale));
        var desiredH = Math.Max(160, DipToPhysicalPixels(desiredHeightDip, scale));
        var (minW, minH) = ComputeMinimumWindowSizePx(minWidthDip, minHeightDip, workAreaWidthPx, workAreaHeightPx, scale);

        var widthPx = Math.Max(minW, desiredW);
        var heightPx = Math.Max(minH, desiredH);

        if (workAreaWidthPx > 0)
        {
            var maxComfortableW = Math.Max(minW, (int)Math.Round(workAreaWidthPx * 0.92));
            widthPx = Math.Min(widthPx, Math.Min(workAreaWidthPx, maxComfortableW));
        }

        if (workAreaHeightPx > 0)
        {
            var maxComfortableH = Math.Max(minH, (int)Math.Round(workAreaHeightPx * 0.92));
            heightPx = Math.Min(heightPx, Math.Min(workAreaHeightPx, maxComfortableH));
        }

        var x = workAreaWidthPx > 0
            ? workAreaX + Math.Max(0, (workAreaWidthPx - widthPx) / 2)
            : workAreaX;
        var y = workAreaHeightPx > 0
            ? workAreaY + Math.Max(0, (workAreaHeightPx - heightPx) / 2)
            : workAreaY;

        return (x, y, widthPx, heightPx);
    }

    /// <summary>
    /// Clamps a physical window position within the target display's work area without assuming
    /// coordinates are non-negative (supports monitors positioned to the left or above the primary display).
    /// </summary>
    public static (int X, int Y) ClampWindowPositionToWorkArea(
        int desiredX,
        int desiredY,
        int windowWidthPx,
        int windowHeightPx,
        int workAreaX,
        int workAreaY,
        int workAreaWidthPx,
        int workAreaHeightPx)
    {
        if (workAreaWidthPx <= 0 || workAreaHeightPx <= 0)
            return (desiredX, desiredY);

        var maxX = workAreaX + Math.Max(0, workAreaWidthPx - Math.Max(0, windowWidthPx));
        var maxY = workAreaY + Math.Max(0, workAreaHeightPx - Math.Max(0, windowHeightPx));

        var clampedX = Math.Clamp(desiredX, workAreaX, maxX);
        var clampedY = Math.Clamp(desiredY, workAreaY, maxY);
        return (clampedX, clampedY);
    }

    /// <summary>
    /// Validates and clamps a previously saved normal/restored window rectangle to the target display's
    /// work area. Preserves pixel-perfect snapped windows (accounting for Windows 10/11 DWM invisible
    /// resize borders on left, right, and bottom edges) while safely rescuing windows from disconnected
    /// monitors, resolution shrinks, or corrupt settings.
    /// </summary>
    public static (int X, int Y, int WidthPx, int HeightPx) ComputeRestoredWindowBounds(
        int savedX,
        int savedY,
        int savedWidthPx,
        int savedHeightPx,
        double minWidthDip,
        double minHeightDip,
        int workAreaX,
        int workAreaY,
        int workAreaWidthPx,
        int workAreaHeightPx,
        double scaleFactor)
    {
        var scale = NormalizeScale(scaleFactor);
        var (minW, minH) = ComputeMinimumWindowSizePx(
            minWidthDip,
            minHeightDip,
            workAreaWidthPx,
            workAreaHeightPx,
            scale);

        // Allow up to ~10 DIPs for Windows 10/11 invisible DWM resize frames (left/right/bottom)
        // so windows snapped flush to a monitor edge reopen without a visible gap.
        var dwmBorderPx = DipToPhysicalPixels(10.0, scale);

        var widthPx = Math.Max(minW, savedWidthPx);
        var heightPx = Math.Max(minH, savedHeightPx);

        if (workAreaWidthPx > 0)
        {
            if (widthPx > workAreaWidthPx + (dwmBorderPx * 2))
                widthPx = Math.Max(minW, workAreaWidthPx);
        }

        if (workAreaHeightPx > 0)
        {
            if (heightPx > workAreaHeightPx + dwmBorderPx)
                heightPx = Math.Max(minH, workAreaHeightPx);
        }

        if (workAreaWidthPx <= 0 || workAreaHeightPx <= 0)
            return (savedX, savedY, widthPx, heightPx);

        var minAllowedX = workAreaX - dwmBorderPx;
        var maxAllowedX = workAreaX + workAreaWidthPx + dwmBorderPx - widthPx;
        var strictMaxX = workAreaX + Math.Max(0, workAreaWidthPx - widthPx);

        int x;
        if (maxAllowedX >= minAllowedX && savedX >= minAllowedX && savedX <= maxAllowedX)
        {
            x = savedX;
        }
        else
        {
            x = Math.Clamp(savedX, workAreaX, strictMaxX);
        }

        // Top edge never has an invisible DWM border; keep title bar strictly inside work area.
        var minAllowedY = workAreaY;
        var maxAllowedY = workAreaY + workAreaHeightPx + dwmBorderPx - heightPx;
        var strictMaxY = workAreaY + Math.Max(0, workAreaHeightPx - heightPx);

        int y;
        if (maxAllowedY >= minAllowedY && savedY >= minAllowedY && savedY <= maxAllowedY)
        {
            y = savedY;
        }
        else
        {
            y = Math.Clamp(savedY, workAreaY, strictMaxY);
        }

        return (x, y, widthPx, heightPx);
    }

    /// <summary>
    /// Ensures a tracked restored window rectangle belongs to the monitor where a maximized window
    /// currently lives (for example after the user moves a maximized window across monitors with
    /// Win+Shift+Arrow without restoring it). If the restored bounds already center inside the
    /// current work area they are kept unchanged; otherwise the restored size is re-centered inside
    /// the current work area so the next launch maximizes on the same monitor.
    /// </summary>
    public static (int X, int Y, int WidthPx, int HeightPx) AlignRestoredBoundsToWorkArea(
        int restoredX,
        int restoredY,
        int restoredWidthPx,
        int restoredHeightPx,
        double minWidthDip,
        double minHeightDip,
        int workAreaX,
        int workAreaY,
        int workAreaWidthPx,
        int workAreaHeightPx,
        double scaleFactor)
    {
        if (workAreaWidthPx <= 0 || workAreaHeightPx <= 0)
            return (restoredX, restoredY, restoredWidthPx, restoredHeightPx);

        var centerX = restoredX + (restoredWidthPx / 2);
        var centerY = restoredY + (restoredHeightPx / 2);
        var insideCurrentWorkArea =
            centerX >= workAreaX && centerX < workAreaX + workAreaWidthPx &&
            centerY >= workAreaY && centerY < workAreaY + workAreaHeightPx;

        if (insideCurrentWorkArea)
            return (restoredX, restoredY, restoredWidthPx, restoredHeightPx);

        var (_, _, clampedW, clampedH) = ComputeRestoredWindowBounds(
            workAreaX,
            workAreaY,
            restoredWidthPx,
            restoredHeightPx,
            minWidthDip,
            minHeightDip,
            workAreaX,
            workAreaY,
            workAreaWidthPx,
            workAreaHeightPx,
            scaleFactor);

        var centeredX = workAreaX + Math.Max(0, (workAreaWidthPx - clampedW) / 2);
        var centeredY = workAreaY + Math.Max(0, (workAreaHeightPx - clampedH) / 2);
        return (centeredX, centeredY, clampedW, clampedH);
    }

    /// <summary>
    /// Computes the initial zoom factor and optional pre-shrink baseline zoom when a PDF document
    /// first lays out inside a viewport. For fixed zoom preferences (ActualSize / Zoom125), if the
    /// page or spread would overflow a small viewport width, it automatically scales down to fit
    /// while recording the preferred baseline so widening or maximizing the window expands smoothly back.
    /// </summary>
    public static (float TargetZoom, float? PreferredZoomBeforeShrink) ComputeInitialPdfZoom(
        double viewportWidth,
        double viewportHeight,
        double pageTotalWidth,
        double pageLogicalHeight,
        DefaultZoomPreference preference,
        float minZoom = 0.25f,
        float maxZoom = 5.0f)
    {
        var safePageW = Math.Max(100.0, pageTotalWidth);
        var safePageH = Math.Max(100.0, pageLogicalHeight);

        switch (preference)
        {
            case DefaultZoomPreference.FitWidth:
            {
                var fitW = (float)Math.Clamp(Math.Max(80.0, viewportWidth - 56.0) / safePageW, minZoom, maxZoom);
                return (fitW, null);
            }
            case DefaultZoomPreference.FitPage:
            {
                var zx = Math.Max(80.0, viewportWidth - 56.0) / safePageW;
                var zy = Math.Max(80.0, viewportHeight - 40.0) / safePageH;
                var fitP = (float)Math.Clamp(Math.Min(zx, zy), minZoom, maxZoom);
                return (fitP, null);
            }
            default:
            {
                var preferred = preference == DefaultZoomPreference.Zoom125 ? 1.25f : 1.0f;
                var availableW = Math.Max(80.0, viewportWidth - 48.0);
                if (safePageW * preferred > availableW + 4.0)
                {
                    var fitZoom = (float)Math.Clamp(availableW / safePageW, minZoom, maxZoom);
                    return (fitZoom, preferred);
                }

                return (preferred, null);
            }
        }
    }

    public const double OrganizeMinCardWidth = 120.0;
    public const double OrganizeDefaultCardWidth = 188.0;
    public const double OrganizeMaxCardWidth = 376.0;
    public const int OrganizeMinZoomPercent = 64;
    public const int OrganizeMaxZoomPercent = 200;

    /// <summary>
    /// Converts an Organize view card width in DIPs to a display zoom percentage (188 DIPs = 100%).
    /// </summary>
    public static int CardWidthToOrganizeZoomPercent(double cardWidth)
    {
        if (double.IsNaN(cardWidth) || double.IsInfinity(cardWidth))
            return 100;
        var pct = (int)Math.Round((cardWidth / OrganizeDefaultCardWidth) * 100.0, MidpointRounding.AwayFromZero);
        return Math.Clamp(pct, OrganizeMinZoomPercent, OrganizeMaxZoomPercent);
    }

    /// <summary>
    /// Converts an Organize view zoom percentage back to a clamped card width in DIPs.
    /// </summary>
    public static double OrganizeZoomPercentToCardWidth(double zoomPercent)
    {
        if (double.IsNaN(zoomPercent) || double.IsInfinity(zoomPercent))
            return OrganizeDefaultCardWidth;
        var clampedPct = Math.Clamp(zoomPercent, OrganizeMinZoomPercent, OrganizeMaxZoomPercent);
        var width = Math.Round((clampedPct / 100.0) * OrganizeDefaultCardWidth, MidpointRounding.AwayFromZero);
        return Math.Clamp(width, OrganizeMinCardWidth, OrganizeMaxCardWidth);
    }

    /// <summary>
    /// Parses a user-typed numeric string with an optional trailing unit (e.g. "72 pt", "150%", "2.5")
    /// and clamps it into [<paramref name="min"/>, <paramref name="max"/>].
    /// </summary>
    public static bool TryParseNumericInput(
        string? raw,
        string? unitSuffix,
        double min,
        double max,
        out double clampedValue)
    {
        clampedValue = min;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var s = raw.Trim();
        if (!string.IsNullOrWhiteSpace(unitSuffix))
        {
            var trimmedUnit = unitSuffix.Trim();
            if (s.EndsWith(trimmedUnit, StringComparison.OrdinalIgnoreCase))
                s = s[..^trimmedUnit.Length].Trim();
        }

        // Also tolerate common trailing symbols if user typed them
        s = s.TrimEnd('%').Trim();
        if (s.Length == 0)
            return false;

        if (!double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var parsed) &&
            !double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out parsed))
        {
            return false;
        }

        if (double.IsNaN(parsed) || double.IsInfinity(parsed))
            return false;

        clampedValue = Math.Clamp(parsed, min, max);
        return true;
    }

    /// <summary>
    /// Normalizes a rubber-band marquee rectangle from any drag direction into non-negative (Left, Top, Width, Height).
    /// </summary>
    public static (double Left, double Top, double Width, double Height) ComputeMarqueeRect(
        double startX,
        double startY,
        double currentX,
        double currentY)
    {
        var left = Math.Min(startX, currentX);
        var top = Math.Min(startY, currentY);
        var width = Math.Abs(currentX - startX);
        var height = Math.Abs(currentY - startY);
        return (left, top, width, height);
    }

    /// <summary>
    /// Returns true once pointer movement exceeds the marquee activation slop.
    /// Touch uses a slightly larger threshold (8 DIPs) than mouse/pen (4 DIPs) so taps and long-presses stay crisp.
    /// </summary>
    public static bool HasExceededMarqueeDragThreshold(
        double deltaXDip,
        double deltaYDip,
        bool isTouchInput,
        double mouseThresholdDip = 4.0,
        double touchThresholdDip = 8.0)
    {
        var threshold = isTouchInput ? touchThresholdDip : mouseThresholdDip;
        return (deltaXDip * deltaXDip) + (deltaYDip * deltaYDip) >= (threshold * threshold);
    }

    /// <summary>
    /// Returns true if two axis-aligned rectangles overlap with positive area.
    /// </summary>
    public static bool RectsIntersect(
        double aLeft, double aTop, double aWidth, double aHeight,
        double bLeft, double bTop, double bWidth, double bHeight)
    {
        if (aWidth <= 0 || aHeight <= 0 || bWidth <= 0 || bHeight <= 0)
            return false;
        return aLeft < bLeft + bWidth &&
               aLeft + aWidth > bLeft &&
               aTop < bTop + bHeight &&
               aTop + aHeight > bTop;
    }

    /// <summary>
    /// Computes the resulting selection set for a rubber-band marquee drag following Windows Explorer semantics:
    /// plain drag replaces selection; Shift adds intersected items; Ctrl toggles intersected items against the initial snapshot.
    /// </summary>
    public static HashSet<int> ComputeMarqueeSelectionIndices(
        IReadOnlyCollection<int> initialSelected,
        IReadOnlyCollection<int> intersectedIndices,
        bool isCtrlHeld,
        bool isShiftHeld)
    {
        if (isCtrlHeld)
        {
            var result = new HashSet<int>(initialSelected);
            foreach (var idx in intersectedIndices)
            {
                if (!result.Add(idx))
                    result.Remove(idx);
            }
            return result;
        }

        if (isShiftHeld)
        {
            var result = new HashSet<int>(initialSelected);
            foreach (var idx in intersectedIndices)
                result.Add(idx);
            return result;
        }

        return new HashSet<int>(intersectedIndices);
    }

    /// <summary>
    /// Computes the native physical pixel width to rasterize a PDF page in the main viewport
    /// given its logical DIP width, current zoom factor, and display rasterization scale.
    /// </summary>
    public static int ComputePdfRenderWidthPx(
        double logicalWidthDip,
        double zoomFactor,
        double rasterizationScale,
        int minWidthPx = 240,
        int maxWidthPx = 4096)
    {
        var scale = NormalizeScale(rasterizationScale);
        var zoom = Math.Clamp(zoomFactor, 0.1, 10.0);
        var target = (int)Math.Round(Math.Max(1.0, logicalWidthDip) * zoom * scale);
        return Math.Clamp(target, minWidthPx, maxWidthPx);
    }

    /// <summary>
    /// Computes the native physical pixel width for page thumbnails and Organize grid cards.
    /// Applies a light 1.25x supersampling floor on 100% displays and scales natively on HiDPI displays.
    /// </summary>
    public static int ComputeThumbnailRenderWidthPx(
        double logicalWidthDip,
        double rasterizationScale,
        int minWidthPx = 160,
        int maxWidthPx = 1024)
    {
        var effectiveScale = Math.Max(NormalizeScale(rasterizationScale), 1.25);
        var target = (int)Math.Round(Math.Max(1.0, logicalWidthDip) * effectiveScale);
        return Math.Clamp(target, minWidthPx, maxWidthPx);
    }

    /// <summary>
    /// Computes the exact physical pixel width for a Stretch="Uniform" fullscreen slideshow page
    /// so both landscape and portrait slides render crisp at native 4K/HiDPI without wasting memory.
    /// </summary>
    public static int ComputeSlideRenderWidthPx(
        double viewportWidthDip,
        double viewportHeightDip,
        double pageWidthPts,
        double pageHeightPts,
        double rasterizationScale,
        int minWidthPx = 640,
        int maxWidthPx = 4096,
        int maxHeightPx = 4096)
    {
        var scale = NormalizeScale(rasterizationScale);
        var vpW = viewportWidthDip > 32 ? viewportWidthDip : 1280.0;
        var vpH = viewportHeightDip > 32 ? viewportHeightDip : 720.0;

        var safePageW = Math.Max(1.0, pageWidthPts);
        var safePageH = Math.Max(1.0, pageHeightPts);
        var pageAspect = safePageW / safePageH;

        var physVpW = vpW * scale;
        var physVpH = vpH * scale;

        double fittedWidthPx;
        if (physVpW / physVpH > pageAspect)
        {
            // Height-constrained (e.g. portrait slide on landscape display)
            fittedWidthPx = physVpH * pageAspect;
        }
        else
        {
            // Width-constrained (e.g. widescreen slide)
            fittedWidthPx = physVpW;
        }

        // Also ensure resulting height stays within maxHeightPx
        var maxWidthForHeight = maxHeightPx * pageAspect;
        var effectiveMaxW = Math.Max(minWidthPx, Math.Min(maxWidthPx, (int)Math.Floor(maxWidthForHeight)));

        return Math.Clamp((int)Math.Round(fittedWidthPx), minWidthPx, effectiveMaxW);
    }

    /// <summary>
    /// Computes exact pixel dimensions for PDFium bitmap allocation while preserving aspect ratio
    /// even when a very tall page reaches the maximum allowed height.
    /// </summary>
    public static (int WidthPx, int HeightPx) ComputeAspectPreservingBitmapSize(
        double pageWidthPts,
        double pageHeightPts,
        int targetWidthPx,
        int minDimPx = 32,
        int maxWidthPx = 4096,
        int maxHeightPx = 6144)
    {
        var safeW = Math.Max(1.0, pageWidthPts);
        var safeH = Math.Max(1.0, pageHeightPts);
        var aspectHOverW = safeH / safeW;

        var widthPx = Math.Clamp(targetWidthPx, minDimPx, maxWidthPx);
        var rawHeight = (int)Math.Round(widthPx * aspectHOverW);

        if (rawHeight > maxHeightPx)
        {
            var heightPx = maxHeightPx;
            var scaledWidth = Math.Clamp((int)Math.Round(heightPx / aspectHOverW), minDimPx, maxWidthPx);
            return (scaledWidth, heightPx);
        }

        return (widthPx, Math.Max(minDimPx, rawHeight));
    }

    /// <summary>
    /// Computes aspect-preserving PDFium bitmap dimensions capped by both maximum edge lengths
    /// and a total megapixel memory budget to prevent OOM crashes during deep zoom gestures.
    /// </summary>
    public static (int WidthPx, int HeightPx) ComputeBoundedPdfBitmapSize(
        double pageWidthPts,
        double pageHeightPts,
        int targetWidthPx,
        int minDimPx = 32,
        int maxWidthPx = 3200,
        int maxHeightPx = 4800,
        double maxMegapixels = 12.0)
    {
        var (w, h) = ComputeAspectPreservingBitmapSize(pageWidthPts, pageHeightPts, targetWidthPx, minDimPx, maxWidthPx, maxHeightPx);
        var maxPixels = Math.Max(100_000.0, maxMegapixels * 1_000_000.0);
        var totalPixels = (double)w * h;
        if (totalPixels > maxPixels)
        {
            var scale = Math.Sqrt(maxPixels / totalPixels);
            w = Math.Max(minDimPx, (int)Math.Floor(w * scale));
            h = Math.Max(minDimPx, (int)Math.Floor(h * scale));
        }

        return (w, h);
    }

    /// <summary>
    /// Computes safe ScrollViewer MinZoomFactor / MaxZoomFactor bounds around 1.0 for live pinch-to-zoom
    /// card resizing so DirectManipulation always spans the full [minCardWidth, maxCardWidth] range
    /// while strictly satisfying MinZoomFactor &lt; 1.0f &lt; MaxZoomFactor.
    /// </summary>
    public static (float MinZoomFactor, float MaxZoomFactor) ComputePinchZoomLimits(
        double currentCardWidth,
        double minCardWidth,
        double maxCardWidth)
    {
        var cur = Math.Clamp(currentCardWidth, minCardWidth, maxCardWidth);
        var minZoom = Math.Clamp((float)(minCardWidth / cur), 0.2f, 0.95f);
        var maxZoom = Math.Clamp((float)(maxCardWidth / cur), 1.05f, 4.0f);
        return (minZoom, maxZoom);
    }

    /// <summary>
    /// Computes the resulting clamped card width from a pinch base width and ScrollViewer ZoomFactor.
    /// </summary>
    public static double ComputePinchedCardWidth(
        double baseCardWidth,
        double zoomFactor,
        double minCardWidth,
        double maxCardWidth)
    {
        if (double.IsNaN(zoomFactor) || double.IsInfinity(zoomFactor) || zoomFactor <= 0.0)
            return Math.Clamp(Math.Round(baseCardWidth), minCardWidth, maxCardWidth);

        return Math.Clamp(Math.Round(baseCardWidth * zoomFactor), minCardWidth, maxCardWidth);
    }

    /// <summary>
    /// Clips a title-bar interactive control's DIP rectangle to the title bar bounds (and optional
    /// horizontal viewport clip such as a TabView's ScrollViewer) and converts it to physical pixels
    /// for InputNonClientPointerSource Passthrough regions. Returns null if empty or outside bounds.
    /// </summary>
    public static (int X, int Y, int Width, int Height)? ComputeTitleBarPassthroughRectPx(
        double leftDip,
        double topDip,
        double widthDip,
        double heightDip,
        double titleBarWidthDip,
        double titleBarHeightDip,
        double scaleFactor,
        double? clipLeftDip = null,
        double? clipRightDip = null)
    {
        if (widthDip <= 0.0 || heightDip <= 0.0 || titleBarWidthDip <= 0.0 || titleBarHeightDip <= 0.0)
            return null;

        var minLeft = clipLeftDip.HasValue ? Math.Max(0.0, clipLeftDip.Value) : 0.0;
        var maxRight = clipRightDip.HasValue ? Math.Min(titleBarWidthDip, clipRightDip.Value) : titleBarWidthDip;

        var left = Math.Max(minLeft, leftDip);
        var top = Math.Max(0.0, topDip);
        var right = Math.Min(maxRight, leftDip + widthDip);
        var bottom = Math.Min(titleBarHeightDip, topDip + heightDip);

        if (right <= left || bottom <= top)
            return null;

        var scale = NormalizeScale(scaleFactor);
        var x = (int)Math.Floor(left * scale);
        var y = (int)Math.Floor(top * scale);
        var r = (int)Math.Ceiling(right * scale);
        var b = (int)Math.Ceiling(bottom * scale);

        if (r <= x || b <= y)
            return null;

        return (x, y, r - x, b - y);
    }

    /// <summary>
    /// Returns true once pointer movement from its press origin exceeds the window-drag threshold.
    /// Touch uses a slightly larger threshold than mouse/pen to prevent accidental drags during taps.
    /// </summary>
    public static bool HasExceededWindowDragThreshold(
        double deltaXDip,
        double deltaYDip,
        bool isTouchInput,
        double mouseThresholdDip = 8.0,
        double touchThresholdDip = 10.0)
    {
        var threshold = isTouchInput ? touchThresholdDip : mouseThresholdDip;
        return (deltaXDip * deltaXDip) + (deltaYDip * deltaYDip) >= (threshold * threshold);
    }

    /// <summary>
    /// Returns true when a touch press was held long enough to be treated as a hold rather than a tap.
    /// </summary>
    public static bool IsTouchLongPress(long elapsedMs, long longPressThresholdMs = 450)
        => elapsedMs >= longPressThresholdMs;

    /// <summary>
    /// Computes the restored window top-left physical position when tearing off a maximized window
    /// by dragging on the title bar, keeping the window horizontally anchored under the pointer.
    /// </summary>
    public static (int WindowX, int WindowY) ComputeRestoredWindowPositionForDrag(
        int pointerScreenX,
        int pointerScreenY,
        double horizontalRatio,
        int restoredWidthPx,
        int dragOffsetYPx,
        int workAreaX,
        int workAreaY,
        int workAreaWidthPx,
        int workAreaHeightPx)
    {
        var clampedRatio = Math.Clamp(horizontalRatio, 0.1, 0.9);
        var anchorOffsetX = (int)Math.Round(Math.Max(1, restoredWidthPx) * clampedRatio);
        var anchorOffsetY = Math.Max(4, dragOffsetYPx);

        var desiredX = pointerScreenX - anchorOffsetX;
        var desiredY = pointerScreenY - anchorOffsetY;

        if (workAreaWidthPx > 0 && workAreaHeightPx > 0)
        {
            var maxY = workAreaY + Math.Max(0, workAreaHeightPx - 48);
            desiredY = Math.Clamp(desiredY, workAreaY, maxY);
        }

        return (desiredX, desiredY);
    }
}
