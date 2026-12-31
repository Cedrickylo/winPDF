using System.Globalization;
using PdfSharp.Drawing;
using PdfSharp.Drawing.Layout;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.Annotations;
using PdfSharp.Pdf.IO;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;

namespace WinPdf.Core.Services;

public enum PdfFormFieldKind
{
    Text = 0,
    CheckBox = 1,
    Choice = 2,
    RadioButton = 3,
    ListBox = 4
}

public sealed class PdfInteractiveFormField
{
    public required string Name { get; init; }
    public string FieldName { get; init; } = string.Empty;
    public string OptionValue { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public required int PageIndex { get; init; }
    public required PdfFormFieldKind Kind { get; init; }
    public required PdfNormalizedRect Rect { get; init; }
    public bool IsMultiline { get; init; }
    public bool IsReadOnly { get; init; }
    public bool IsPassword { get; init; }
    public bool IsEditableChoice { get; init; }
    public int MaxLength { get; init; }
    public double? FontSizePoints { get; init; }
    public uint TextColorArgb { get; init; } = 0xFF141416;
    /// <summary>PDF /Q quadding: 0 = Left, 1 = Center, 2 = Right.</summary>
    public int Alignment { get; init; }
    public uint? BackgroundColorArgb { get; init; }
    public uint? BorderColorArgb { get; init; }
    /// <summary>Checkbox symbol mapped from /MK /CA: "check", "cross", "circle", "square", "diamond", "star".</summary>
    public string CheckSymbol { get; init; } = "check";
    public bool HasExistingAppearance { get; init; }
    public bool HasUserModified { get; set; }
    public IReadOnlyList<string> Options { get; init; } = [];
    public string InitialTextValue { get; init; } = string.Empty;
    public string TextValue { get; set; } = string.Empty;
    public bool BoolValue { get; set; }

    public string EffectiveFieldName => string.IsNullOrEmpty(FieldName) ? Name : FieldName;
    public string DisplayLabel => !string.IsNullOrWhiteSpace(Label)
        ? Label
        : (Kind == PdfFormFieldKind.RadioButton && !string.IsNullOrWhiteSpace(OptionValue)
            ? $"{EffectiveFieldName} ({OptionValue})"
            : EffectiveFieldName);
}

public sealed record PdfCommentDraft(
    string Id,
    int PageIndex,
    PdfNormalizedRect Rect,
    string Author,
    string Contents,
    DateTimeOffset CreatedUtc);

/// <summary>
/// Reads interactive AcroForm fields (Text, CheckBox, RadioButton, ComboBox, ListBox, including nested fields)
/// from PDFs and persists edited form values &amp; new sticky-note comments back into a saved PDF file.
/// </summary>
public static class PdfFormAndCommentService
{
    static PdfFormAndCommentService()
    {
        GlobalFontSettings.UseWindowsFontsUnderWindows = true;
    }

    private const int FlagReadOnly = 1 << 0;
    private const int FlagMultiline = 1 << 12;
    private const int FlagPassword = 1 << 13;
    private const int FlagRadio = 1 << 15;
    private const int FlagPushButton = 1 << 16;
    private const int FlagCombo = 1 << 17;
    private const int FlagEdit = 1 << 18;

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

                var acroForm = ResolveDict(doc.Internals.Catalog.Elements["/AcroForm"]);
                var rootFields = ResolveArray(acroForm?.Elements["/Fields"]);
                if (rootFields is null || rootFields.Elements.Count == 0)
                    return fields;

                // Map PdfPage object -> 0-based page index and widget object -> 0-based page index
                var pageIndexMap = new Dictionary<PdfObject, int>();
                var widgetPageMap = new Dictionary<PdfObject, int>();
                for (var p = 0; p < doc.PageCount; p++)
                {
                    var page = doc.Pages[p];
                    pageIndexMap[page] = p;
                    var annots = ResolveArray(page.Elements["/Annots"]);
                    if (annots is null) continue;
                    foreach (var el in annots.Elements)
                    {
                        var dict = ResolveDict(el);
                        if (dict is not null)
                            widgetPageMap.TryAdd(dict, p);
                    }
                }

                var rootDa = ReadPdfString(acroForm!.Elements["/DA"]);
                var rootQ = acroForm.Elements.ContainsKey("/Q") ? acroForm.Elements.GetInteger("/Q") : 0;

                var seenUniqueNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in rootFields.Elements)
                {
                    ct.ThrowIfCancellationRequested();
                    var dict = ResolveDict(item);
                    if (dict is not null)
                    {
                        CollectFieldsRecursive(
                            doc,
                            dict,
                            parentName: string.Empty,
                            inheritedFt: null,
                            inheritedFf: 0,
                            inheritedValue: null,
                            inheritedOpt: null,
                            inheritedTu: null,
                            inheritedDa: string.IsNullOrWhiteSpace(rootDa) ? null : rootDa,
                            inheritedQ: rootQ,
                            inheritedMaxLen: 0,
                            pageIndexMap,
                            widgetPageMap,
                            seenUniqueNames,
                            fields,
                            ct);
                    }
                }

                // Sort cleanly in reading order: page, top-to-bottom band, left-to-right
                fields.Sort((a, b) =>
                {
                    var cmp = a.PageIndex.CompareTo(b.PageIndex);
                    if (cmp != 0) return cmp;
                    var rowA = (int)Math.Round(a.Rect.Y * 45.0);
                    var rowB = (int)Math.Round(b.Rect.Y * 45.0);
                    cmp = rowA.CompareTo(rowB);
                    if (cmp != 0) return cmp;
                    return a.Rect.X.CompareTo(b.Rect.X);
                });
            }
            catch
            {
                // Encrypted or malformed AcroForm PDFs gracefully return empty interactive fields
            }

            return fields;
        }, ct);
    }

    public static Task SaveChangesAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyList<PdfInteractiveFormField> formFields,
        IReadOnlyList<PdfCommentDraft> newComments,
        CancellationToken ct = default,
        string? password = null)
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
                using (var doc = PdfAnnotationSaver.OpenForModify(sourceFilePath, password))
                {
                    if (formFields.Count > 0)
                        ApplyFormFieldValues(doc, formFields);

                    foreach (var comment in newComments)
                    {
                        if ((uint)comment.PageIndex >= (uint)doc.PageCount) continue;
                        var page = doc.Pages[comment.PageIndex];
                        var transform = new PdfPageCoordinateTransform(page);
                        var pdfRect = transform.VisualNormalizedRectToPdfRectangle(comment.Rect, minVisualWidthPt: 20.0, minVisualHeightPt: 20.0);

                        var note = new PdfTextAnnotation
                        {
                            Title = string.IsNullOrWhiteSpace(comment.Author) ? Environment.UserName : comment.Author,
                            Contents = comment.Contents,
                            Icon = PdfTextAnnotationIcon.Comment,
                            Color = XColor.FromArgb(255, 255, 212, 0),
                            Rectangle = pdfRect
                        };
                        page.Annotations.Add(note);
                    }

                    PdfMetadataHelper.SaveBranded(doc, tempOut);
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

    /// <summary>
    /// Writes edited AcroForm field values (Text, CheckBox, RadioButton, ComboBox, ListBox)
    /// into an open modifiable PdfDocument and generates explicit <c>/AP</c> normal appearance
    /// streams (<c>/N</c>) respecting page <c>/Rotate</c> and <c>/CropBox</c> so values render
    /// reliably even in viewers that ignore <c>/NeedAppearances</c>.
    /// </summary>
    public static void ApplyFormFieldValues(PdfDocument doc, IReadOnlyList<PdfInteractiveFormField> formFields)
    {
        if (formFields.Count == 0) return;

        var acroForm = ResolveDict(doc.Internals.Catalog.Elements["/AcroForm"]);
        var rootFields = ResolveArray(acroForm?.Elements["/Fields"]);
        if (acroForm is null || rootFields is null) return;

        acroForm.Elements["/NeedAppearances"] = new PdfBoolean(true);

        // Map pages and widgets so generated /AP streams match each widget's page /Rotate and /CropBox
        var pageIndexMap = new Dictionary<PdfObject, int>();
        var widgetPageMap = new Dictionary<PdfObject, int>();
        for (var p = 0; p < doc.PageCount; p++)
        {
            var page = doc.Pages[p];
            pageIndexMap[page] = p;
            var annots = ResolveArray(page.Elements["/Annots"]);
            if (annots is null) continue;
            foreach (var el in annots.Elements)
            {
                var dict = ResolveDict(el);
                if (dict is not null)
                    widgetPageMap.TryAdd(dict, p);
            }
        }

        // Index all AcroForm field dictionaries by their full dot-separated field name
        var fieldMap = new Dictionary<string, PdfDictionary>(StringComparer.Ordinal);
        foreach (var el in rootFields.Elements)
        {
            var dict = ResolveDict(el);
            if (dict is not null)
                IndexFieldDictionariesRecursive(dict, string.Empty, fieldMap);
        }

        // 1. Handle RadioButton groups cleanly (multiple widgets share one EffectiveFieldName)
        foreach (var radioGroup in formFields.Where(f => f.Kind == PdfFormFieldKind.RadioButton).GroupBy(f => f.EffectiveFieldName))
        {
            if (!fieldMap.TryGetValue(radioGroup.Key, out var groupDict))
                continue;

            var selected = radioGroup.FirstOrDefault(r => r.BoolValue);
            var selectedOnState = selected is not null && !string.IsNullOrWhiteSpace(selected.OptionValue)
                ? selected.OptionValue
                : "Off";
            var selectedPdfName = new PdfName(selectedOnState.StartsWith('/') ? selectedOnState : "/" + selectedOnState);

            groupDict.Elements["/V"] = selectedPdfName;

            var fallbackPageIndex = radioGroup.First().PageIndex;
            var kids = ResolveArray(groupDict.Elements["/Kids"]);
            if (kids is not null && kids.Elements.Count > 0)
            {
                var optList = ExtractChoiceOptions(groupDict);
                for (var k = 0; k < kids.Elements.Count; k++)
                {
                    var kid = ResolveDict(kids.Elements[k]);
                    if (kid is null) continue;
                    var kidState = GetWidgetOnStateName(kid, k < optList.Count ? optList[k] : null, k);
                    var isThisSelected = selected is not null &&
                        string.Equals(kidState, selectedOnState, StringComparison.Ordinal);
                    kid.Elements["/AS"] = new PdfName(isThisSelected ? "/" + kidState : "/Off");
                    ApplyButtonAppearance(doc, kid, kidState, isRadio: true, "circle", 0xFF141416, fallbackPageIndex, pageIndexMap, widgetPageMap);
                }
            }
            else
            {
                groupDict.Elements["/AS"] = selectedPdfName;
                if (!string.Equals(selectedOnState, "Off", StringComparison.OrdinalIgnoreCase))
                    ApplyButtonAppearance(doc, groupDict, selectedOnState, isRadio: true, "circle", 0xFF141416, fallbackPageIndex, pageIndexMap, widgetPageMap);
            }
        }

        // 2. Handle Text, CheckBox, ComboBox (Choice), and ListBox fields
        foreach (var edited in formFields)
        {
            if (edited.Kind == PdfFormFieldKind.RadioButton) continue;

            if (!fieldMap.TryGetValue(edited.EffectiveFieldName, out var fieldDict))
                continue;

            switch (edited.Kind)
            {
                case PdfFormFieldKind.CheckBox:
                {
                    var onState = !string.IsNullOrWhiteSpace(edited.OptionValue)
                        ? edited.OptionValue.TrimStart('/')
                        : GetWidgetOnStateName(fieldDict, null, 0, defaultState: "Yes");
                    var stateName = new PdfName(edited.BoolValue ? "/" + onState : "/Off");
                    fieldDict.Elements["/V"] = stateName;
                    fieldDict.Elements["/AS"] = stateName;

                    var widgets = CollectFieldWidgets(fieldDict);
                    foreach (var widget in widgets)
                    {
                        widget.Elements["/AS"] = stateName;
                        ApplyButtonAppearance(doc, widget, onState, isRadio: false, edited.CheckSymbol, edited.TextColorArgb, edited.PageIndex, pageIndexMap, widgetPageMap);
                    }
                    break;
                }

                case PdfFormFieldKind.Choice:
                case PdfFormFieldKind.ListBox:
                case PdfFormFieldKind.Text:
                {
                    var textVal = edited.TextValue ?? string.Empty;
                    fieldDict.Elements["/V"] = new PdfString(textVal, PdfStringEncoding.Unicode);
                    RemoveStaleAppearance(fieldDict);

                    var defaultFontPt = edited.FontSizePoints is > 0 ? edited.FontSizePoints : ParseDefaultAppearanceFontSize(fieldDict);
                    var widgets = CollectFieldWidgets(fieldDict);
                    foreach (var widget in widgets)
                    {
                        ApplyTextAppearance(
                            doc,
                            widget,
                            textVal,
                            edited.IsMultiline,
                            defaultFontPt,
                            edited.TextColorArgb,
                            edited.Alignment,
                            edited.PageIndex,
                            pageIndexMap,
                            widgetPageMap);
                    }
                    break;
                }
            }
        }
    }

    private static List<PdfDictionary> CollectFieldWidgets(PdfDictionary fieldDict)
    {
        var widgets = new List<PdfDictionary>();
        var kids = ResolveArray(fieldDict.Elements["/Kids"]);
        if (kids is not null)
        {
            foreach (var el in kids.Elements)
            {
                var kid = ResolveDict(el);
                if (kid is not null && kid.Elements.ContainsKey("/Rect"))
                    widgets.Add(kid);
            }
        }

        if (widgets.Count == 0 && fieldDict.Elements.ContainsKey("/Rect"))
            widgets.Add(fieldDict);

        return widgets;
    }

    private static PdfPage? ResolveWidgetPage(
        PdfDocument doc,
        PdfDictionary widget,
        int fallbackPageIndex,
        Dictionary<PdfObject, int> pageIndexMap,
        Dictionary<PdfObject, int> widgetPageMap)
    {
        var pageIdx = ResolveWidgetPageIndex(doc, widget, pageIndexMap, widgetPageMap);
        if ((uint)pageIdx >= (uint)doc.PageCount)
            pageIdx = fallbackPageIndex;
        return (uint)pageIdx < (uint)doc.PageCount ? doc.Pages[pageIdx] : null;
    }

    private static PdfFormXObject? BuildWidgetAppearanceForm(
        PdfDocument doc,
        PdfPageCoordinateTransform transform,
        PdfRectangle pdfRect,
        Action<XGraphics, double, double> drawInLocalVisual)
    {
        var rectW = Math.Max(4.0, Math.Abs(pdfRect.X2 - pdfRect.X1));
        var rectH = Math.Max(4.0, Math.Abs(pdfRect.Y2 - pdfRect.Y1));

        var beforeSet = new HashSet<PdfObject>(doc.Internals.GetAllObjects());

        var form = new XForm(doc, XUnit.FromPoint(rectW), XUnit.FromPoint(rectH));
        using (var fgfx = XGraphics.FromForm(form))
        {
            var (localW, localH) = transform.ApplyLocalAppearanceTransform(fgfx, rectW, rectH);
            drawInLocalVisual(fgfx, localW, localH);
        }

        var afterObjs = doc.Internals.GetAllObjects();
        for (var i = afterObjs.Length - 1; i >= 0; i--)
        {
            if (afterObjs[i] is PdfFormXObject fxo && !beforeSet.Contains(fxo))
                return fxo;
        }
        return null;
    }

    private static void ApplyTextAppearance(
        PdfDocument doc,
        PdfDictionary widget,
        string textValue,
        bool isMultiline,
        double? defaultFontPt,
        uint textColorArgb,
        int alignment,
        int fallbackPageIndex,
        Dictionary<PdfObject, int> pageIndexMap,
        Dictionary<PdfObject, int> widgetPageMap)
    {
        var pdfRect = widget.Elements.GetRectangle("/Rect");
        var page = ResolveWidgetPage(doc, widget, fallbackPageIndex, pageIndexMap, widgetPageMap);
        if (pdfRect is null || pdfRect.IsZero || page is null)
            return;

        if (string.IsNullOrEmpty(textValue))
        {
            var rectW = Math.Max(4.0, Math.Abs(pdfRect.X2 - pdfRect.X1));
            var rectH = Math.Max(4.0, Math.Abs(pdfRect.Y2 - pdfRect.Y1));
            var emptyForm = new PdfDictionary(doc);
            emptyForm.Elements["/Type"] = new PdfName("/XObject");
            emptyForm.Elements["/Subtype"] = new PdfName("/Form");
            emptyForm.Elements["/BBox"] = new PdfRectangle(new XPoint(0, 0), new XPoint(rectW, rectH));
            emptyForm.CreateStream([]);
            doc.Internals.AddObject(emptyForm);
            if (emptyForm.Reference is not null)
            {
                var emptyAp = new PdfDictionary(doc);
                emptyAp.Elements["/N"] = emptyForm.Reference;
                widget.Elements["/AP"] = emptyAp;
            }
            return;
        }

        var transform = new PdfPageCoordinateTransform(page);
        var xColor = XColor.FromArgb(
            255,
            (int)((textColorArgb >> 16) & 0xFF),
            (int)((textColorArgb >> 8) & 0xFF),
            (int)(textColorArgb & 0xFF));
        var brush = new XSolidBrush(xColor);

        var formObj = BuildWidgetAppearanceForm(doc, transform, pdfRect, (fgfx, localW, localH) =>
        {
            var padX = Math.Min(3.0, localW * 0.08);
            var padY = Math.Min(2.0, localH * 0.10);
            var fontSize = defaultFontPt is > 0
                ? Math.Clamp(defaultFontPt.Value, 6.0, Math.Max(8.0, localH * 0.85))
                : (isMultiline ? 10.0 : Math.Clamp(localH * 0.62, 7.0, 14.0));
            var font = new XFont("Arial", fontSize, XFontStyleEx.Regular);
            var layoutRect = new XRect(padX, padY, Math.Max(2.0, localW - padX * 2), Math.Max(2.0, localH - padY * 2));

            if (isMultiline || textValue.Contains('\n'))
            {
                var tf = new XTextFormatter(fgfx)
                {
                    Alignment = alignment switch
                    {
                        1 => XParagraphAlignment.Center,
                        2 => XParagraphAlignment.Right,
                        _ => XParagraphAlignment.Left
                    }
                };
                tf.DrawString(textValue.Replace("\r\n", "\n"), font, brush, layoutRect);
            }
            else
            {
                var fmt = alignment switch
                {
                    1 => XStringFormats.Center,
                    2 => XStringFormats.CenterRight,
                    _ => XStringFormats.CenterLeft
                };
                fgfx.DrawString(textValue, font, brush, layoutRect, fmt);
            }
        });

        if (formObj?.Reference is not null)
        {
            var ap = new PdfDictionary(doc);
            ap.Elements["/N"] = formObj.Reference;
            widget.Elements["/AP"] = ap;
        }
    }

    private static void ApplyButtonAppearance(
        PdfDocument doc,
        PdfDictionary widget,
        string onStateName,
        bool isRadio,
        string checkSymbol,
        uint colorArgb,
        int fallbackPageIndex,
        Dictionary<PdfObject, int> pageIndexMap,
        Dictionary<PdfObject, int> widgetPageMap)
    {
        var pdfRect = widget.Elements.GetRectangle("/Rect");
        var page = ResolveWidgetPage(doc, widget, fallbackPageIndex, pageIndexMap, widgetPageMap);
        if (pdfRect is null || pdfRect.IsZero || page is null)
            return;

        var transform = new PdfPageCoordinateTransform(page);
        var xColor = XColor.FromArgb(
            255,
            (int)((colorArgb >> 16) & 0xFF),
            (int)((colorArgb >> 8) & 0xFF),
            (int)(colorArgb & 0xFF));
        var brush = new XSolidBrush(xColor);

        var onForm = BuildWidgetAppearanceForm(doc, transform, pdfRect, (fgfx, localW, localH) =>
        {
            if (isRadio || string.Equals(checkSymbol, "circle", StringComparison.OrdinalIgnoreCase))
            {
                var diameter = Math.Max(3.0, Math.Min(localW, localH) * 0.54);
                var cx = (localW - diameter) * 0.5;
                var cy = (localH - diameter) * 0.5;
                fgfx.DrawEllipse(brush, new XRect(cx, cy, diameter, diameter));
            }
            else if (string.Equals(checkSymbol, "cross", StringComparison.OrdinalIgnoreCase))
            {
                var stroke = Math.Clamp(Math.Min(localW, localH) * 0.13, 0.9, 2.2);
                var pen = new XPen(xColor, stroke) { LineCap = XLineCap.Round };
                var padX = localW * 0.22;
                var padY = localH * 0.22;
                fgfx.DrawLine(pen, padX, padY, localW - padX, localH - padY);
                fgfx.DrawLine(pen, localW - padX, padY, padX, localH - padY);
            }
            else if (string.Equals(checkSymbol, "square", StringComparison.OrdinalIgnoreCase))
            {
                var padX = localW * 0.24;
                var padY = localH * 0.24;
                fgfx.DrawRectangle(brush, new XRect(padX, padY, Math.Max(2.0, localW - padX * 2), Math.Max(2.0, localH - padY * 2)));
            }
            else
            {
                var stroke = Math.Clamp(Math.Min(localW, localH) * 0.14, 1.0, 2.4);
                var pen = new XPen(xColor, stroke)
                {
                    LineCap = XLineCap.Round,
                    LineJoin = XLineJoin.Round
                };
                fgfx.DrawLine(pen, localW * 0.20, localH * 0.55, localW * 0.42, localH * 0.78);
                fgfx.DrawLine(pen, localW * 0.42, localH * 0.78, localW * 0.82, localH * 0.22);
            }
        });

        var rectW = Math.Max(4.0, Math.Abs(pdfRect.X2 - pdfRect.X1));
        var rectH = Math.Max(4.0, Math.Abs(pdfRect.Y2 - pdfRect.Y1));
        var offForm = new PdfDictionary(doc);
        offForm.Elements["/Type"] = new PdfName("/XObject");
        offForm.Elements["/Subtype"] = new PdfName("/Form");
        offForm.Elements["/BBox"] = new PdfRectangle(new XPoint(0, 0), new XPoint(rectW, rectH));
        offForm.CreateStream([]);
        doc.Internals.AddObject(offForm);

        if (onForm?.Reference is null || offForm.Reference is null)
            return;

        var cleanOn = onStateName.TrimStart('/');
        if (string.IsNullOrEmpty(cleanOn) || cleanOn.Equals("Off", StringComparison.OrdinalIgnoreCase))
            cleanOn = "Yes";

        var normalDict = new PdfDictionary(doc);
        normalDict.Elements["/" + cleanOn] = onForm.Reference;
        normalDict.Elements["/Off"] = offForm.Reference;

        var ap = new PdfDictionary(doc);
        ap.Elements["/N"] = normalDict;
        widget.Elements["/AP"] = ap;
    }

    /// <summary>
    /// Parses PDF Default Appearance (<c>/DA</c>) strings such as <c>/Helv 12 Tf 0 0 0 rg</c>
    /// into font size in points and RGB text color.
    /// </summary>
    public static (double? FontSizePt, uint TextColorArgb) ParseDefaultAppearance(string? da)
    {
        double? fontSize = null;
        uint textColor = 0xFF141416;
        if (string.IsNullOrWhiteSpace(da))
            return (fontSize, textColor);

        var tokens = da.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            if (string.Equals(tok, "Tf", StringComparison.Ordinal) && i >= 1 &&
                double.TryParse(tokens[i - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var size) &&
                size >= 0)
            {
                fontSize = size;
            }
            else if (string.Equals(tok, "g", StringComparison.Ordinal) && i >= 1 &&
                     double.TryParse(tokens[i - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var gray))
            {
                var g = (byte)Math.Clamp((int)Math.Round(gray * 255.0), 0, 255);
                textColor = 0xFF000000u | ((uint)g << 16) | ((uint)g << 8) | g;
            }
            else if (string.Equals(tok, "rg", StringComparison.Ordinal) && i >= 3 &&
                     double.TryParse(tokens[i - 3], NumberStyles.Float, CultureInfo.InvariantCulture, out var r) &&
                     double.TryParse(tokens[i - 2], NumberStyles.Float, CultureInfo.InvariantCulture, out var g) &&
                     double.TryParse(tokens[i - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b))
            {
                var rb = (byte)Math.Clamp((int)Math.Round(r * 255.0), 0, 255);
                var gb = (byte)Math.Clamp((int)Math.Round(g * 255.0), 0, 255);
                var bb = (byte)Math.Clamp((int)Math.Round(b * 255.0), 0, 255);
                textColor = 0xFF000000u | ((uint)rb << 16) | ((uint)gb << 8) | bb;
            }
            else if (string.Equals(tok, "k", StringComparison.Ordinal) && i >= 4 &&
                     double.TryParse(tokens[i - 4], NumberStyles.Float, CultureInfo.InvariantCulture, out var c) &&
                     double.TryParse(tokens[i - 3], NumberStyles.Float, CultureInfo.InvariantCulture, out var m) &&
                     double.TryParse(tokens[i - 2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) &&
                     double.TryParse(tokens[i - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var k))
            {
                var rb = (byte)Math.Clamp((int)Math.Round((1.0 - c) * (1.0 - k) * 255.0), 0, 255);
                var gb = (byte)Math.Clamp((int)Math.Round((1.0 - m) * (1.0 - k) * 255.0), 0, 255);
                var bb = (byte)Math.Clamp((int)Math.Round((1.0 - y) * (1.0 - k) * 255.0), 0, 255);
                textColor = 0xFF000000u | ((uint)rb << 16) | ((uint)gb << 8) | bb;
            }
        }

        return (fontSize, textColor);
    }

    private static double? ParseDefaultAppearanceFontSize(PdfDictionary fieldDict)
    {
        var (size, _) = ParseDefaultAppearance(ReadPdfString(fieldDict.Elements["/DA"]));
        return size is > 0.5 ? size : null;
    }

    /// <summary>
    /// Parses a PDF appearance characteristics (<c>/MK</c>) color array (<c>/BG</c> or <c>/BC</c>)
    /// supporting 1-component Gray, 3-component RGB, and 4-component CMYK.
    /// </summary>
    private static uint? ParsePdfColorArray(PdfArray? arr)
    {
        if (arr is null || arr.Elements.Count == 0)
            return null;

        static double ReadNum(PdfItem item) => item switch
        {
            PdfReal r => r.Value,
            PdfInteger i => i.Value,
            _ => 0.0
        };

        if (arr.Elements.Count == 1)
        {
            var g = (byte)Math.Clamp((int)Math.Round(ReadNum(arr.Elements[0]) * 255.0), 0, 255);
            return 0xFF000000u | ((uint)g << 16) | ((uint)g << 8) | g;
        }
        if (arr.Elements.Count == 3)
        {
            var r = (byte)Math.Clamp((int)Math.Round(ReadNum(arr.Elements[0]) * 255.0), 0, 255);
            var g = (byte)Math.Clamp((int)Math.Round(ReadNum(arr.Elements[1]) * 255.0), 0, 255);
            var b = (byte)Math.Clamp((int)Math.Round(ReadNum(arr.Elements[2]) * 255.0), 0, 255);
            return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        }
        if (arr.Elements.Count == 4)
        {
            var c = ReadNum(arr.Elements[0]);
            var m = ReadNum(arr.Elements[1]);
            var y = ReadNum(arr.Elements[2]);
            var k = ReadNum(arr.Elements[3]);
            var r = (byte)Math.Clamp((int)Math.Round((1.0 - c) * (1.0 - k) * 255.0), 0, 255);
            var g = (byte)Math.Clamp((int)Math.Round((1.0 - m) * (1.0 - k) * 255.0), 0, 255);
            var b = (byte)Math.Clamp((int)Math.Round((1.0 - y) * (1.0 - k) * 255.0), 0, 255);
            return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        }
        return null;
    }

    /// <summary>
    /// Maps ZapfDingbats <c>/MK /CA</c> normal caption codes to a readable checkbox symbol name.
    /// </summary>
    public static string MapCheckSymbolFromCaption(string? ca) => ca?.Trim() switch
    {
        "8" => "cross",
        "l" => "circle",
        "n" => "square",
        "u" => "diamond",
        "H" => "star",
        _ => "check"
    };

    private static (uint? BgColor, uint? BorderColor, string CheckSymbol) ExtractAppearanceCharacteristics(PdfDictionary widget)
    {
        var mk = ResolveDict(widget.Elements["/MK"]);
        if (mk is null)
            return (null, null, "check");

        var bg = ParsePdfColorArray(ResolveArray(mk.Elements["/BG"]));
        var bc = ParsePdfColorArray(ResolveArray(mk.Elements["/BC"]));
        var ca = ReadPdfString(mk.Elements["/CA"]);
        return (bg, bc, MapCheckSymbolFromCaption(ca));
    }

    private static void RemoveStaleAppearance(PdfDictionary fieldDict)
    {
        if (fieldDict.Elements.ContainsKey("/AP"))
            fieldDict.Elements.Remove("/AP");
        var kids = ResolveArray(fieldDict.Elements["/Kids"]);
        if (kids is not null)
        {
            foreach (var el in kids.Elements)
            {
                var kid = ResolveDict(el);
                if (kid is not null && kid.Elements.ContainsKey("/AP"))
                    kid.Elements.Remove("/AP");
            }
        }
    }

    private static void IndexFieldDictionariesRecursive(
        PdfDictionary dict,
        string parentName,
        Dictionary<string, PdfDictionary> map)
    {
        var partial = ReadPdfString(dict.Elements["/T"]);
        var fullName = string.IsNullOrEmpty(partial)
            ? parentName
            : (string.IsNullOrEmpty(parentName) ? partial : $"{parentName}.{partial}");

        if (!string.IsNullOrEmpty(fullName))
            map[fullName] = dict;

        var kids = ResolveArray(dict.Elements["/Kids"]);
        if (kids is null) return;

        foreach (var el in kids.Elements)
        {
            var kid = ResolveDict(el);
            if (kid is null) continue;
            // Only recurse into child fields (those with their own /T or nested /Kids)
            if (kid.Elements.ContainsKey("/T") || kid.Elements.ContainsKey("/Kids"))
                IndexFieldDictionariesRecursive(kid, fullName, map);
        }
    }

    private static void CollectFieldsRecursive(
        PdfDocument doc,
        PdfDictionary dict,
        string parentName,
        string? inheritedFt,
        int inheritedFf,
        PdfItem? inheritedValue,
        PdfArray? inheritedOpt,
        string? inheritedTu,
        string? inheritedDa,
        int inheritedQ,
        int inheritedMaxLen,
        Dictionary<PdfObject, int> pageIndexMap,
        Dictionary<PdfObject, int> widgetPageMap,
        HashSet<string> seenUniqueNames,
        List<PdfInteractiveFormField> output,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var partial = ReadPdfString(dict.Elements["/T"]);
        var fullName = string.IsNullOrEmpty(partial)
            ? parentName
            : (string.IsNullOrEmpty(parentName) ? partial : $"{parentName}.{partial}");

        var ft = dict.Elements.ContainsKey("/FT") ? dict.Elements.GetName("/FT") : inheritedFt;
        var ff = dict.Elements.ContainsKey("/Ff") ? dict.Elements.GetInteger("/Ff") : inheritedFf;
        var value = dict.Elements.ContainsKey("/V") ? dict.Elements["/V"] : inheritedValue;
        var optArr = ResolveArray(dict.Elements["/Opt"]) ?? inheritedOpt;
        var tu = dict.Elements.ContainsKey("/TU") ? ReadPdfString(dict.Elements["/TU"]) : inheritedTu;
        var da = dict.Elements.ContainsKey("/DA") ? ReadPdfString(dict.Elements["/DA"]) : inheritedDa;
        var q = dict.Elements.ContainsKey("/Q") ? dict.Elements.GetInteger("/Q") : inheritedQ;
        var maxLen = dict.Elements.ContainsKey("/MaxLen") ? dict.Elements.GetInteger("/MaxLen") : inheritedMaxLen;

        var kids = ResolveArray(dict.Elements["/Kids"]);

        // Determine if kids are sub-fields (have /T) vs widget annotations of this terminal field
        var hasSubFields = false;
        if (kids is not null && kids.Elements.Count > 0)
        {
            foreach (var el in kids.Elements)
            {
                var kid = ResolveDict(el);
                if (kid is not null && !string.IsNullOrEmpty(ReadPdfString(kid.Elements["/T"])))
                {
                    hasSubFields = true;
                    break;
                }
            }
        }

        if (hasSubFields && kids is not null)
        {
            foreach (var el in kids.Elements)
            {
                var kid = ResolveDict(el);
                if (kid is not null)
                {
                    CollectFieldsRecursive(
                        doc, kid, fullName, ft, ff, value, optArr, tu, da, q, maxLen,
                        pageIndexMap, widgetPageMap, seenUniqueNames, output, ct);
                }
            }
            return;
        }

        if (string.IsNullOrEmpty(fullName) || string.IsNullOrEmpty(ft))
            return;

        var isReadOnly = (ff & FlagReadOnly) != 0;

        // Collect widget dictionaries (either the /Kids widgets or the merged field+widget dict itself)
        var widgets = new List<PdfDictionary>();
        if (kids is not null && kids.Elements.Count > 0)
        {
            foreach (var el in kids.Elements)
            {
                var kid = ResolveDict(el);
                if (kid is not null && kid.Elements.ContainsKey("/Rect"))
                    widgets.Add(kid);
            }
        }
        if (widgets.Count == 0 && dict.Elements.ContainsKey("/Rect"))
            widgets.Add(dict);

        if (widgets.Count == 0)
            return;

        // Button fields: PushButton (skip), RadioButton (multi-widget), or CheckBox
        if (ft == "/Btn")
        {
            if ((ff & FlagPushButton) != 0)
                return;

            var isRadio = (ff & FlagRadio) != 0;
            if (isRadio)
            {
                var groupValue = ReadNameOrString(value).TrimStart('/');
                var optList = ExtractChoiceOptionsFromArray(optArr);

                for (var wIdx = 0; wIdx < widgets.Count; wIdx++)
                {
                    var widget = widgets[wIdx];
                    if (!TryComputeNormalizedRect(doc, widget, pageIndexMap, widgetPageMap, out var pageIdx, out var normRect))
                        continue;

                    var onState = GetWidgetOnStateName(widget, wIdx < optList.Count ? optList[wIdx] : null, wIdx);
                    var widgetAs = ReadNameOrString(widget.Elements["/AS"]).TrimStart('/');
                    var isChecked = (!string.IsNullOrEmpty(groupValue) && !groupValue.Equals("Off", StringComparison.OrdinalIgnoreCase) &&
                                     string.Equals(groupValue, onState, StringComparison.Ordinal))
                                 || (!string.IsNullOrEmpty(widgetAs) && !widgetAs.Equals("Off", StringComparison.OrdinalIgnoreCase) &&
                                     string.Equals(widgetAs, onState, StringComparison.Ordinal));
                    var (bgCol, bcCol, _) = ExtractAppearanceCharacteristics(widget);
                    var wDa = widget.Elements.ContainsKey("/DA") ? ReadPdfString(widget.Elements["/DA"]) : da;
                    var (_, txtCol) = ParseDefaultAppearance(wDa);

                    var uniqueName = MakeUniqueName($"{fullName}::{onState}", seenUniqueNames);
                    output.Add(new PdfInteractiveFormField
                    {
                        Name = uniqueName,
                        FieldName = fullName,
                        OptionValue = onState,
                        Label = string.IsNullOrWhiteSpace(tu) ? $"{fullName} ({onState})" : $"{tu} ({onState})",
                        PageIndex = pageIdx,
                        Kind = PdfFormFieldKind.RadioButton,
                        Rect = normRect,
                        IsReadOnly = isReadOnly,
                        TextColorArgb = txtCol,
                        BackgroundColorArgb = bgCol,
                        BorderColorArgb = bcCol,
                        CheckSymbol = "circle",
                        HasExistingAppearance = widget.Elements.ContainsKey("/AP"),
                        BoolValue = isChecked
                    });
                }
                return;
            }

            // CheckBox
            var firstWidget = widgets[0];
            if (!TryComputeNormalizedRect(doc, firstWidget, pageIndexMap, widgetPageMap, out var cbPageIdx, out var cbRect))
                return;

            var cbOnState = GetWidgetOnStateName(firstWidget, null, 0, defaultState: "Yes");
            var valStr = ReadNameOrString(value).TrimStart('/');
            var asStr = ReadNameOrString(firstWidget.Elements["/AS"]).TrimStart('/');
            var cbChecked = (!string.IsNullOrEmpty(valStr) && !valStr.Equals("Off", StringComparison.OrdinalIgnoreCase))
                         || (!string.IsNullOrEmpty(asStr) && !asStr.Equals("Off", StringComparison.OrdinalIgnoreCase));
            var (cbBg, cbBc, cbSymbol) = ExtractAppearanceCharacteristics(firstWidget);
            var cbDa = firstWidget.Elements.ContainsKey("/DA") ? ReadPdfString(firstWidget.Elements["/DA"]) : da;
            var (_, cbTextColor) = ParseDefaultAppearance(cbDa);

            output.Add(new PdfInteractiveFormField
            {
                Name = MakeUniqueName(fullName, seenUniqueNames),
                FieldName = fullName,
                OptionValue = cbOnState,
                Label = tu ?? fullName,
                PageIndex = cbPageIdx,
                Kind = PdfFormFieldKind.CheckBox,
                Rect = cbRect,
                IsReadOnly = isReadOnly,
                TextColorArgb = cbTextColor,
                BackgroundColorArgb = cbBg,
                BorderColorArgb = cbBc,
                CheckSymbol = cbSymbol,
                HasExistingAppearance = firstWidget.Elements.ContainsKey("/AP"),
                BoolValue = cbChecked
            });
            return;
        }

        // Choice fields: ComboBox or ListBox
        if (ft == "/Ch")
        {
            var widget = widgets[0];
            if (!TryComputeNormalizedRect(doc, widget, pageIndexMap, widgetPageMap, out var chPageIdx, out var chRect))
                return;

            var isCombo = (ff & FlagCombo) != 0;
            var options = ExtractChoiceOptionsFromArray(optArr);
            var textVal = ReadNameOrString(value);
            var wDa = widget.Elements.ContainsKey("/DA") ? ReadPdfString(widget.Elements["/DA"]) : da;
            var (chFontPt, chTextColor) = ParseDefaultAppearance(wDa);
            var (chBg, chBc, _) = ExtractAppearanceCharacteristics(widget);
            var chQ = widget.Elements.ContainsKey("/Q") ? widget.Elements.GetInteger("/Q") : q;

            output.Add(new PdfInteractiveFormField
            {
                Name = MakeUniqueName(fullName, seenUniqueNames),
                FieldName = fullName,
                Label = tu ?? fullName,
                PageIndex = chPageIdx,
                Kind = isCombo ? PdfFormFieldKind.Choice : PdfFormFieldKind.ListBox,
                Rect = chRect,
                IsReadOnly = isReadOnly,
                IsEditableChoice = isCombo && (ff & FlagEdit) != 0,
                FontSizePoints = chFontPt,
                TextColorArgb = chTextColor,
                Alignment = chQ,
                BackgroundColorArgb = chBg,
                BorderColorArgb = chBc,
                HasExistingAppearance = widget.Elements.ContainsKey("/AP"),
                Options = options,
                InitialTextValue = textVal,
                TextValue = textVal
            });
            return;
        }

        // Text fields
        if (ft == "/Tx")
        {
            var widget = widgets[0];
            if (!TryComputeNormalizedRect(doc, widget, pageIndexMap, widgetPageMap, out var txPageIdx, out var txRect))
                return;

            var wDa = widget.Elements.ContainsKey("/DA") ? ReadPdfString(widget.Elements["/DA"]) : da;
            var (txFontPt, txTextColor) = ParseDefaultAppearance(wDa);
            var (txBg, txBc, _) = ExtractAppearanceCharacteristics(widget);
            var txQ = widget.Elements.ContainsKey("/Q") ? widget.Elements.GetInteger("/Q") : q;

            var initialText = ReadNameOrString(value);
            output.Add(new PdfInteractiveFormField
            {
                Name = MakeUniqueName(fullName, seenUniqueNames),
                FieldName = fullName,
                Label = tu ?? fullName,
                PageIndex = txPageIdx,
                Kind = PdfFormFieldKind.Text,
                Rect = txRect,
                IsMultiline = (ff & FlagMultiline) != 0,
                IsReadOnly = isReadOnly,
                IsPassword = (ff & FlagPassword) != 0,
                MaxLength = Math.Max(0, maxLen),
                FontSizePoints = txFontPt,
                TextColorArgb = txTextColor,
                Alignment = txQ,
                BackgroundColorArgb = txBg,
                BorderColorArgb = txBc,
                HasExistingAppearance = widget.Elements.ContainsKey("/AP"),
                InitialTextValue = initialText,
                TextValue = initialText
            });
        }
    }

    private static bool TryComputeNormalizedRect(
        PdfDocument doc,
        PdfDictionary widget,
        Dictionary<PdfObject, int> pageIndexMap,
        Dictionary<PdfObject, int> widgetPageMap,
        out int pageIndex,
        out PdfNormalizedRect normRect)
    {
        pageIndex = ResolveWidgetPageIndex(doc, widget, pageIndexMap, widgetPageMap);
        normRect = default;
        if (pageIndex < 0 || pageIndex >= doc.PageCount)
            return false;

        var rect = widget.Elements.GetRectangle("/Rect");
        if (rect is null || rect.IsZero)
            return false;

        var page = doc.Pages[pageIndex];
        var transform = new PdfPageCoordinateTransform(page);
        var mapped = transform.PdfRectangleToVisualNormalizedRect(rect);
        if (mapped.Width < 0.005 || mapped.Height < 0.005)
            return false;

        normRect = mapped;
        return true;
    }

    private static int ResolveWidgetPageIndex(
        PdfDocument doc,
        PdfDictionary widget,
        Dictionary<PdfObject, int> pageIndexMap,
        Dictionary<PdfObject, int> widgetPageMap)
    {
        if (widget.Elements["/P"] is PdfReference pRef && pRef.Value is PdfPage pageObj &&
            pageIndexMap.TryGetValue(pageObj, out var idx))
        {
            return idx;
        }

        if (widgetPageMap.TryGetValue(widget, out var mapped))
            return mapped;

        return doc.PageCount == 1 ? 0 : -1;
    }

    private static string GetWidgetOnStateName(PdfDictionary widget, string? optFallback, int index, string? defaultState = null)
    {
        var ap = ResolveDict(widget.Elements["/AP"]);
        var normal = ResolveDict(ap?.Elements["/N"]);
        if (normal is not null)
        {
            foreach (var key in normal.Elements.Keys)
            {
                var trimmed = key.TrimStart('/');
                if (!string.IsNullOrEmpty(trimmed) && !trimmed.Equals("Off", StringComparison.OrdinalIgnoreCase))
                    return trimmed;
            }
        }

        if (!string.IsNullOrWhiteSpace(optFallback))
            return optFallback.TrimStart('/');

        var currentAs = ReadNameOrString(widget.Elements["/AS"]).TrimStart('/');
        if (!string.IsNullOrEmpty(currentAs) && !currentAs.Equals("Off", StringComparison.OrdinalIgnoreCase))
            return currentAs;

        return defaultState ?? $"Option{index + 1}";
    }

    private static string MakeUniqueName(string candidate, HashSet<string> seen)
    {
        if (seen.Add(candidate)) return candidate;
        for (var i = 2; ; i++)
        {
            var next = $"{candidate}#{i}";
            if (seen.Add(next)) return next;
        }
    }

    private static IReadOnlyList<string> ExtractChoiceOptions(PdfDictionary dict) =>
        ExtractChoiceOptionsFromArray(ResolveArray(dict.Elements["/Opt"]));

    private static IReadOnlyList<string> ExtractChoiceOptionsFromArray(PdfArray? opt)
    {
        var list = new List<string>();
        if (opt is null) return list;
        foreach (var el in opt.Elements)
        {
            if (el is PdfString s) list.Add(s.Value);
            else if (el is PdfArray arr && arr.Elements.Count > 0 && arr.Elements[^1] is PdfString display)
                list.Add(display.Value);
        }
        return list;
    }

    private static string ReadPdfString(PdfItem? item)
    {
        if (item is PdfReference r) item = r.Value;
        return item switch
        {
            PdfString s => s.Value ?? string.Empty,
            PdfStringObject so => so.Value ?? string.Empty,
            _ => string.Empty
        };
    }

    private static string ReadNameOrString(PdfItem? item)
    {
        if (item is PdfReference r) item = r.Value;
        return item switch
        {
            PdfString s => s.Value ?? string.Empty,
            PdfStringObject so => so.Value ?? string.Empty,
            PdfName n => n.Value ?? string.Empty,
            PdfNameObject no => no.Value ?? string.Empty,
            PdfArray arr when arr.Elements.Count > 0 => ReadNameOrString(arr.Elements[0]),
            _ => string.Empty
        };
    }

    private static PdfDictionary? ResolveDict(PdfItem? item) =>
        item is PdfReference r ? r.Value as PdfDictionary : item as PdfDictionary;

    private static PdfArray? ResolveArray(PdfItem? item) =>
        item is PdfReference r ? r.Value as PdfArray : item as PdfArray;
}
