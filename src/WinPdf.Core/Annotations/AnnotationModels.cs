using WinPdf.Core.Models;

namespace WinPdf.Core.Annotations;

public enum AnnotationToolKind
{
    None = 0,
    Highlight = 1,
    Underline = 2,
    Strikethrough = 3,
    Ink = 4,
    Eraser = 5,
    TextBox = 6,
    StickyNote = 7,
    Rectangle = 8,
    Ellipse = 9,
    Line = 10,
    Arrow = 11,
    Signature = 12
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
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Normalized page-space stroke paths (1 stroke for Ink/Line/Arrow; multiple strokes for Signature).
    /// </summary>
    public List<List<NormalizedPoint>> Strokes { get; init; } = [];

    public int PageNumber => PageIndex + 1;

    public string DisplayKind => Kind switch
    {
        AnnotationToolKind.Highlight => "Highlight",
        AnnotationToolKind.Underline => "Underline",
        AnnotationToolKind.Strikethrough => "Strikethrough",
        AnnotationToolKind.Ink => "Ink",
        AnnotationToolKind.TextBox => "Text Box",
        AnnotationToolKind.StickyNote => "Sticky Note",
        AnnotationToolKind.Rectangle => "Rectangle",
        AnnotationToolKind.Ellipse => "Ellipse",
        AnnotationToolKind.Line => "Line",
        AnnotationToolKind.Arrow => "Arrow",
        AnnotationToolKind.Signature => "Signature",
        _ => "Annotation"
    };

    public PdfAnnotationSummary ToSummary() => new(
        PageIndex,
        -1,
        DisplayKind,
        string.IsNullOrWhiteSpace(Text) ? DisplayKind : Text,
        Author,
        Bounds,
        ColorArgb);
}
