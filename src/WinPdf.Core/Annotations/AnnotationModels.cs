using WinPdf.Core.Models;

namespace WinPdf.Core.Annotations;

public enum AnnotationToolKind
{
    None = 0,
    Highlight = 1,
    Underline = 2,
    Strikethrough = 3,
    AreaHighlight = 4,
    Ink = 5,
    Eraser = 6,
    TextBox = 7,
    StickyNote = 8,
    Rectangle = 9,
    Ellipse = 10,
    Line = 11,
    Arrow = 12,
    Stamp = 13,
    AddText = 14,
    Image = 15,
    Link = 16,
    FormMark = 17,
    Signature = 18,
    Redact = 19,
    FileAttachment = 20
}

public enum EraserMode
{
    Stroke = 0,
    Brush = 1
}

/// <summary>
/// Normalized point in [0..1] page coordinates with optional pen/touch pressure in [0..1].
/// </summary>
public readonly record struct NormalizedPoint(double X, double Y, float Pressure = 0.5f);

public sealed class AnnotationItem
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required int PageIndex { get; init; }
    public required AnnotationToolKind Kind { get; init; }
    public PdfNormalizedRect Bounds { get; set; }
    public uint ColorArgb { get; set; } = 0xFFFFD400;
    public double StrokeWidth { get; set; } = 2.5;
    public double Opacity { get; set; } = 1.0;
    public double FontSize { get; set; } = 13.0;
    public string Text { get; set; } = string.Empty;
    public string Author { get; set; } = Environment.UserName;
    public string? ImagePath { get; set; }
    public string? AttachmentFilePath { get; set; }
    public string? LinkUrl { get; set; }
    public int? LinkPageIndex { get; set; }
    public string? LinkDisplayText { get; set; }
    public string? FormMarkSymbol { get; set; }
    public uint? BackgroundCoverArgb { get; set; }
    public double RotationDegrees { get; set; }
    public int? SourceAnnotIndex { get; set; }
    public bool IsFromPdf { get; set; }
    public bool IsModified { get; set; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Normalized page-space stroke paths (1 stroke for Ink/Line/Arrow; multiple strokes for Signature).
    /// </summary>
    public List<List<NormalizedPoint>> Strokes { get; init; } = [];

    /// <summary>
    /// Exact text-snapped per-line rectangles for text markup annotations (Highlight, Underline, Strikethrough).
    /// </summary>
    public List<PdfNormalizedRect> TextRects { get; init; } = [];

    public int PageNumber => PageIndex + 1;

    public string DisplayKind => Kind switch
    {
        AnnotationToolKind.Highlight => "Highlight",
        AnnotationToolKind.Underline => "Underline",
        AnnotationToolKind.Strikethrough => "Strikethrough",
        AnnotationToolKind.AreaHighlight => "Area Highlight",
        AnnotationToolKind.Ink => "Ink",
        AnnotationToolKind.TextBox => "Text Box",
        AnnotationToolKind.StickyNote => "Sticky Note",
        AnnotationToolKind.Rectangle => "Rectangle",
        AnnotationToolKind.Ellipse => "Oval",
        AnnotationToolKind.Line => "Line",
        AnnotationToolKind.Arrow => "Arrow",
        AnnotationToolKind.Stamp => "Stamp",
        AnnotationToolKind.AddText => "Added Text",
        AnnotationToolKind.Image => "Image",
        AnnotationToolKind.Link => "Link",
        AnnotationToolKind.FormMark => "Form Mark",
        AnnotationToolKind.Signature => "Signature",
        AnnotationToolKind.Redact => "Redaction",
        AnnotationToolKind.FileAttachment => "File Attachment",
        _ => "Annotation"
    };

    public PdfAnnotationSummary ToSummary()
    {
        var summary = !string.IsNullOrWhiteSpace(Text)
            ? Text
            : !string.IsNullOrWhiteSpace(LinkUrl)
                ? LinkUrl
                : LinkPageIndex.HasValue
                    ? $"Go to page {LinkPageIndex.Value + 1}"
                    : !string.IsNullOrWhiteSpace(FormMarkSymbol)
                        ? $"Form mark ({FormMarkSymbol})"
                        : DisplayKind;
        return new PdfAnnotationSummary(PageIndex, -1, DisplayKind, summary, Author, Bounds, ColorArgb);
    }
}

/// <summary>
/// Pure rotation and local-space hit-testing math shared by the interactive viewport, undo store,
/// PDF annotation saver, and unit tests.
/// </summary>
public static class AnnotationRotationMath
{
    public static bool IsRotatableKind(AnnotationToolKind kind) =>
        kind is not (AnnotationToolKind.Highlight or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough
            or AnnotationToolKind.FileAttachment);

    /// <summary>
    /// Normalizes an angle in degrees to the range (-180, 180].
    /// </summary>
    public static double NormalizeAngle(double degrees)
    {
        if (double.IsNaN(degrees) || double.IsInfinity(degrees))
            return 0.0;
        var a = degrees % 360.0;
        if (a <= -180.0) a += 360.0;
        else if (a > 180.0) a -= 360.0;
        return Math.Abs(a) < 0.0001 ? 0.0 : a;
    }

    /// <summary>
    /// Applies smart angle snapping: snaps strictly to 15° increments when <paramref name="snapToStep15"/> is true,
    /// or softly snaps within ±4° of cardinal angles (0°, ±90°, 180°) otherwise.
    /// </summary>
    public static double SnapAngle(double degrees, bool snapToStep15, double cardinalSnapTolerance = 4.0)
    {
        var norm = NormalizeAngle(degrees);
        if (snapToStep15)
            return NormalizeAngle(Math.Round(norm / 15.0) * 15.0);

        ReadOnlySpan<double> cardinals = [0.0, 90.0, -90.0, 180.0, -180.0];
        foreach (var c in cardinals)
        {
            if (Math.Abs(norm - c) <= cardinalSnapTolerance)
                return NormalizeAngle(c);
        }

        return norm;
    }

    /// <summary>
    /// Rotates point (px, py) around center (cx, cy) by <paramref name="angleDegrees"/> clockwise (screen Y-down).
    /// </summary>
    public static (double X, double Y) RotatePoint(double px, double py, double cx, double cy, double angleDegrees)
    {
        if (Math.Abs(angleDegrees) < 0.001)
            return (px, py);

        var rad = angleDegrees * Math.PI / 180.0;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        var dx = px - cx;
        var dy = py - cy;
        return (cx + dx * cos - dy * sin, cy + dx * sin + dy * cos);
    }

    /// <summary>
    /// Computes the axis-aligned bounding box (x, y, width, height) of a rectangle rotated around its center.
    /// </summary>
    public static (double X, double Y, double Width, double Height) ComputeRotatedAabb(
        double x,
        double y,
        double width,
        double height,
        double angleDegrees)
    {
        if (Math.Abs(angleDegrees) < 0.001)
            return (x, y, width, height);

        var cx = x + width * 0.5;
        var cy = y + height * 0.5;
        var hw = width * 0.5;
        var hh = height * 0.5;
        var rad = Math.Abs(angleDegrees) * Math.PI / 180.0;
        var cos = Math.Abs(Math.Cos(rad));
        var sin = Math.Abs(Math.Sin(rad));
        var rotW = width * cos + height * sin;
        var rotH = width * sin + height * cos;
        return (cx - rotW * 0.5, cy - rotH * 0.5, rotW, rotH);
    }
}

/// <summary>
/// Shared numeric limits for annotation styling sliders, custom typed inputs, interactive drag-resize,
/// and PDF saving/reloading so all layers agree on valid ranges.
/// </summary>
public static class AnnotationLimits
{
    public const double MinFontSize = 6.0;
    public const double SliderMinFontSize = 8.0;
    public const double SliderMaxFontSize = 144.0;
    public const double MaxFontSize = 200.0;

    public const double MinStrokeWidth = 0.5;
    public const double SliderMinStrokeWidth = 1.0;
    public const double SliderMaxStrokeWidth = 14.0;
    public const double MaxStrokeWidth = 40.0;

    public const double MinOpacityPercent = 1.0;
    public const double SliderMinOpacityPercent = 10.0;
    public const double MaxOpacityPercent = 100.0;

    public const double MinEraserBrushSize = 4.0;
    public const double SliderMinEraserBrushSize = 6.0;
    public const double SliderMaxEraserBrushSize = 48.0;
    public const double MaxEraserBrushSize = 120.0;

    public const double MinSignatureWidthPercent = 5.0;
    public const double SliderMinSignatureWidthPercent = 10.0;
    public const double SliderMaxSignatureWidthPercent = 45.0;
    public const double MaxSignatureWidthPercent = 90.0;
}

/// <summary>
/// Pure anchor-preserving corner resize math for text annotations (TextBox, AddText, text Links)
/// so dragging past minimum/maximum font size or page edge limits never drifts the element.
/// </summary>
public static class AnnotationResizeMath
{
    /// <summary>
    /// Computes the uniform proportional scale factor when dragging corner <paramref name="corner"/>
    /// (0=NW, 1=NE, 2=SW, 3=SE) of <paramref name="orig"/> to <paramref name="cur"/> in page coordinates.
    /// Projects pointer displacement onto the box diagonal from the opposite anchor corner so resizing
    /// is smooth in all directions and monotonically clamps when dragged past the anchor.
    /// </summary>
    public static double ComputeAnchoredTextScale(
        PdfNormalizedRect orig,
        int corner,
        NormalizedPoint cur,
        double rotationDegrees = 0.0)
    {
        var cx = orig.X + orig.Width * 0.5;
        var cy = orig.Y + orig.Height * 0.5;
        var (curX, curY) = Math.Abs(rotationDegrees) > 0.05
            ? AnnotationRotationMath.RotatePoint(cur.X, cur.Y, cx, cy, -rotationDegrees)
            : (cur.X, cur.Y);

        var anchorX = (corner is 0 or 2) ? (orig.X + orig.Width) : orig.X;
        var anchorY = (corner is 0 or 1) ? (orig.Y + orig.Height) : orig.Y;

        var spanX = (corner is 0 or 2) ? (anchorX - curX) : (curX - anchorX);
        var spanY = (corner is 0 or 1) ? (anchorY - curY) : (curY - anchorY);

        var scaleX = spanX / Math.Max(0.0001, orig.Width);
        var scaleY = spanY / Math.Max(0.0001, orig.Height);
        return (scaleX + scaleY) * 0.5;
    }

    /// <summary>
    /// Positions a resized rectangle of size (<paramref name="newWidth"/>, <paramref name="newHeight"/>)
    /// so that the corner opposite to <paramref name="corner"/> (0=NW, 1=NE, 2=SW, 3=SE) remains strictly
    /// pinned at its original page-space location, including when the element is rotated.
    /// </summary>
    public static PdfNormalizedRect ComputeAnchoredRect(
        PdfNormalizedRect orig,
        int corner,
        double newWidth,
        double newHeight,
        double rotationDegrees = 0.0)
    {
        var origCx = orig.X + orig.Width * 0.5;
        var origCy = orig.Y + orig.Height * 0.5;

        var anchorLocalX = (corner is 0 or 2) ? (orig.X + orig.Width) : orig.X;
        var anchorLocalY = (corner is 0 or 1) ? (orig.Y + orig.Height) : orig.Y;

        var (anchorPageX, anchorPageY) = Math.Abs(rotationDegrees) > 0.05
            ? AnnotationRotationMath.RotatePoint(anchorLocalX, anchorLocalY, origCx, origCy, rotationDegrees)
            : (anchorLocalX, anchorLocalY);

        var dxLocal = (corner is 0 or 2) ? newWidth * 0.5 : -newWidth * 0.5;
        var dyLocal = (corner is 0 or 1) ? newHeight * 0.5 : -newHeight * 0.5;

        var (offX, offY) = Math.Abs(rotationDegrees) > 0.05
            ? AnnotationRotationMath.RotatePoint(dxLocal, dyLocal, 0.0, 0.0, rotationDegrees)
            : (dxLocal, dyLocal);

        var newCx = anchorPageX - offX;
        var newCy = anchorPageY - offY;
        return new PdfNormalizedRect(newCx - newWidth * 0.5, newCy - newHeight * 0.5, newWidth, newHeight);
    }

    /// <summary>
    /// Returns true if the (possibly rotated) rectangle fits inside the page bounds with the given margin.
    /// </summary>
    public static bool FitsWithinPage(PdfNormalizedRect rect, double rotationDegrees = 0.0, double margin = 0.004)
    {
        var (x, y, w, h) = AnnotationRotationMath.ComputeRotatedAabb(rect.X, rect.Y, rect.Width, rect.Height, rotationDegrees);
        return x >= margin && y >= margin && (x + w) <= (1.0 - margin) && (y + h) <= (1.0 - margin);
    }
}
