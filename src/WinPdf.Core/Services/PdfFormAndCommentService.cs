using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.AcroForms;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.Annotations;
using PdfSharp.Pdf.IO;
using WinPdf.Core.Models;

namespace WinPdf.Core.Services;

public enum PdfFormFieldKind
{
    Text = 0,
    CheckBox = 1,
    Choice = 2
}

public sealed class PdfInteractiveFormField
{
    public required string Name { get; init; }
    public required int PageIndex { get; init; }
    public required PdfFormFieldKind Kind { get; init; }
    public required PdfNormalizedRect Rect { get; init; }
    public bool IsMultiline { get; init; }
    public IReadOnlyList<string> Options { get; init; } = [];
    public string TextValue { get; set; } = string.Empty;
    public bool BoolValue { get; set; }
}

public sealed record PdfCommentDraft(
    string Id,
    int PageIndex,
    PdfNormalizedRect Rect,
    string Author,
    string Contents,
    DateTimeOffset CreatedUtc);

/// <summary>
/// Reads interactive AcroForm fields from PDFs and persists edited form values & new sticky-note comments
/// back into a saved PDF file using PdfSharp 6.2.4.
/// </summary>
public static class PdfFormAndCommentService
{
    public static Task<IReadOnlyList<PdfInteractiveFormField>> LoadFormFieldsAsync(
        string filePath,
        string? password = null,
        CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<PdfInteractiveFormField>>(() =>
        {
            var fields = new List<PdfInteractiveFormField>();
            if (!File.Exists(filePath)) return fields;

            try
            {
                using var doc = string.IsNullOrEmpty(password)
                    ? PdfReader.Open(filePath, PdfDocumentOpenMode.Import)
                    : PdfReader.Open(filePath, password, PdfDocumentOpenMode.Import);
                var form = doc.AcroForm;
                if (form is null || form.Fields.Count == 0) return fields;

                // Map PdfPage object reference -> 0-based page index
                var pageIndexMap = new Dictionary<PdfObject, int>();
                for (var p = 0; p < doc.PageCount; p++)
                {
                    pageIndexMap[doc.Pages[p]] = p;
                }

                foreach (var fieldName in form.Fields.Names)
                {
                    ct.ThrowIfCancellationRequested();
                    var field = form.Fields[fieldName];
                    if (field is null) continue;

                    var pageIdx = ResolveFieldPageIndex(doc, field, pageIndexMap);
                    if (pageIdx < 0 || pageIdx >= doc.PageCount) continue;

                    var rect = field.Elements.GetRectangle("/Rect");
                    if (rect is null || rect.IsZero) continue;

                    var page = doc.Pages[pageIdx];
                    var pageW = Math.Max(1.0, page.Width.Point);
                    var pageH = Math.Max(1.0, page.Height.Point);

                    var nx = Math.Clamp(rect.X1 / pageW, 0, 1);
                    var ny = Math.Clamp((pageH - rect.Y2) / pageH, 0, 1);
                    var nw = Math.Clamp((rect.X2 - rect.X1) / pageW, 0, 1 - nx);
                    var nh = Math.Clamp((rect.Y2 - rect.Y1) / pageH, 0, 1 - ny);
                    if (nw < 0.005 || nh < 0.005) continue;

                    var normRect = new PdfNormalizedRect(nx, ny, nw, nh);

                    if (field is PdfCheckBoxField cb)
                    {
                        fields.Add(new PdfInteractiveFormField
                        {
                            Name = fieldName,
                            PageIndex = pageIdx,
                            Kind = PdfFormFieldKind.CheckBox,
                            Rect = normRect,
                            BoolValue = cb.Checked
                        });
                    }
                    else if (field is PdfComboBoxField combo)
                    {
                        var opts = ExtractChoiceOptions(combo);
                        fields.Add(new PdfInteractiveFormField
                        {
                            Name = fieldName,
                            PageIndex = pageIdx,
                            Kind = PdfFormFieldKind.Choice,
                            Rect = normRect,
                            Options = opts,
                            TextValue = combo.Value is PdfString s ? s.Value : (combo.SelectedIndex >= 0 && combo.SelectedIndex < opts.Count ? opts[combo.SelectedIndex] : string.Empty)
                        });
                    }
                    else if (field is PdfTextField textField)
                    {
                        fields.Add(new PdfInteractiveFormField
                        {
                            Name = fieldName,
                            PageIndex = pageIdx,
                            Kind = PdfFormFieldKind.Text,
                            Rect = normRect,
                            IsMultiline = textField.MultiLine,
                            TextValue = textField.Text ?? string.Empty
                        });
                    }
                }
            }
            catch
            {
                // Encrypted or non-AcroForm PDFs gracefully return empty interactive fields
            }

            return fields;
        }, ct);
    }

    public static Task SaveChangesAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyList<PdfInteractiveFormField> formFields,
        IReadOnlyList<PdfCommentDraft> newComments,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            // If no edits to apply, direct copy preserves original bytes cleanly
            if (formFields.Count == 0 && newComments.Count == 0)
            {
                if (!string.Equals(Path.GetFullPath(sourceFilePath), Path.GetFullPath(destinationFilePath), StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(sourceFilePath, destinationFilePath, overwrite: true);
                }
                return;
            }

            var tempOut = Path.Combine(
                Path.GetDirectoryName(destinationFilePath) ?? Path.GetTempPath(),
                $".winpdf_save_{Guid.NewGuid():N}.tmp");

            try
            {
                using (var doc = PdfReader.Open(sourceFilePath, PdfDocumentOpenMode.Modify))
                {
                    if (formFields.Count > 0 && doc.AcroForm is { } form)
                    {
                        if (!form.Elements.ContainsKey("/NeedAppearances"))
                            form.Elements.Add("/NeedAppearances", new PdfBoolean(true));
                        else
                            form.Elements["/NeedAppearances"] = new PdfBoolean(true);

                        foreach (var edited in formFields)
                        {
                            var field = form.Fields[edited.Name];
                            if (field is null) continue;

                            if (field is PdfCheckBoxField cb && edited.Kind == PdfFormFieldKind.CheckBox)
                            {
                                cb.Checked = edited.BoolValue;
                            }
                            else if (field is PdfComboBoxField combo && edited.Kind == PdfFormFieldKind.Choice)
                            {
                                combo.Value = new PdfString(edited.TextValue ?? string.Empty);
                            }
                            else if (field is PdfTextField tf && edited.Kind == PdfFormFieldKind.Text)
                            {
                                tf.Value = new PdfString(edited.TextValue ?? string.Empty);
                            }
                        }
                    }

                    foreach (var comment in newComments)
                    {
                        if ((uint)comment.PageIndex >= (uint)doc.PageCount) continue;
                        var page = doc.Pages[comment.PageIndex];
                        var pageW = page.Width.Point;
                        var pageH = page.Height.Point;

                        var x1 = comment.Rect.X * pageW;
                        var yTop = pageH - (comment.Rect.Y * pageH);
                        var w = Math.Max(20.0, comment.Rect.Width * pageW);
                        var h = Math.Max(20.0, comment.Rect.Height * pageH);
                        var yBottom = Math.Max(0, yTop - h);

                        var note = new PdfTextAnnotation
                        {
                            Title = string.IsNullOrWhiteSpace(comment.Author) ? Environment.UserName : comment.Author,
                            Contents = comment.Contents,
                            Icon = PdfTextAnnotationIcon.Comment,
                            Color = XColor.FromArgb(255, 255, 212, 0),
                            Rectangle = new PdfRectangle(new XPoint(x1, yBottom), new XPoint(x1 + w, yTop))
                        };
                        page.Annotations.Add(note);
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

    private static int ResolveFieldPageIndex(PdfDocument doc, PdfAcroField field, Dictionary<PdfObject, int> pageMap)
    {
        if (field.Elements["/P"] is PdfReference pRef && pRef.Value is PdfPage pageObj && pageMap.TryGetValue(pageObj, out var idx))
        {
            return idx;
        }

        // Fallback: scan page /Annots arrays for matching field reference
        for (var p = 0; p < doc.PageCount; p++)
        {
            var annots = doc.Pages[p].Elements.GetArray("/Annots");
            if (annots is null) continue;
            foreach (var item in annots.Elements)
            {
                if (item is PdfReference r && ReferenceEquals(r.Value, field))
                    return p;
                if (ReferenceEquals(item, field))
                    return p;
            }
        }

        return doc.PageCount == 1 ? 0 : -1;
    }

    private static IReadOnlyList<string> ExtractChoiceOptions(PdfComboBoxField combo)
    {
        var list = new List<string>();
        var opt = combo.Elements.GetArray("/Opt");
        if (opt is null) return list;
        foreach (var el in opt.Elements)
        {
            if (el is PdfString s) list.Add(s.Value);
            else if (el is PdfArray arr && arr.Elements.Count > 0 && arr.Elements[^1] is PdfString display)
                list.Add(display.Value);
        }
        return list;
    }
}
