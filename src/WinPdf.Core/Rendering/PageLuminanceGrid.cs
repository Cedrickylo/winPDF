namespace WinPdf.Core.Rendering;

/// <summary>
/// Compact 16×16 relative-luminance summary (256 bytes per rendered page) used by the PDF viewer's
/// auto-inverting overlay scrollbars without retaining full page bitmaps.
/// </summary>
public sealed class PageLuminanceGrid
{
    public const int GridSize = 16;
    private readonly byte[] _cells;

    public PageLuminanceGrid(byte[] cells)
    {
        if (cells.Length != GridSize * GridSize)
            throw new ArgumentException($"Expected {GridSize * GridSize} luminance cells.", nameof(cells));
        _cells = cells;
    }

    public byte[] CopyCells() => (byte[])_cells.Clone();

    public static PageLuminanceGrid FromBgra(ReadOnlySpan<byte> bgra, int width, int height)
    {
        var cells = new byte[GridSize * GridSize];
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
        {
            Array.Fill(cells, (byte)255);
            return new PageLuminanceGrid(cells);
        }

        var stride = width * 4;
        for (var cy = 0; cy < GridSize; cy++)
        {
            var y0 = cy * height / GridSize;
            var y1 = Math.Max(y0 + 1, (cy + 1) * height / GridSize);
            var stepY = Math.Max(1, (y1 - y0) / 8);

            for (var cx = 0; cx < GridSize; cx++)
            {
                var x0 = cx * width / GridSize;
                var x1 = Math.Max(x0 + 1, (cx + 1) * width / GridSize);
                var stepX = Math.Max(1, (x1 - x0) / 8);

                double sum = 0;
                int count = 0;

                for (var y = y0; y < y1; y += stepY)
                {
                    var rowOffset = y * stride;
                    for (var x = x0; x < x1; x += stepX)
                    {
                        var idx = rowOffset + x * 4;
                        if (idx + 2 >= bgra.Length) break;
                        double b = bgra[idx];
                        double g = bgra[idx + 1];
                        double r = bgra[idx + 2];
                        sum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
                        count++;
                    }
                }

                cells[cy * GridSize + cx] = count > 0
                    ? (byte)Math.Clamp(Math.Round(sum / count), 0, 255)
                    : (byte)255;
            }
        }

        return new PageLuminanceGrid(cells);
    }

    public static double ComputeRelativeLuminance(byte r, byte g, byte b) =>
        (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;

    /// <summary>
    /// Samples the average normalized luminance [0..1] over a visual-space normalized rectangle
    /// (in the page's already-rendered orientation).
    /// </summary>
    public double SampleNormalizedRegion(double x, double y, double width, double height)
    {
        var x0 = Math.Clamp(x, 0.0, 1.0);
        var y0 = Math.Clamp(y, 0.0, 1.0);
        var x1 = Math.Clamp(x + Math.Max(0.0, width), 0.0, 1.0);
        var y1 = Math.Clamp(y + Math.Max(0.0, height), 0.0, 1.0);

        if (x1 <= x0 && y1 <= y0)
            return SampleCellAt(x0, y0);

        var colStart = Math.Clamp((int)Math.Floor(x0 * GridSize), 0, GridSize - 1);
        var colEnd = Math.Clamp((int)Math.Ceiling(x1 * GridSize) - 1, colStart, GridSize - 1);
        var rowStart = Math.Clamp((int)Math.Floor(y0 * GridSize), 0, GridSize - 1);
        var rowEnd = Math.Clamp((int)Math.Ceiling(y1 * GridSize) - 1, rowStart, GridSize - 1);

        double sum = 0;
        int count = 0;
        for (var r = rowStart; r <= rowEnd; r++)
        {
            var rowOffset = r * GridSize;
            for (var c = colStart; c <= colEnd; c++)
            {
                sum += _cells[rowOffset + c];
                count++;
            }
        }

        return count > 0 ? (sum / count) / 255.0 : 1.0;
    }

    private double SampleCellAt(double nx, double ny)
    {
        var c = Math.Clamp((int)Math.Floor(nx * GridSize), 0, GridSize - 1);
        var r = Math.Clamp((int)Math.Floor(ny * GridSize), 0, GridSize - 1);
        return _cells[r * GridSize + c] / 255.0;
    }

    /// <summary>
    /// Hysteresis decision determining whether an overlay scrollbar thumb should use a light style
    /// (for dark backgrounds) or dark style (for light backgrounds), preventing flicker on mid-gray content.
    /// </summary>
    public static bool ResolveUseLightThumb(
        double backgroundLuminance,
        bool currentlyLightThumb,
        double switchToLightThreshold = 0.45,
        double switchToDarkThreshold = 0.55)
    {
        if (double.IsNaN(backgroundLuminance) || double.IsInfinity(backgroundLuminance))
            return currentlyLightThumb;

        if (backgroundLuminance < switchToLightThreshold)
            return true;
        if (backgroundLuminance > switchToDarkThreshold)
            return false;
        return currentlyLightThumb;
    }

    /// <summary>
    /// Computes safe, clamped scroll offsets that keep the content point under <paramref name="prevMid"/>
    /// anchored at <paramref name="curMid"/> when zooming from <paramref name="currentZoom"/> to <paramref name="nextZoom"/>.
    /// </summary>
    public static (double HorizontalOffset, double VerticalOffset, float ClampedZoom) ComputePinchAnchor(
        double currentHorizontalOffset,
        double currentVerticalOffset,
        float currentZoom,
        double prevMidX,
        double prevMidY,
        double curMidX,
        double curMidY,
        double zoomRatio,
        float minZoom = 0.25f,
        float maxZoom = 5.0f)
    {
        var safeCurrentZoom = (float.IsNaN(currentZoom) || float.IsInfinity(currentZoom) || currentZoom <= 0f)
            ? 1.0f
            : currentZoom;
        var safeRatio = (double.IsNaN(zoomRatio) || double.IsInfinity(zoomRatio) || zoomRatio <= 0.0)
            ? 1.0
            : zoomRatio;

        var nextZoom = Math.Clamp((float)(safeCurrentZoom * safeRatio), minZoom, maxZoom);
        var actualRatio = nextZoom / safeCurrentZoom;

        var nextH = (SanitizeOffset(currentHorizontalOffset) + prevMidX) * actualRatio - curMidX;
        var nextV = (SanitizeOffset(currentVerticalOffset) + prevMidY) * actualRatio - curMidY;

        return (Math.Max(0.0, SanitizeOffset(nextH)), Math.Max(0.0, SanitizeOffset(nextV)), nextZoom);
    }

    /// <summary>
    /// Computes safe, clamped scroll offsets that keep the content point under <paramref name="anchorX"/>/<paramref name="anchorY"/>
    /// anchored when zooming from <paramref name="currentZoom"/> to <paramref name="targetZoom"/>.
    /// Assumes native ScrollViewer centering (no artificial MinWidth/MinHeight on the zoomed content host):
    /// when scaled content is narrower than the viewport it sits centered at offset 0.
    /// </summary>
    public static (double HorizontalOffset, double VerticalOffset, float ClampedZoom) ComputeZoomAnchor(
        double currentHorizontalOffset,
        double currentVerticalOffset,
        float currentZoom,
        float targetZoom,
        double viewportWidth,
        double viewportHeight,
        double pagesWidth,
        double pagesHeight,
        double anchorX,
        double anchorY,
        bool isHorizontallyCentered,
        bool isVerticallyCentered = false,
        float minZoom = 0.25f,
        float maxZoom = 5.0f)
    {
        var safeOldZoom = (float.IsNaN(currentZoom) || float.IsInfinity(currentZoom) || currentZoom <= 0f)
            ? 1.0f
            : currentZoom;
        var safeTarget = (float.IsNaN(targetZoom) || float.IsInfinity(targetZoom))
            ? safeOldZoom
            : targetZoom;
        var nextZoom = Math.Clamp(safeTarget, minZoom, maxZoom);

        var safeVw = Math.Max(0.0, SanitizeOffset(viewportWidth));
        var safeVh = Math.Max(0.0, SanitizeOffset(viewportHeight));
        var safePagesW = Math.Max(0.0, SanitizeOffset(pagesWidth));
        var safePagesH = Math.Max(0.0, SanitizeOffset(pagesHeight));
        var safeAnchorX = SanitizeOffset(anchorX);
        var safeAnchorY = SanitizeOffset(anchorY);

        var oldScaledW = safePagesW * safeOldZoom;
        var newScaledW = safePagesW * nextZoom;
        var oldContentX = isHorizontallyCentered && oldScaledW <= safeVw
            ? safePagesW * 0.5 + (safeAnchorX - safeVw * 0.5) / safeOldZoom
            : (SanitizeOffset(currentHorizontalOffset) + safeAnchorX) / safeOldZoom;
        var nextH = isHorizontallyCentered && newScaledW <= safeVw
            ? 0.0
            : ClampScrollOffset(oldContentX * nextZoom - safeAnchorX, newScaledW - safeVw);

        var oldScaledH = safePagesH * safeOldZoom;
        var newScaledH = safePagesH * nextZoom;
        var oldContentY = isVerticallyCentered && oldScaledH <= safeVh
            ? safePagesH * 0.5 + (safeAnchorY - safeVh * 0.5) / safeOldZoom
            : (SanitizeOffset(currentVerticalOffset) + safeAnchorY) / safeOldZoom;
        var nextV = isVerticallyCentered && newScaledH <= safeVh
            ? 0.0
            : ClampScrollOffset(oldContentY * nextZoom - safeAnchorY, newScaledH - safeVh);

        return (nextH, nextV, nextZoom);
    }

    public static double ClampScrollOffset(double value, double scrollableExtent)
    {
        var max = Math.Max(0.0, SanitizeOffset(scrollableExtent));
        return Math.Clamp(SanitizeOffset(value), 0.0, max);
    }

    private static double SanitizeOffset(double value) =>
        (double.IsNaN(value) || double.IsInfinity(value)) ? 0.0 : value;
}
