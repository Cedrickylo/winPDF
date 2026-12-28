using PdfSharp.Drawing;
using PdfSharp.Drawing.Layout;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.AcroForms;
using PdfSharp.Pdf.Advanced;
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
        CancellationToken ct = default,
        string? password = null,
        Action? beforeReplaceDestination = null)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var fullSrc = Path.GetFullPath(sourceFilePath);
            var fullDst = Path.GetFullPath(destinationFilePath);
            var dstDir = Path.GetDirectoryName(fullDst);
            if (!string.IsNullOrEmpty(dstDir))
                Directory.CreateDirectory(dstDir);

            var hasEdits = flatten || annotations.Count > 0 || formFields.Count > 0 || comments.Count > 0;
            if (!hasEdits)
            {
                if (!string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase))
                {
                    var copyTemp = CreateTempPathForDestination(fullDst);
                    try
                    {
                        File.Copy(fullSrc, copyTemp, overwrite: true);
                        beforeReplaceDestination?.Invoke();
                        File.Move(copyTemp, fullDst, overwrite: true);
                    }
                    catch
                    {
                        try { if (File.Exists(copyTemp)) File.Delete(copyTemp); } catch { }
                        throw;
                    }
                }
                return;
            }

            var tempOut = CreateTempPathForDestination(fullDst);

            try
            {
                using (var doc = OpenForModify(fullSrc, password))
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
                            else if (item.Kind == AnnotationToolKind.Link && !flatten)
                            {
                                if (!string.IsNullOrWhiteSpace(item.LinkDisplayText))
                                    DrawLinkDisplayText(gfx, pageW, pageH, item);
                                AddLinkAnnotation(page, pageW, pageH, item);
                            }
                            else if (item.Kind == AnnotationToolKind.FileAttachment && !flatten)
                            {
                                if (!string.IsNullOrWhiteSpace(item.AttachmentFilePath) && File.Exists(item.AttachmentFilePath))
                                {
                                    PdfDocumentEditService.EmbedFileAttachmentIntoDoc(doc, page, item.AttachmentFilePath, item.Bounds);
                                }
                            }
                            else if (!flatten && item.Kind is AnnotationToolKind.Highlight or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough)
                            {
                                AddTextMarkupAnnotation(doc, page, pageW, pageH, item);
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

                beforeReplaceDestination?.Invoke();
                File.Move(tempOut, fullDst, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                throw;
            }
        }, ct);
    }

    private static string CreateTempPathForDestination(string destinationFilePath)
    {
        var dir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            return Path.Combine(dir, $".winpdf_annot_{Guid.NewGuid():N}.tmp");
        return Path.Combine(Path.GetTempPath(), $".winpdf_annot_{Guid.NewGuid():N}.tmp");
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

    private static void AddTextMarkupAnnotation(PdfDocument doc, PdfPage page, double pageW, double pageH, AnnotationItem item)
    {
        var rects = item.TextRects.Count > 0 ? item.TextRects : [item.Bounds];
        if (rects.Count == 0) return;

        var subtype = item.Kind switch
        {
            AnnotationToolKind.Underline => "/Underline",
            AnnotationToolKind.Strikethrough => "/StrikeOut",
            _ => "/Highlight"
        };

        var minX = double.MaxValue;
        var minY = double.MaxValue;
        var maxX = double.MinValue;
        var maxY = double.MinValue;

        var quadPoints = new PdfArray(doc);
        foreach (var nr in rects)
        {
            var x1 = nr.X * pageW;
            var x2 = (nr.X + nr.Width) * pageW;
            var yTop = pageH - (nr.Y * pageH);
            var yBot = Math.Max(0, pageH - ((nr.Y + nr.Height) * pageH));

            if (x1 < minX) minX = x1;
            if (x2 > maxX) maxX = x2;
            if (yBot < minY) minY = yBot;
            if (yTop > maxY) maxY = yTop;

            // PDF QuadPoints order: top-left, top-right, bottom-left, bottom-right
            quadPoints.Elements.Add(new PdfReal(x1));
            quadPoints.Elements.Add(new PdfReal(yTop));
            quadPoints.Elements.Add(new PdfReal(x2));
            quadPoints.Elements.Add(new PdfReal(yTop));
            quadPoints.Elements.Add(new PdfReal(x1));
            quadPoints.Elements.Add(new PdfReal(yBot));
            quadPoints.Elements.Add(new PdfReal(x2));
            quadPoints.Elements.Add(new PdfReal(yBot));
        }

        var r = ((item.ColorArgb >> 16) & 0xFF) / 255.0;
        var g = ((item.ColorArgb >> 8) & 0xFF) / 255.0;
        var b = (item.ColorArgb & 0xFF) / 255.0;
        var colorArr = new PdfArray(doc);
        colorArr.Elements.Add(new PdfReal(r));
        colorArr.Elements.Add(new PdfReal(g));
        colorArr.Elements.Add(new PdfReal(b));

        var annot = new PdfDictionary(doc);
        annot.Elements["/Type"] = new PdfName("/Annot");
        annot.Elements["/Subtype"] = new PdfName(subtype);
        annot.Elements["/Rect"] = new PdfRectangle(new XPoint(minX, minY), new XPoint(maxX, maxY));
        annot.Elements["/QuadPoints"] = quadPoints;
        annot.Elements["/C"] = colorArr;
        annot.Elements["/CA"] = new PdfReal(item.Kind == AnnotationToolKind.Highlight ? Math.Clamp(item.Opacity * 0.55, 0.25, 0.85) : Math.Clamp(item.Opacity, 0.4, 1.0));
        annot.Elements["/F"] = new PdfInteger(4); // Print flag
        if (!string.IsNullOrWhiteSpace(item.Author))
            annot.Elements["/T"] = new PdfString(item.Author);
        if (!string.IsNullOrWhiteSpace(item.Text))
            annot.Elements["/Contents"] = new PdfString(item.Text);

        doc.Internals.AddObject(annot);

        var annotsArray = page.Elements.GetArray("/Annots");
        if (annotsArray is null)
        {
            annotsArray = new PdfArray(doc);
            page.Elements["/Annots"] = annotsArray;
        }
        annotsArray.Elements.Add(annot.Reference!);
    }

    private static void AddLinkAnnotation(PdfPage page, double pageW, double pageH, AnnotationItem item)
    {
        var x1 = item.Bounds.X * pageW;
        var yTop = pageH - (item.Bounds.Y * pageH);
        var w = Math.Max(12.0, item.Bounds.Width * pageW);
        var h = Math.Max(12.0, item.Bounds.Height * pageH);
        var yBottom = Math.Max(0, yTop - h);
        var pdfRect = new PdfRectangle(new XPoint(x1, yBottom), new XPoint(x1 + w, yTop));

        if (!string.IsNullOrWhiteSpace(item.LinkUrl))
        {
            page.AddWebLink(pdfRect, item.LinkUrl.Trim());
        }
        else if (item.LinkPageIndex is int targetPage && targetPage >= 0)
        {
            page.AddDocumentLink(pdfRect, targetPage + 1);
        }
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
                var highlightColor = ToXColor(item.ColorArgb, Math.Clamp(item.Opacity * 0.36, 0.14, 0.55));
                var brush = new XSolidBrush(highlightColor);
                var lines = item.TextRects.Count > 0 ? item.TextRects : [item.Bounds];
                foreach (var nr in lines)
                {
                    var lr = new XRect(nr.X * pageW, nr.Y * pageH, Math.Max(2, nr.Width * pageW), Math.Max(2, nr.Height * pageH));
                    gfx.DrawRectangle(brush, lr);
                }
                break;
            }

            case AnnotationToolKind.AreaHighlight:
            {
                var fillColor = ToXColor(item.ColorArgb, Math.Clamp(item.Opacity * 0.30, 0.12, 0.55));
                var borderColor = ToXColor(item.ColorArgb, Math.Clamp(item.Opacity * 0.85, 0.4, 1.0));
                gfx.DrawRectangle(new XPen(borderColor, 1.0), new XSolidBrush(fillColor), rect);
                break;
            }

            case AnnotationToolKind.Underline:
            {
                var pen = new XPen(color, Math.Max(1.0, item.StrokeWidth * 0.55)) { LineCap = XLineCap.Round };
                var lines = item.TextRects.Count > 0 ? item.TextRects : [item.Bounds];
                foreach (var nr in lines)
                {
                    var lx1 = nr.X * pageW;
                    var lx2 = (nr.X + nr.Width) * pageW;
                    var ly = (nr.Y + nr.Height) * pageH;
                    gfx.DrawLine(pen, lx1, ly, lx2, ly);
                }
                break;
            }

            case AnnotationToolKind.Strikethrough:
            {
                var pen = new XPen(color, Math.Max(1.0, item.StrokeWidth * 0.55)) { LineCap = XLineCap.Round };
                var lines = item.TextRects.Count > 0 ? item.TextRects : [item.Bounds];
                foreach (var nr in lines)
                {
                    var lx1 = nr.X * pageW;
                    var lx2 = (nr.X + nr.Width) * pageW;
                    var ly = (nr.Y + nr.Height * 0.52) * pageH;
                    gfx.DrawLine(pen, lx1, ly, lx2, ly);
                }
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
                var drawRect = new XRect(rect.X, rect.Y, Math.Max(96, rect.Width), Math.Max(28, rect.Height));
                var bgFill = XColor.FromArgb((int)Math.Clamp(item.Opacity * 230, 60, 240), 255, 253, 240);
                gfx.DrawRoundedRectangle(new XPen(color, 1.0), new XSolidBrush(bgFill), drawRect, new XSize(3, 3));
                var font = new XFont("Arial", Math.Clamp(item.FontSize, 8, 48), XFontStyleEx.Regular);
                var tf = new XTextFormatter(gfx);
                tf.DrawString(item.Text, font, new XSolidBrush(color),
                    new XRect(drawRect.X + 5, drawRect.Y + 4, Math.Max(20, drawRect.Width - 10), Math.Max(16, drawRect.Height - 8)));
                break;
            }

            case AnnotationToolKind.AddText:
            {
                if (string.IsNullOrWhiteSpace(item.Text)) break;
                var font = new XFont("Arial", Math.Clamp(item.FontSize, 8, 64), XFontStyleEx.Regular);
                var tf = new XTextFormatter(gfx);
                var drawRect = new XRect(rect.X, rect.Y, Math.Max(90, rect.Width), Math.Max(24, rect.Height));
                tf.DrawString(item.Text, font, new XSolidBrush(color), drawRect);
                break;
            }

            case AnnotationToolKind.Image:
            {
                if (string.IsNullOrWhiteSpace(item.ImagePath) || !File.Exists(item.ImagePath)) break;
                using var img = XImage.FromFile(item.ImagePath);
                gfx.DrawImage(img, rect);
                break;
            }

            case AnnotationToolKind.Stamp:
            {
                var stampText = string.IsNullOrWhiteSpace(item.Text) ? "APPROVED" : item.Text.Trim().ToUpperInvariant();
                var pen = new XPen(color, 2.0);
                var fill = ToXColor(item.ColorArgb, Math.Clamp(item.Opacity * 0.12, 0.05, 0.22));
                gfx.DrawRoundedRectangle(pen, new XSolidBrush(fill), rect, new XSize(4, 4));
                var fontSize = Math.Clamp(rect.Height * 0.42, 9, 22);
                var font = new XFont("Arial", fontSize, XFontStyleEx.Bold);
                gfx.DrawString(stampText, font, new XSolidBrush(color), rect, XStringFormats.Center);
                break;
            }

            case AnnotationToolKind.FormMark:
            {
                DrawFormMarkVector(gfx, rect, item.FormMarkSymbol ?? "check", color, Math.Max(1.4, item.StrokeWidth * 0.75));
                break;
            }

            case AnnotationToolKind.Redact:
            {
                // Always burn 100% opaque black rectangle to permanently redact underlying visual content
                gfx.DrawRectangle(XBrushes.Black, rect);
                break;
            }

            case AnnotationToolKind.Link:
            {
                if (!string.IsNullOrWhiteSpace(item.LinkDisplayText))
                {
                    DrawLinkDisplayText(gfx, pageW, pageH, item);
                }
                break;
            }

            case AnnotationToolKind.StickyNote:
            {
                DrawFlattenedNoteBadge(gfx, pageW, pageH, item.Bounds, item.Author, item.Text, item.ColorArgb);
                break;
            }

            case AnnotationToolKind.FileAttachment:
            {
                var label = string.IsNullOrWhiteSpace(item.Text) ? "Attachment" : item.Text;
                var badgeRect = new XRect(rect.X, rect.Y, Math.Max(90, Math.Min(180, label.Length * 5.8 + 22)), 20);
                gfx.DrawRoundedRectangle(
                    new XPen(XColor.FromArgb(255, 0, 102, 204), 0.9),
                    new XSolidBrush(XColor.FromArgb(235, 236, 245, 255)),
                    badgeRect,
                    new XSize(4, 4));
                var font = new XFont("Arial", 8.5, XFontStyleEx.Regular);
                gfx.DrawString(label, font, new XSolidBrush(XColor.FromArgb(255, 18, 42, 74)),
                    new XRect(badgeRect.X + 6, badgeRect.Y + 3, badgeRect.Width - 10, badgeRect.Height - 4), XStringFormats.TopLeft);
                break;
            }
        }
    }

    private static void DrawLinkDisplayText(XGraphics gfx, double pageW, double pageH, AnnotationItem item)
    {
        if (string.IsNullOrWhiteSpace(item.LinkDisplayText)) return;
        var rect = new XRect(
            item.Bounds.X * pageW,
            item.Bounds.Y * pageH,
            Math.Max(90, item.Bounds.Width * pageW),
            Math.Max(20, item.Bounds.Height * pageH));
        var font = new XFont("Arial", Math.Clamp(item.FontSize, 8, 48), XFontStyleEx.Underline);
        var color = ToXColor(item.ColorArgb == 0xFFFFD400 ? 0xFF0066CC : item.ColorArgb, item.Opacity);
        var tf = new XTextFormatter(gfx);
        tf.DrawString(item.LinkDisplayText, font, new XSolidBrush(color), rect);
    }

    private static void DrawFormMarkVector(XGraphics gfx, XRect r, string symbol, XColor color, double strokeW)
    {
        var pen = new XPen(color, strokeW) { LineCap = XLineCap.Round, LineJoin = XLineJoin.Round };
        var brush = new XSolidBrush(color);
        switch (symbol)
        {
            case "cross":
                gfx.DrawLine(pen, r.Left + r.Width * 0.18, r.Top + r.Height * 0.18, r.Right - r.Width * 0.18, r.Bottom - r.Height * 0.18);
                gfx.DrawLine(pen, r.Right - r.Width * 0.18, r.Top + r.Height * 0.18, r.Left + r.Width * 0.18, r.Bottom - r.Height * 0.18);
                break;
            case "dot":
                var pad = Math.Min(r.Width, r.Height) * 0.22;
                gfx.DrawEllipse(brush, new XRect(r.X + pad, r.Y + pad, Math.Max(4, r.Width - pad * 2), Math.Max(4, r.Height - pad * 2)));
                break;
            case "line":
                gfx.DrawLine(pen, r.Left + r.Width * 0.1, r.Top + r.Height * 0.5, r.Right - r.Width * 0.1, r.Top + r.Height * 0.5);
                break;
            case "box":
                gfx.DrawRectangle(pen, new XRect(r.X + r.Width * 0.15, r.Y + r.Height * 0.15, r.Width * 0.7, r.Height * 0.7));
                break;
            case "filledbox":
                gfx.DrawRectangle(brush, new XRect(r.X + r.Width * 0.15, r.Y + r.Height * 0.15, r.Width * 0.7, r.Height * 0.7));
                break;
            default: // "check"
                gfx.DrawLine(pen, r.Left + r.Width * 0.16, r.Top + r.Height * 0.54, r.Left + r.Width * 0.42, r.Bottom - r.Height * 0.2);
                gfx.DrawLine(pen, r.Left + r.Width * 0.42, r.Bottom - r.Height * 0.2, r.Right - r.Width * 0.14, r.Top + r.Height * 0.2);
                break;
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

    internal static PdfDocument OpenForModify(string filePath, string? password)
    {
        try
        {
            return string.IsNullOrEmpty(password)
                ? PdfReader.Open(filePath, PdfDocumentOpenMode.Modify)
                : PdfReader.Open(filePath, password, PdfDocumentOpenMode.Modify);
        }
        catch (Exception ex) when (ex is PdfReaderException or InvalidOperationException)
        {
            // Fallback when PDF has owner-only modify restriction or strict stream layout: import pages into a fresh editable doc
            using var imported = string.IsNullOrEmpty(password)
                ? PdfReader.Open(filePath, PdfDocumentOpenMode.Import)
                : PdfReader.Open(filePath, password, PdfDocumentOpenMode.Import);
            var copy = new PdfDocument();
            copy.Info.Title = imported.Info.Title;
            copy.Info.Author = imported.Info.Author;
            for (var i = 0; i < imported.PageCount; i++)
                copy.AddPage(imported.Pages[i]);
            return copy;
        }
    }
}
