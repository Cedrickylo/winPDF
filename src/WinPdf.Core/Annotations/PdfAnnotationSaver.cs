using PdfSharp.Drawing;
using PdfSharp.Drawing.Layout;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.AcroForms;
using PdfSharp.Pdf.Annotations;
using PdfSharp.Pdf.IO;
using WinPdf.Core.Services;

namespace WinPdf.Core.Annotations;

/// <summary>
/// Persists interactive annotations (highlights, underline, strikethrough, ink, shapes, text boxes,
/// sticky notes, signatures) and AcroForm field edits into PDF files, with full support for flattening.
/// </summary>
public static class PdfAnnotationSaver
{
    static PdfAnnotationSaver()
    {
        GlobalFontSettings.UseWindowsFontsUnderWindows = true;
    }

    public static Task SaveAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyList<AnnotationItem> annotations,
        IReadOnlyList<PdfInteractiveFormField> formFields,
        IReadOnlyList<PdfCommentDraft> comments,
        bool flatten,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var hasEdits = flatten || annotations.Count > 0 || formFields.Count > 0 || comments.Count > 0;
            if (!hasEdits)
            {
                if (!string.Equals(Path.GetFullPath(sourceFilePath), Path.GetFullPath(destinationFilePath), StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(sourceFilePath, destinationFilePath, overwrite: true);
                }
                return;
            }

            var tempOut = Path.Combine(
                Path.GetDirectoryName(destinationFilePath) ?? Path.GetTempPath(),
                $".winpdf_annot_{Guid.NewGuid():N}.tmp");

            try
            {
                using (var doc = PdfReader.Open(sourceFilePath, PdfDocumentOpenMode.Modify))
                {
                    // 1. Update AcroForm fields (or flatten their text/checkmarks directly into page content)
                    if (formFields.Count > 0)
                    {
                        if (flatten)
                        {
                            FlattenFormFields(doc, formFields);
                        }
                        else
                        {
                            ApplyFormFieldValues(doc, formFields);
                        }
                    }

                    // 2. Render / persist all M2 annotations per page
                    var byPage = annotations.GroupBy(a => a.PageIndex);
                    foreach (var group in byPage)
                    {
                        ct.ThrowIfCancellationRequested();
                        if ((uint)group.Key >= (uint)doc.PageCount) continue;

                        var page = doc.Pages[group.Key];
                        var pageW = page.Width.Point;
                        var pageH = page.Height.Point;

                        using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);

                        foreach (var item in group)
                        {
                            if (item.Kind == AnnotationToolKind.StickyNote && !flatten)
                            {
                                AddStickyNoteAnnotation(page, pageW, pageH, item.Bounds, item.Author, item.Text, item.ColorArgb);
                            }
                            else
                            {
                                DrawAnnotationVector(gfx, pageW, pageH, item);
                            }
                        }
                    }

                    // 3. Persist standalone comment drafts
                    foreach (var comment in comments)
                    {
                        if ((uint)comment.PageIndex >= (uint)doc.PageCount) continue;
                        var page = doc.Pages[comment.PageIndex];
                        var pageW = page.Width.Point;
                        var pageH = page.Height.Point;

                        if (flatten)
                        {
                            using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
                            DrawFlattenedNoteBadge(gfx, pageW, pageH, comment.Rect, comment.Author, comment.Contents, 0xFFFFD400);
                        }
                        else
                        {
                            AddStickyNoteAnnotation(page, pageW, pageH, comment.Rect, comment.Author, comment.Contents, 0xFFFFD400);
                        }
                    }

                    // 4. When flattening, strip interactive /Annots and /AcroForm so output is permanently read-only
                    if (flatten)
                    {
                        foreach (var page in doc.Pages)
                        {
                            if (page.Elements.ContainsKey("/Annots"))
                                page.Elements.Remove("/Annots");
                        }

                        if (doc.Internals.Catalog.Elements.ContainsKey("/AcroForm"))
                            doc.Internals.Catalog.Elements.Remove("/AcroForm");
                    }

                    doc.Save(tempOut);
                }

                File.Move(tempOut, destinationFilePath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                throw;
            }
        }, ct);
    }

    private static void ApplyFormFieldValues(PdfDocument doc, IReadOnlyList<PdfInteractiveFormField> formFields)
    {
        if (doc.AcroForm is not { } form) return;
        if (!form.Elements.ContainsKey("/NeedAppearances"))
            form.Elements.Add("/NeedAppearances", new PdfBoolean(true));
        else
            form.Elements["/NeedAppearances"] = new PdfBoolean(true);

        foreach (var edited in formFields)
        {
            var field = form.Fields[edited.Name];
            if (field is null) continue;

            if (field is PdfCheckBoxField cb && edited.Kind == PdfFormFieldKind.CheckBox)
                cb.Checked = edited.BoolValue;
            else if (field is PdfComboBoxField combo && edited.Kind == PdfFormFieldKind.Choice)
                combo.Value = new PdfString(edited.TextValue ?? string.Empty);
            else if (field is PdfTextField tf && edited.Kind == PdfFormFieldKind.Text)
                tf.Value = new PdfString(edited.TextValue ?? string.Empty);
        }
    }

    private static void FlattenFormFields(PdfDocument doc, IReadOnlyList<PdfInteractiveFormField> formFields)
    {
        var font = new XFont("Arial", 10, XFontStyleEx.Regular);
        foreach (var group in formFields.GroupBy(f => f.PageIndex))
        {
            if ((uint)group.Key >= (uint)doc.PageCount) continue;
            var page = doc.Pages[group.Key];
            var pageW = page.Width.Point;
            var pageH = page.Height.Point;

            using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
            foreach (var field in group)
            {
                var rect = new XRect(
                    field.Rect.X * pageW,
                    field.Rect.Y * pageH,
                    Math.Max(10, field.Rect.Width * pageW),
                    Math.Max(10, field.Rect.Height * pageH));

                if (field.Kind == PdfFormFieldKind.CheckBox)
                {
                    if (field.BoolValue)
                    {
                        var pen = new XPen(XColors.Black, 1.4) { LineCap = XLineCap.Round, LineJoin = XLineJoin.Round };
                        gfx.DrawLine(pen, rect.Left + rect.Width * 0.2, rect.Top + rect.Height * 0.55,
                            rect.Left + rect.Width * 0.42, rect.Bottom - rect.Height * 0.22);
                        gfx.DrawLine(pen, rect.Left + rect.Width * 0.42, rect.Bottom - rect.Height * 0.22,
                            rect.Right - rect.Width * 0.18, rect.Top + rect.Height * 0.22);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(field.TextValue))
                {
                    var tf = new XTextFormatter(gfx);
                    tf.DrawString(field.TextValue, font, XBrushes.Black, new XRect(rect.X + 2, rect.Y + 1, rect.Width - 4, rect.Height - 2));
                }
            }
        }
    }

    private static void AddStickyNoteAnnotation(
        PdfPage page,
        double pageW,
        double pageH,
        Models.PdfNormalizedRect normRect,
        string author,
        string contents,
        uint colorArgb)
    {
        var x1 = normRect.X * pageW;
        var yTop = pageH - (normRect.Y * pageH);
        var w = Math.Max(20.0, normRect.Width * pageW);
        var h = Math.Max(20.0, normRect.Height * pageH);
        var yBottom = Math.Max(0, yTop - h);

        var note = new PdfTextAnnotation
        {
            Title = string.IsNullOrWhiteSpace(author) ? Environment.UserName : author,
            Contents = contents,
            Icon = PdfTextAnnotationIcon.Comment,
            Color = ToXColor(colorArgb, 1.0),
            Rectangle = new PdfRectangle(new XPoint(x1, yBottom), new XPoint(x1 + w, yTop))
        };
        page.Annotations.Add(note);
    }

    private static void DrawFlattenedNoteBadge(
        XGraphics gfx,
        double pageW,
        double pageH,
        Models.PdfNormalizedRect normRect,
        string author,
        string contents,
        uint colorArgb)
    {
        var x = normRect.X * pageW;
        var y = normRect.Y * pageH;
        var boxW = Math.Min(180.0, Math.Max(110.0, pageW - x - 16));
        var boxH = 44.0;
        var rect = new XRect(x, y, boxW, boxH);

        gfx.DrawRoundedRectangle(
            new XPen(XColor.FromArgb(255, 168, 128, 0), 0.8),
            new XSolidBrush(ToXColor(colorArgb, 0.92)),
            rect,
            new XSize(4, 4));

        var font = new XFont("Arial", 8.5, XFontStyleEx.Regular);
        var tf = new XTextFormatter(gfx);
        var label = string.IsNullOrWhiteSpace(author) ? contents : $"{author}: {contents}";
        tf.DrawString(label, font, XBrushes.Black, new XRect(x + 5, y + 4, boxW - 10, boxH - 8));
    }

    private static void DrawAnnotationVector(XGraphics gfx, double pageW, double pageH, AnnotationItem item)
    {
        var color = ToXColor(item.ColorArgb, item.Opacity);
        var rect = new XRect(
            item.Bounds.X * pageW,
            item.Bounds.Y * pageH,
            Math.Max(2, item.Bounds.Width * pageW),
            Math.Max(2, item.Bounds.Height * pageH));

        switch (item.Kind)
        {
            case AnnotationToolKind.Highlight:
            {
                var highlightColor = ToXColor(item.ColorArgb, Math.Clamp(item.Opacity * 0.42, 0.15, 0.65));
                gfx.DrawRectangle(new XSolidBrush(highlightColor), rect);
                break;
            }

            case AnnotationToolKind.Underline:
            {
                var pen = new XPen(color, Math.Max(1.2, item.StrokeWidth * 0.7)) { LineCap = XLineCap.Round };
                var y = rect.Bottom;
                gfx.DrawLine(pen, rect.Left, y, rect.Right, y);
                break;
            }

            case AnnotationToolKind.Strikethrough:
            {
                var pen = new XPen(color, Math.Max(1.2, item.StrokeWidth * 0.7)) { LineCap = XLineCap.Round };
                var y = rect.Top + rect.Height * 0.5;
                gfx.DrawLine(pen, rect.Left, y, rect.Right, y);
                break;
            }

            case AnnotationToolKind.Rectangle:
            {
                var pen = new XPen(color, Math.Max(1.0, item.StrokeWidth));
                gfx.DrawRectangle(pen, rect);
                break;
            }

            case AnnotationToolKind.Ellipse:
            {
                var pen = new XPen(color, Math.Max(1.0, item.StrokeWidth));
                gfx.DrawEllipse(pen, rect);
                break;
            }

            case AnnotationToolKind.Line:
            case AnnotationToolKind.Arrow:
            {
                if (item.Strokes.Count == 0 || item.Strokes[0].Count < 2) break;
                var p0 = item.Strokes[0][0];
                var p1 = item.Strokes[0][^1];
                var x1 = p0.X * pageW;
                var y1 = p0.Y * pageH;
                var x2 = p1.X * pageW;
                var y2 = p1.Y * pageH;

                var pen = new XPen(color, Math.Max(1.0, item.StrokeWidth)) { LineCap = XLineCap.Round };
                gfx.DrawLine(pen, x1, y1, x2, y2);

                if (item.Kind == AnnotationToolKind.Arrow)
                {
                    var angle = Math.Atan2(y2 - y1, x2 - x1);
                    var headLen = Math.Max(9.0, item.StrokeWidth * 3.8);
                    const double spread = Math.PI / 6.0;
                    var hx1 = x2 - headLen * Math.Cos(angle - spread);
                    var hy1 = y2 - headLen * Math.Sin(angle - spread);
                    var hx2 = x2 - headLen * Math.Cos(angle + spread);
                    var hy2 = y2 - headLen * Math.Sin(angle + spread);
                    gfx.DrawLine(pen, x2, y2, hx1, hy1);
                    gfx.DrawLine(pen, x2, y2, hx2, hy2);
                }
                break;
            }

            case AnnotationToolKind.Ink:
            case AnnotationToolKind.Signature:
            {
                var pen = new XPen(color, Math.Max(1.0, item.StrokeWidth))
                {
                    LineCap = XLineCap.Round,
                    LineJoin = XLineJoin.Round
                };

                foreach (var stroke in item.Strokes)
                {
                    if (stroke.Count < 2) continue;
                    var pts = new XPoint[stroke.Count];
                    for (var i = 0; i < stroke.Count; i++)
                    {
                        pts[i] = new XPoint(stroke[i].X * pageW, stroke[i].Y * pageH);
                    }
                    gfx.DrawLines(pen, pts);
                }
                break;
            }

            case AnnotationToolKind.TextBox:
            {
                if (string.IsNullOrWhiteSpace(item.Text)) break;
                var font = new XFont("Arial", Math.Clamp(item.FontSize, 8, 48), XFontStyleEx.Regular);
                var tf = new XTextFormatter(gfx);
                var drawRect = new XRect(rect.X, rect.Y, Math.Max(80, rect.Width), Math.Max(24, rect.Height));
                tf.DrawString(item.Text, font, new XSolidBrush(color), drawRect);
                break;
            }

            case AnnotationToolKind.StickyNote:
            {
                DrawFlattenedNoteBadge(gfx, pageW, pageH, item.Bounds, item.Author, item.Text, item.ColorArgb);
                break;
            }
        }
    }

    private static XColor ToXColor(uint argb, double opacity)
    {
        var baseAlpha = (argb >> 24) & 0xFF;
        if (baseAlpha == 0) baseAlpha = 255;
        var a = (int)Math.Clamp(baseAlpha * opacity, 0, 255);
        var r = (int)((argb >> 16) & 0xFF);
        var g = (int)((argb >> 8) & 0xFF);
        var b = (int)(argb & 0xFF);
        return XColor.FromArgb(a, r, g, b);
    }
}
