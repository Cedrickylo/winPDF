using PdfSharp.Drawing;
using PdfSharp.Pdf;
using WinPdf.Core.Models;

namespace WinPdf.Core.Annotations;

/// <summary>
/// Maps coordinates accurately between visual normalized page space ([0..1], top-left origin,
/// after applying the PDF page's inherent /Rotate and /CropBox) and PDF default user space
/// (bottom-left MediaBox origin, unrotated).
/// </summary>
public readonly struct PdfPageCoordinateTransform
{
    public double MediaX1 { get; }
    public double MediaY1 { get; }
    public double MediaX2 { get; }
    public double MediaY2 { get; }
    public double BoxX { get; }
    public double BoxY { get; }
    public double BoxWidth { get; }
    public double BoxHeight { get; }
    public int RotationDegrees { get; }
    public double VisualWidth { get; }
    public double VisualHeight { get; }

    public PdfPageCoordinateTransform(PdfPage page)
    {
        var media = page.MediaBox;
        if (media.IsZero)
            media = new PdfRectangle(new XPoint(0, 0), new XPoint(page.Width.Point, page.Height.Point));

        var crop = page.CropBox.IsZero ? media : page.CropBox;

        MediaX1 = Math.Min(media.X1, media.X2);
        MediaY1 = Math.Min(media.Y1, media.Y2);
        MediaX2 = Math.Max(media.X1, media.X2);
        MediaY2 = Math.Max(media.Y1, media.Y2);

        BoxX = Math.Min(crop.X1, crop.X2);
        BoxY = Math.Min(crop.Y1, crop.Y2);
        BoxWidth = Math.Max(1.0, Math.Abs(crop.X2 - crop.X1));
        BoxHeight = Math.Max(1.0, Math.Abs(crop.Y2 - crop.Y1));

        RotationDegrees = NormalizeRotation(page.Rotate);
        var isOdd = RotationDegrees is 90 or 270;
        VisualWidth = isOdd ? BoxHeight : BoxWidth;
        VisualHeight = isOdd ? BoxWidth : BoxHeight;
    }

    public static int NormalizeRotation(int rotateDegrees)
    {
        var r = ((rotateDegrees % 360) + 360) % 360;
        return r switch
        {
            90 => 90,
            180 => 180,
            270 => 270,
            _ => 0
        };
    }

    /// <summary>
    /// Converts a visual normalized point (0..1, top-left origin on the displayed rotated page)
    /// into PDF default user space coordinates (bottom-left origin, unrotated).
    /// </summary>
    public (double PdfX, double PdfY) VisualNormalizedToPdfUserSpace(double vx, double vy)
    {
        return RotationDegrees switch
        {
            90 => (BoxX + vy * BoxWidth, BoxY + vx * BoxHeight),
            180 => (BoxX + (1.0 - vx) * BoxWidth, BoxY + vy * BoxHeight),
            270 => (BoxX + (1.0 - vy) * BoxWidth, BoxY + (1.0 - vx) * BoxHeight),
            _ => (BoxX + vx * BoxWidth, BoxY + (1.0 - vy) * BoxHeight)
        };
    }

    /// <summary>
    /// Converts a PDF default user space point into visual normalized coordinates (0..1, top-left origin).
    /// </summary>
    public (double Vx, double Vy) PdfUserSpaceToVisualNormalized(double pdfX, double pdfY)
    {
        var u = (pdfX - BoxX) / BoxWidth;
        var v = (pdfY - BoxY) / BoxHeight;
        return RotationDegrees switch
        {
            90 => (v, u),
            180 => (1.0 - u, v),
            270 => (1.0 - v, 1.0 - u),
            _ => (u, 1.0 - v)
        };
    }

    public PdfRectangle VisualNormalizedRectToPdfRectangle(PdfNormalizedRect nr, double minVisualWidthPt = 0, double minVisualHeightPt = 0)
    {
        var nw = minVisualWidthPt > 0 ? Math.Max(nr.Width, minVisualWidthPt / VisualWidth) : nr.Width;
        var nh = minVisualHeightPt > 0 ? Math.Max(nr.Height, minVisualHeightPt / VisualHeight) : nr.Height;
        var (x1, y1) = VisualNormalizedToPdfUserSpace(nr.X, nr.Y);
        var (x2, y2) = VisualNormalizedToPdfUserSpace(nr.X + nw, nr.Y + nh);
        return new PdfRectangle(
            new XPoint(Math.Min(x1, x2), Math.Min(y1, y2)),
            new XPoint(Math.Max(x1, x2), Math.Max(y1, y2)));
    }

    public PdfNormalizedRect PdfRectangleToVisualNormalizedRect(PdfRectangle rect)
    {
        var (x1, y1) = PdfUserSpaceToVisualNormalized(rect.X1, rect.Y1);
        var (x2, y2) = PdfUserSpaceToVisualNormalized(rect.X2, rect.Y2);
        var minX = Math.Clamp(Math.Min(x1, x2), 0.0, 1.0);
        var maxX = Math.Clamp(Math.Max(x1, x2), 0.0, 1.0);
        var minY = Math.Clamp(Math.Min(y1, y2), 0.0, 1.0);
        var maxY = Math.Clamp(Math.Max(y1, y2), 0.0, 1.0);
        return new PdfNormalizedRect(minX, minY, Math.Max(0.0, maxX - minX), Math.Max(0.0, maxY - minY));
    }

    /// <summary>
    /// Returns the 4 PDF QuadPoints corners in PDF spec order (visual top-left, top-right, bottom-left, bottom-right).
    /// </summary>
    public ((double X, double Y) TopLeft, (double X, double Y) TopRight, (double X, double Y) BottomLeft, (double X, double Y) BottomRight)
        VisualNormalizedRectToPdfQuadPoints(PdfNormalizedRect nr)
    {
        var tl = VisualNormalizedToPdfUserSpace(nr.X, nr.Y);
        var tr = VisualNormalizedToPdfUserSpace(nr.X + nr.Width, nr.Y);
        var bl = VisualNormalizedToPdfUserSpace(nr.X, nr.Y + nr.Height);
        var br = VisualNormalizedToPdfUserSpace(nr.X + nr.Width, nr.Y + nr.Height);
        return (tl, tr, bl, br);
    }

    /// <summary>
    /// Applies a transform to a page XGraphics (created from XGraphics.FromPdfPage) so that drawing
    /// in visual top-down coordinates [0..VisualWidth, 0..VisualHeight] lands at the exact annotated
    /// spot and upright orientation regardless of /Rotate or /CropBox.
    /// </summary>
    public void ApplyVisualTransform(XGraphics gfx)
    {
        // PdfSharp XGraphics maps (xgX, xgY) -> PDF (MediaX1 + xgX, MediaY2 - xgY)
        switch (RotationDegrees)
        {
            case 90:
                gfx.TranslateTransform(BoxX - MediaX1, MediaY2 - BoxY);
                gfx.RotateTransform(-90);
                break;
            case 180:
                gfx.TranslateTransform((BoxX + BoxWidth) - MediaX1, MediaY2 - BoxY);
                gfx.RotateTransform(180);
                break;
            case 270:
                gfx.TranslateTransform((BoxX + BoxWidth) - MediaX1, MediaY2 - (BoxY + BoxHeight));
                gfx.RotateTransform(90);
                break;
            default:
                if (Math.Abs(BoxX - MediaX1) > 0.001 || Math.Abs(MediaY2 - (BoxY + BoxHeight)) > 0.001)
                    gfx.TranslateTransform(BoxX - MediaX1, MediaY2 - (BoxY + BoxHeight));
                break;
        }
    }

    /// <summary>
    /// Applies a transform to an annotation appearance stream XForm of size (pdfRect.Width, pdfRect.Height)
    /// so that drawing in local visual coordinates [0..localVisW, 0..localVisH] displays upright on rotated pages.
    /// </summary>
    public (double LocalVisualWidth, double LocalVisualHeight) ApplyLocalAppearanceTransform(XGraphics formGfx, double pdfRectWidth, double pdfRectHeight)
    {
        switch (RotationDegrees)
        {
            case 90:
                formGfx.TranslateTransform(0, pdfRectHeight);
                formGfx.RotateTransform(-90);
                return (pdfRectHeight, pdfRectWidth);
            case 180:
                formGfx.TranslateTransform(pdfRectWidth, pdfRectHeight);
                formGfx.RotateTransform(180);
                return (pdfRectWidth, pdfRectHeight);
            case 270:
                formGfx.TranslateTransform(pdfRectWidth, 0);
                formGfx.RotateTransform(90);
                return (pdfRectHeight, pdfRectWidth);
            default:
                return (pdfRectWidth, pdfRectHeight);
        }
    }
}
