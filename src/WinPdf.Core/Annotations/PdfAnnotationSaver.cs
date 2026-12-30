using System.Globalization;
using System.Text;
using PdfSharp.Drawing;
using PdfSharp.Drawing.Layout;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.Annotations;
using PdfSharp.Pdf.IO;
using WinPdf.Core.Models;
using WinPdf.Core.Services;

namespace WinPdf.Core.Annotations;

/// <summary>
/// Persists interactive annotations (highlights, underline, strikethrough, area highlight, ink, shapes,
/// text boxes, added texts, sticky notes, stamps, images, links, form marks, signatures, redactions)
/// and AcroForm field edits into PDF files — preserving exact position &amp; upright orientation on rotated
/// pages and keeping saved elements editable across saves unless explicitly flattened.
/// </summary>
public static class PdfAnnotationSaver
{
    static PdfAnnotationSaver()
    {
        GlobalFontSettings.UseWindowsFontsUnderWindows = true;
    }

    /// <summary>
    /// Detects whether a PDF contains existing digital signatures (AcroForm <c>/Sig</c> fields or <c>/ByteRange</c> entries).
    /// </summary>
    public static bool HasDigitalSignatures(string filePath, string? password = null) =>
        InspectCompliance(filePath, password).HasDigitalSignatures;

    /// <summary>
    /// Inspects a PDF for digital signatures, Tagged PDF/UA (<c>/StructTreeRoot</c>),
    /// PDF/A XMP conformance metadata (<c>pdfaid:part</c>/<c>pdfaid:conformance</c>), and PDF version.
    /// </summary>
    public static PdfDocumentComplianceInfo InspectCompliance(string filePath, string? password = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new PdfDocumentComplianceInfo(0, false, false, null);

        var fileVersion = TryReadHeaderVersion(filePath);
        var hasSignatures = false;
        var isTagged = false;
        string? pdfAConformance = null;

        try
        {
            using var doc = string.IsNullOrEmpty(password)
                ? PdfReader.Open(filePath, PdfDocumentOpenMode.Import)
                : PdfReader.Open(filePath, password, PdfDocumentOpenMode.Import);

            if (fileVersion == 0 && doc.Version > 0)
                fileVersion = doc.Version;

            var catalog = doc.Internals.Catalog;
            if (catalog.Elements.ContainsKey("/StructTreeRoot"))
                isTagged = true;

            // Inspect XMP metadata stream for PDF/A conformance
            var metaDict = PdfEditableAnnotationService.ResolveDict(catalog.Elements["/Metadata"]);
            if (metaDict?.Stream is { } metaStream)
            {
                byte[]? xmpBytes = null;
                try { xmpBytes = metaStream.UnfilteredValue; } catch { }
                xmpBytes ??= metaStream.Value;
                if (xmpBytes is { Length: > 0 })
                {
                    var xmpText = Encoding.UTF8.GetString(xmpBytes);
                    pdfAConformance = ParsePdfAConformanceFromXmp(xmpText);
                }
            }

            // Inspect AcroForm fields recursively for /Sig fields or /ByteRange
            var acroForm = PdfEditableAnnotationService.ResolveDict(catalog.Elements["/AcroForm"]);
            if (acroForm is not null)
            {
                var fields = PdfEditableAnnotationService.ResolveArray(acroForm.Elements["/Fields"]);
                if (fields is not null)
                {
                    var visited = new HashSet<PdfObject>();
                    if (ContainsSignatureField(fields, visited))
                        hasSignatures = true;
                }
            }

            // Also inspect page widget annotations in case a signature widget is detached from /AcroForm /Fields
            if (!hasSignatures)
            {
                for (var p = 0; p < doc.PageCount && !hasSignatures; p++)
                {
                    var annots = PdfEditableAnnotationService.ResolveArray(doc.Pages[p].Elements["/Annots"]);
                    if (annots is null) continue;
                    foreach (var el in annots.Elements)
                    {
                        var dict = PdfEditableAnnotationService.ResolveDict(el);
                        if (dict is not null && IsSignatureDictionary(dict))
                        {
                            hasSignatures = true;
                            break;
                        }
                    }
                }
            }
        }
        catch
        {
            // Fall through to raw structural marker scan for PDFs PdfSharp cannot open in Import mode (e.g. PDF 2.0 / custom streams)
        }

        // Raw structural scan catches incremental signature updates and PDFs PdfSharp couldn't parse
        if (!hasSignatures || !isTagged || pdfAConformance is null)
        {
            ScanRawComplianceMarkers(filePath, ref hasSignatures, ref isTagged, ref pdfAConformance);
        }

        return new PdfDocumentComplianceInfo(fileVersion, hasSignatures, isTagged, pdfAConformance);
    }

    private static int TryReadHeaderVersion(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> buf = stackalloc byte[1024];
            var read = fs.Read(buf);
            var idx = buf[..read].IndexOf("%PDF-"u8);
            if (idx >= 0 && idx + 8 <= read)
            {
                var major = buf[idx + 5] - (byte)'0';
                var dot = buf[idx + 6];
                var minor = buf[idx + 7] - (byte)'0';
                if (dot == (byte)'.' && major is >= 1 and <= 9 && minor is >= 0 and <= 9)
                    return major * 10 + minor;
            }
        }
        catch
        {
        }
        return 0;
    }

    private static bool ContainsSignatureField(PdfArray fields, HashSet<PdfObject> visited)
    {
        foreach (var item in fields.Elements)
        {
            var dict = PdfEditableAnnotationService.ResolveDict(item);
            if (dict is null || !visited.Add(dict)) continue;

            if (IsSignatureDictionary(dict))
                return true;

            var kids = PdfEditableAnnotationService.ResolveArray(dict.Elements["/Kids"]);
            if (kids is not null && ContainsSignatureField(kids, visited))
                return true;
        }
        return false;
    }

    private static bool IsSignatureDictionary(PdfDictionary dict)
    {
        if (string.Equals(dict.Elements.GetName("/FT"), "/Sig", StringComparison.Ordinal))
            return true;
        if (string.Equals(dict.Elements.GetName("/Type"), "/Sig", StringComparison.Ordinal))
            return true;
        if (dict.Elements.ContainsKey("/ByteRange"))
            return true;

        var vDict = PdfEditableAnnotationService.ResolveDict(dict.Elements["/V"]);
        if (vDict is not null &&
            (vDict.Elements.ContainsKey("/ByteRange") ||
             string.Equals(vDict.Elements.GetName("/Type"), "/Sig", StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    internal static string? ParsePdfAConformanceFromXmp(string xmp)
    {
        if (string.IsNullOrWhiteSpace(xmp)) return null;
        var part = ExtractXmlTagOrAttribute(xmp, "pdfaid:part");
        if (string.IsNullOrWhiteSpace(part)) return null;
        var conf = ExtractXmlTagOrAttribute(xmp, "pdfaid:conformance");
        return string.IsNullOrWhiteSpace(conf)
            ? $"PDF/A-{part.Trim()}"
            : $"PDF/A-{part.Trim()}{conf.Trim().ToLowerInvariant()}";
    }

    private static string? ExtractXmlTagOrAttribute(string xml, string name)
    {
        // Element form: <pdfaid:part>2</pdfaid:part>
        var openTag = "<" + name + ">";
        var idx = xml.IndexOf(openTag, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var start = idx + openTag.Length;
            var end = xml.IndexOf('<', start);
            if (end > start && end - start <= 16)
                return xml[start..end].Trim();
        }

        // Attribute form: pdfaid:part="2" or pdfaid:part='2'
        var attrPrefix = name + "=";
        idx = xml.IndexOf(attrPrefix, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var qStart = idx + attrPrefix.Length;
            if (qStart < xml.Length && (xml[qStart] == '"' || xml[qStart] == '\''))
            {
                var quote = xml[qStart];
                var qEnd = xml.IndexOf(quote, qStart + 1);
                if (qEnd > qStart + 1 && qEnd - qStart <= 16)
                    return xml[(qStart + 1)..qEnd].Trim();
            }
        }

        return null;
    }

    private static void ScanRawComplianceMarkers(
        string filePath,
        ref bool hasSignatures,
        ref bool isTagged,
        ref string? pdfAConformance)
    {
        try
        {
            const int chunkSize = 256 * 1024;
            const int overlap = 256;
            const long maxScanBytes = 32L * 1024 * 1024;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[chunkSize + overlap];
            var carry = 0;
            long totalScanned = 0;
            var sawByteRange = false;
            var sawSigMarker = false;

            while (totalScanned < maxScanBytes)
            {
                var read = fs.Read(buffer, carry, chunkSize);
                if (read <= 0) break;
                totalScanned += read;
                var len = carry + read;
                var text = Encoding.Latin1.GetString(buffer, 0, len);

                if (!hasSignatures)
                {
                    if (!sawByteRange && text.Contains("/ByteRange", StringComparison.Ordinal))
                        sawByteRange = true;
                    if (!sawSigMarker &&
                        (text.Contains("/FT/Sig", StringComparison.Ordinal) ||
                         text.Contains("/FT /Sig", StringComparison.Ordinal) ||
                         text.Contains("/Type/Sig", StringComparison.Ordinal) ||
                         text.Contains("/Type /Sig", StringComparison.Ordinal) ||
                         text.Contains("/adbe.pkcs7", StringComparison.OrdinalIgnoreCase) ||
                         text.Contains("/ETSI.CAdES", StringComparison.OrdinalIgnoreCase)))
                    {
                        sawSigMarker = true;
                    }
                    if (sawByteRange || sawSigMarker)
                    {
                        if (sawByteRange && sawSigMarker)
                            hasSignatures = true;
                    }
                }

                if (!isTagged && text.Contains("/StructTreeRoot", StringComparison.Ordinal))
                    isTagged = true;

                if (pdfAConformance is null && text.Contains("pdfaid:part", StringComparison.OrdinalIgnoreCase))
                    pdfAConformance = ParsePdfAConformanceFromXmp(text);

                if (hasSignatures && isTagged && pdfAConformance is not null)
                    break;

                carry = Math.Min(overlap, len);
                Buffer.BlockCopy(buffer, len - carry, buffer, 0, carry);
            }

            if (!hasSignatures && (sawByteRange || sawSigMarker))
            {
                // /ByteRange alone or /FT /Sig alone still strongly indicates a signature dictionary
                hasSignatures = sawByteRange || sawSigMarker;
            }
        }
        catch
        {
        }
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
        Action? beforeReplaceDestination = null,
        IReadOnlyDictionary<int, IReadOnlySet<int>>? replaceAnnotIndicesByPage = null)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var fullSrc = Path.GetFullPath(sourceFilePath);
            var fullDst = Path.GetFullPath(destinationFilePath);
            var dstDir = Path.GetDirectoryName(fullDst);
            if (!string.IsNullOrEmpty(dstDir))
                Directory.CreateDirectory(dstDir);

            var hasReplacements = replaceAnnotIndicesByPage is not null && replaceAnnotIndicesByPage.Values.Any(s => s.Count > 0);
            var hasEdits = flatten || annotations.Count > 0 || formFields.Count > 0 || comments.Count > 0 || hasReplacements;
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
                            FlattenFormFields(doc, formFields);
                        else
                            ApplyFormFieldValues(doc, formFields);
                    }

                    // 2. Remove replaced/deleted PDF annotations and stale invisible search-text streams on affected pages
                    if (replaceAnnotIndicesByPage is not null)
                    {
                        foreach (var (pageIdx, indices) in replaceAnnotIndicesByPage)
                        {
                            if ((uint)pageIdx >= (uint)doc.PageCount || indices.Count == 0) continue;
                            var page = doc.Pages[pageIdx];
                            var annotsArr = PdfEditableAnnotationService.ResolveArray(page.Elements["/Annots"]);
                            if (annotsArr is not null)
                            {
                                var removedParents = new HashSet<PdfDictionary>();
                                var linkedPopups = new HashSet<PdfDictionary>();
                                foreach (var idx in indices)
                                {
                                    if (idx >= 0 && idx < annotsArr.Elements.Count)
                                    {
                                        var removedDict = PdfEditableAnnotationService.ResolveDict(annotsArr.Elements[idx]);
                                        if (removedDict is not null)
                                        {
                                            removedParents.Add(removedDict);
                                            var popupDict = PdfEditableAnnotationService.ResolveDict(removedDict.Elements["/Popup"]);
                                            if (popupDict is not null)
                                                linkedPopups.Add(popupDict);
                                        }
                                    }
                                }

                                foreach (var idx in indices.OrderByDescending(i => i))
                                {
                                    if (idx >= 0 && idx < annotsArr.Elements.Count)
                                        annotsArr.Elements.RemoveAt(idx);
                                }

                                // Also prune linked /Popup helper annotations belonging to removed parent annotations
                                if (removedParents.Count > 0 || linkedPopups.Count > 0)
                                {
                                    for (var i = annotsArr.Elements.Count - 1; i >= 0; i--)
                                    {
                                        var candidate = PdfEditableAnnotationService.ResolveDict(annotsArr.Elements[i]);
                                        if (candidate is null) continue;
                                        if (linkedPopups.Contains(candidate))
                                        {
                                            annotsArr.Elements.RemoveAt(i);
                                            continue;
                                        }
                                        if (string.Equals(candidate.Elements.GetName("/Subtype"), "/Popup", StringComparison.Ordinal))
                                        {
                                            var parent = PdfEditableAnnotationService.ResolveDict(candidate.Elements["/Parent"]);
                                            if (parent is not null && removedParents.Contains(parent))
                                                annotsArr.Elements.RemoveAt(i);
                                        }
                                    }
                                }
                            }
                            RemoveTaggedEditableTextStreams(page);
                        }
                    }

                    if (flatten)
                    {
                        for (var p = 0; p < doc.PageCount; p++)
                            RemoveTaggedEditableTextStreams(doc.Pages[p]);
                    }

                    // 3. Persist all annotations per page (respecting /Rotate & /CropBox!)
                    var byPage = annotations.GroupBy(a => a.PageIndex);
                    foreach (var group in byPage)
                    {
                        ct.ThrowIfCancellationRequested();
                        if ((uint)group.Key >= (uint)doc.PageCount) continue;

                        var page = doc.Pages[group.Key];
                        var transform = new PdfPageCoordinateTransform(page);
                        var pageItems = group.ToList();

                        if (flatten)
                        {
                            using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
                            var state = gfx.Save();
                            transform.ApplyVisualTransform(gfx);
                            foreach (var item in pageItems)
                            {
                                DrawAnnotationVector(gfx, transform.VisualWidth, transform.VisualHeight, item);
                            }
                            gfx.Restore(state);
                        }
                        else
                        {
                            // Permanent redactions always burn directly into the page content stream
                            var redactions = pageItems.Where(i => i.Kind == AnnotationToolKind.Redact).ToList();
                            if (redactions.Count > 0)
                            {
                                using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
                                var state = gfx.Save();
                                transform.ApplyVisualTransform(gfx);
                                foreach (var rItem in redactions)
                                    DrawAnnotationVector(gfx, transform.VisualWidth, transform.VisualHeight, rItem);
                                gfx.Restore(state);
                            }

                            var searchableTextEntries = new List<(string Text, PdfNormalizedRect Bounds, double FontSize)>();

                            foreach (var item in pageItems)
                            {
                                if (item.Kind == AnnotationToolKind.Redact)
                                    continue;

                                if (item.Kind == AnnotationToolKind.StickyNote)
                                {
                                    AddStickyNoteAnnotation(doc, page, transform, item.Bounds, item.Author, item.Text, item.ColorArgb, item);
                                }
                                else if (item.Kind == AnnotationToolKind.Link)
                                {
                                    AddEditableLinkAnnotation(doc, page, transform, item);
                                    if (!string.IsNullOrWhiteSpace(item.LinkDisplayText))
                                        searchableTextEntries.Add((item.LinkDisplayText, item.Bounds, item.FontSize));
                                }
                                else if (item.Kind == AnnotationToolKind.FileAttachment)
                                {
                                    if (!string.IsNullOrWhiteSpace(item.AttachmentFilePath) && File.Exists(item.AttachmentFilePath))
                                    {
                                        PdfDocumentEditService.EmbedFileAttachmentIntoDoc(doc, page, item.AttachmentFilePath, item.Bounds);
                                    }
                                }
                                else if (item.Kind is AnnotationToolKind.Highlight or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough)
                                {
                                    AddTextMarkupAnnotation(doc, page, transform, item);
                                }
                                else
                                {
                                    AddEditableAppearanceAnnotation(doc, page, transform, item);
                                    if (item.Kind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox or AnnotationToolKind.Stamp &&
                                        !string.IsNullOrWhiteSpace(item.Text))
                                    {
                                        searchableTextEntries.Add((item.Text, item.Bounds, item.FontSize));
                                    }
                                }
                            }

                            if (searchableTextEntries.Count > 0)
                            {
                                AppendInvisibleSearchableTextStream(doc, page, transform, searchableTextEntries);
                            }
                        }
                    }

                    // 4. Persist standalone comment drafts (rotation-aware!)
                    foreach (var comment in comments)
                    {
                        if ((uint)comment.PageIndex >= (uint)doc.PageCount) continue;
                        var page = doc.Pages[comment.PageIndex];
                        var transform = new PdfPageCoordinateTransform(page);

                        if (flatten)
                        {
                            using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
                            var state = gfx.Save();
                            transform.ApplyVisualTransform(gfx);
                            DrawFlattenedNoteBadge(gfx, transform.VisualWidth, transform.VisualHeight, comment.Rect, comment.Author, comment.Contents, 0xFFFFD400);
                            gfx.Restore(state);
                        }
                        else
                        {
                            AddStickyNoteAnnotation(doc, page, transform, comment.Rect, comment.Author, comment.Contents, 0xFFFFD400, sourceItem: null);
                        }
                    }

                    // 5. When flattening, strip interactive /Annots and /AcroForm so output is permanently read-only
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

    private static void RemoveTaggedEditableTextStreams(PdfPage page)
    {
        var contents = page.Elements["/Contents"];
        if (contents is PdfReference singleRef && singleRef.Value is PdfDictionary singleDict &&
            singleDict.Elements.ContainsKey(PdfEditableAnnotationService.WinPdfSearchTextTagKey))
        {
            page.Elements.Remove("/Contents");
            return;
        }

        var arr = PdfEditableAnnotationService.ResolveArray(contents);
        if (arr is null) return;
        for (var i = arr.Elements.Count - 1; i >= 0; i--)
        {
            var dict = PdfEditableAnnotationService.ResolveDict(arr.Elements[i]);
            if (dict is not null && dict.Elements.ContainsKey(PdfEditableAnnotationService.WinPdfSearchTextTagKey))
            {
                arr.Elements.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// Writes a tagged invisible (PDF text render mode 3 Tr) content stream for editable text annotations
    /// so PDFium full-text SearchAsync indexes them while visible rendering remains inside the editable /AP /N stream.
    /// Stripped cleanly on re-save whenever text is edited or deleted.
    /// </summary>
    private static void AppendInvisibleSearchableTextStream(
        PdfDocument doc,
        PdfPage page,
        PdfPageCoordinateTransform transform,
        List<(string Text, PdfNormalizedRect Bounds, double FontSize)> entries)
    {
        var fontName = EnsureHelveticaResource(doc, page);
        var sb = new StringBuilder();
        sb.AppendLine("q");
        sb.AppendLine("3 Tr"); // Invisible text render mode (searchable & selectable, zero ink pixels!)

        foreach (var (text, bounds, fontSize) in entries)
        {
            var clean = text.Replace("\r\n", "\n").Trim();
            if (string.IsNullOrEmpty(clean)) continue;
            var lines = clean.Split('\n');
            var fs = Math.Clamp(fontSize, AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize);
            var lineStepNorm = (fs * 1.3) / Math.Max(1.0, transform.VisualHeight);

            for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
            {
                var line = lines[lineIdx].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                var vy = Math.Clamp(bounds.Y + (lineIdx + 0.85) * lineStepNorm, 0.01, 0.99);
                var vx = Math.Clamp(bounds.X, 0.0, 0.98);
                var (pdfX, pdfY) = transform.VisualNormalizedToPdfUserSpace(vx, vy);

                // Orientation matrix for text baseline matching /Rotate
                var (a, b, c, d) = transform.RotationDegrees switch
                {
                    90 => (0, 1, -1, 0),
                    180 => (-1, 0, 0, -1),
                    270 => (0, -1, 1, 0),
                    _ => (1, 0, 0, 1)
                };

                sb.AppendLine("BT");
                sb.AppendFormat(CultureInfo.InvariantCulture, "/{0} {1:F2} Tf\n", fontName, fs);
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0} {1} {2} {3} {4:F2} {5:F2} Tm\n", a, b, c, d, pdfX, pdfY);
                sb.Append('(');
                AppendPdfLiteralAscii(sb, line);
                sb.AppendLine(") Tj");
                sb.AppendLine("ET");
            }
        }

        sb.AppendLine("Q");

        var streamDict = new PdfDictionary(doc);
        streamDict.Elements[PdfEditableAnnotationService.WinPdfSearchTextTagKey] = new PdfBoolean(true);
        streamDict.CreateStream(Encoding.Latin1.GetBytes(sb.ToString()));
        doc.Internals.AddObject(streamDict);

        var existing = page.Elements["/Contents"];
        if (existing is null)
        {
            page.Elements["/Contents"] = streamDict.Reference!;
        }
        else if (PdfEditableAnnotationService.ResolveArray(existing) is { } arr)
        {
            arr.Elements.Add(streamDict.Reference!);
        }
        else
        {
            var newArr = new PdfArray(doc);
            newArr.Elements.Add(existing);
            newArr.Elements.Add(streamDict.Reference!);
            page.Elements["/Contents"] = newArr;
        }
    }

    private static string EnsureHelveticaResource(PdfDocument doc, PdfPage page)
    {
        const string fontKey = "WinPdfHelv";
        var res = PdfEditableAnnotationService.ResolveDict(page.Elements["/Resources"]);
        if (res is null)
        {
            res = new PdfDictionary(doc);
            page.Elements["/Resources"] = res;
        }
        var fonts = PdfEditableAnnotationService.ResolveDict(res.Elements["/Font"]);
        if (fonts is null)
        {
            fonts = new PdfDictionary(doc);
            res.Elements["/Font"] = fonts;
        }

        if (!fonts.Elements.ContainsKey("/" + fontKey))
        {
            var helv = new PdfDictionary(doc);
            helv.Elements["/Type"] = new PdfName("/Font");
            helv.Elements["/Subtype"] = new PdfName("/Type1");
            helv.Elements["/BaseFont"] = new PdfName("/Helvetica");
            helv.Elements["/Encoding"] = new PdfName("/WinAnsiEncoding");
            doc.Internals.AddObject(helv);
            fonts.Elements["/" + fontKey] = helv.Reference!;
        }

        return fontKey;
    }

    private static void AppendPdfLiteralAscii(StringBuilder sb, string text)
    {
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\\"); break;
                case '(': sb.Append(@"\("); break;
                case ')': sb.Append(@"\)"); break;
                default:
                    if (ch >= 32 && ch <= 255)
                        sb.Append(ch);
                    else
                        sb.Append(' ');
                    break;
            }
        }
    }

    private static PdfFormXObject? BuildAppearanceForm(
        PdfDocument doc,
        PdfPageCoordinateTransform transform,
        PdfRectangle pdfRect,
        Action<XGraphics, double, double> drawInLocalVisual)
    {
        var rectW = Math.Max(4.0, Math.Abs(pdfRect.X2 - pdfRect.X1));
        var rectH = Math.Max(4.0, Math.Abs(pdfRect.Y2 - pdfRect.Y1));

        var beforeObjs = doc.Internals.GetAllObjects();
        var beforeSet = new HashSet<PdfObject>(beforeObjs);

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

    private static void AttachAppearance(PdfDocument doc, PdfDictionary annot, PdfFormXObject? formObj)
    {
        if (formObj?.Reference is null) return;
        var ap = new PdfDictionary(doc);
        ap.Elements["/N"] = formObj.Reference;
        annot.Elements["/AP"] = ap;
    }

    private static void AddAnnotationToPage(PdfDocument doc, PdfPage page, PdfDictionary annot)
    {
        doc.Internals.AddObject(annot);
        var annotsArray = PdfEditableAnnotationService.ResolveArray(page.Elements["/Annots"]);
        if (annotsArray is null)
        {
            annotsArray = new PdfArray(doc);
            page.Elements["/Annots"] = annotsArray;
        }
        annotsArray.Elements.Add(annot.Reference!);
    }

    private static PdfArray MakeRgbArray(PdfDocument doc, uint argb)
    {
        var r = ((argb >> 16) & 0xFF) / 255.0;
        var g = ((argb >> 8) & 0xFF) / 255.0;
        var b = (argb & 0xFF) / 255.0;
        var colorArr = new PdfArray(doc);
        colorArr.Elements.Add(new PdfReal(r));
        colorArr.Elements.Add(new PdfReal(g));
        colorArr.Elements.Add(new PdfReal(b));
        return colorArr;
    }

    private static void AddEditableAppearanceAnnotation(
        PdfDocument doc,
        PdfPage page,
        PdfPageCoordinateTransform transform,
        AnnotationItem item)
    {
        var visW = transform.VisualWidth;
        var visH = transform.VisualHeight;

        // Compute padded visual bounds so strokes, arrowheads, and rotated text boxes never clip inside /BBox
        var padPt = item.Kind switch
        {
            AnnotationToolKind.Arrow => Math.Max(14.0, item.StrokeWidth * 4.5),
            AnnotationToolKind.Ink or AnnotationToolKind.Signature or AnnotationToolKind.Line or AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse => Math.Max(4.0, item.StrokeWidth * 1.5),
            AnnotationToolKind.TextBox or AnnotationToolKind.AddText => Math.Max(4.0, item.StrokeWidth * 1.5),
            _ => 2.0
        };

        var baseRect = ComputeVisualAnnotationRect(visW, visH, item);
        var vx = baseRect.X;
        var vy = baseRect.Y;
        var vw = baseRect.Width;
        var vh = baseRect.Height;

        if (item.Kind is AnnotationToolKind.Line or AnnotationToolKind.Arrow or AnnotationToolKind.Ink or AnnotationToolKind.Signature &&
            item.Strokes.Count > 0)
        {
            var allPts = item.Strokes.SelectMany(s => s).ToList();
            if (allPts.Count > 0)
            {
                var minX = allPts.Min(p => p.X) * visW;
                var minY = allPts.Min(p => p.Y) * visH;
                var maxX = allPts.Max(p => p.X) * visW;
                var maxY = allPts.Max(p => p.Y) * visH;
                vx = minX;
                vy = minY;
                vw = Math.Max(4.0, maxX - minX);
                vh = Math.Max(4.0, maxY - minY);
            }
        }

        if (Math.Abs(item.RotationDegrees) > 0.05 && AnnotationRotationMath.IsRotatableKind(item.Kind))
        {
            var (rx, ry, rw, rh) = AnnotationRotationMath.ComputeRotatedAabb(vx, vy, vw, vh, item.RotationDegrees);
            vx = rx;
            vy = ry;
            vw = rw;
            vh = rh;
        }

        var boxX = Math.Max(0.0, vx - padPt);
        var boxY = Math.Max(0.0, vy - padPt);
        var boxRight = Math.Min(visW, vx + vw + padPt);
        var boxBottom = Math.Min(visH, vy + vh + padPt);
        var paddedNorm = new PdfNormalizedRect(
            boxX / visW,
            boxY / visH,
            Math.Max(4.0, boxRight - boxX) / visW,
            Math.Max(4.0, boxBottom - boxY) / visH);

        var pdfRect = transform.VisualNormalizedRectToPdfRectangle(paddedNorm, minVisualWidthPt: 6.0, minVisualHeightPt: 6.0);

        var subtype = item.Kind switch
        {
            AnnotationToolKind.AddText or AnnotationToolKind.TextBox => "/FreeText",
            AnnotationToolKind.Rectangle or AnnotationToolKind.AreaHighlight => "/Square",
            AnnotationToolKind.Ellipse => "/Circle",
            AnnotationToolKind.Line or AnnotationToolKind.Arrow => "/Line",
            AnnotationToolKind.Ink or AnnotationToolKind.Signature => "/Ink",
            _ => "/Stamp"
        };

        var annot = new PdfDictionary(doc);
        annot.Elements["/Type"] = new PdfName("/Annot");
        annot.Elements["/Subtype"] = new PdfName(subtype);
        annot.Elements["/Rect"] = pdfRect;
        annot.Elements["/C"] = MakeRgbArray(doc, item.ColorArgb);
        annot.Elements["/CA"] = new PdfReal(Math.Clamp(item.Opacity, 0.1, 1.0));
        annot.Elements["/F"] = new PdfInteger(4); // Print flag
        if (!string.IsNullOrWhiteSpace(item.Author))
            annot.Elements["/T"] = new PdfString(item.Author, PdfStringEncoding.Unicode);
        if (!string.IsNullOrWhiteSpace(item.Text))
            annot.Elements["/Contents"] = new PdfString(item.Text, PdfStringEncoding.Unicode);

        var bs = new PdfDictionary(doc);
        bs.Elements["/W"] = new PdfReal(item.Kind == AnnotationToolKind.AddText ? 0.0 : Math.Max(0.5, item.StrokeWidth));
        annot.Elements["/BS"] = bs;

        if (item.Kind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox)
        {
            var r = ((item.ColorArgb >> 16) & 0xFF) / 255.0;
            var g = ((item.ColorArgb >> 8) & 0xFF) / 255.0;
            var b = (item.ColorArgb & 0xFF) / 255.0;
            annot.Elements["/DA"] = new PdfString(
                string.Format(CultureInfo.InvariantCulture, "/Helv {0:F1} Tf {1:F3} {2:F3} {3:F3} rg",
                    Math.Clamp(item.FontSize, AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize), r, g, b));
        }
        else if (item.Kind is AnnotationToolKind.Line or AnnotationToolKind.Arrow && item.Strokes.Count > 0 && item.Strokes[0].Count >= 2)
        {
            var p0 = transform.VisualNormalizedToPdfUserSpace(item.Strokes[0][0].X, item.Strokes[0][0].Y);
            var p1 = transform.VisualNormalizedToPdfUserSpace(item.Strokes[0][^1].X, item.Strokes[0][^1].Y);
            var lArr = new PdfArray(doc);
            lArr.Elements.Add(new PdfReal(p0.PdfX));
            lArr.Elements.Add(new PdfReal(p0.PdfY));
            lArr.Elements.Add(new PdfReal(p1.PdfX));
            lArr.Elements.Add(new PdfReal(p1.PdfY));
            annot.Elements["/L"] = lArr;
            if (item.Kind == AnnotationToolKind.Arrow)
            {
                var le = new PdfArray(doc);
                le.Elements.Add(new PdfName("/None"));
                le.Elements.Add(new PdfName("/OpenArrow"));
                annot.Elements["/LE"] = le;
            }
        }
        else if (item.Kind is AnnotationToolKind.Ink or AnnotationToolKind.Signature && item.Strokes.Count > 0)
        {
            var inkList = new PdfArray(doc);
            foreach (var stroke in item.Strokes)
            {
                if (stroke.Count < 2) continue;
                var strokeArr = new PdfArray(doc);
                foreach (var pt in stroke)
                {
                    var (px, py) = transform.VisualNormalizedToPdfUserSpace(pt.X, pt.Y);
                    strokeArr.Elements.Add(new PdfReal(px));
                    strokeArr.Elements.Add(new PdfReal(py));
                }
                inkList.Elements.Add(strokeArr);
            }
            annot.Elements["/InkList"] = inkList;
        }
        else if (item.Kind == AnnotationToolKind.Image && !string.IsNullOrWhiteSpace(item.ImagePath) && File.Exists(item.ImagePath))
        {
            try
            {
                var imgBytes = File.ReadAllBytes(item.ImagePath);
                var imgStreamDict = new PdfDictionary(doc);
                imgStreamDict.CreateStream(imgBytes);
                doc.Internals.AddObject(imgStreamDict);
                annot.Elements[PdfEditableAnnotationService.WinPdfImageStreamKey] = imgStreamDict.Reference!;
                annot.Elements[PdfEditableAnnotationService.WinPdfImageExtKey] = new PdfString(Path.GetExtension(item.ImagePath));
            }
            catch
            {
            }
        }

        // Embed lossless WinPDF metadata so re-opening restores exact editable state
        annot.Elements[PdfEditableAnnotationService.WinPdfMetaKey] =
            new PdfString(PdfEditableAnnotationService.SerializeMeta(item), PdfStringEncoding.Unicode);

        // Generate crisp /AP /N appearance stream in local visual coordinates
        var formObj = BuildAppearanceForm(doc, transform, pdfRect, (fgfx, _, _) =>
        {
            var state = fgfx.Save();
            fgfx.TranslateTransform(-boxX, -boxY);
            DrawAnnotationVector(fgfx, visW, visH, item);
            fgfx.Restore(state);
        });
        AttachAppearance(doc, annot, formObj);

        AddAnnotationToPage(doc, page, annot);
    }

    private static void AddEditableLinkAnnotation(
        PdfDocument doc,
        PdfPage page,
        PdfPageCoordinateTransform transform,
        AnnotationItem item)
    {
        var visW = transform.VisualWidth;
        var visH = transform.VisualHeight;
        var pdfRect = transform.VisualNormalizedRectToPdfRectangle(item.Bounds, minVisualWidthPt: 12.0, minVisualHeightPt: 12.0);

        var annot = new PdfDictionary(doc);
        annot.Elements["/Type"] = new PdfName("/Annot");
        annot.Elements["/Subtype"] = new PdfName("/Link");
        annot.Elements["/Rect"] = pdfRect;
        var border = new PdfArray(doc);
        border.Elements.Add(new PdfInteger(0));
        border.Elements.Add(new PdfInteger(0));
        border.Elements.Add(new PdfInteger(0));
        annot.Elements["/Border"] = border;
        annot.Elements["/F"] = new PdfInteger(4);

        if (!string.IsNullOrWhiteSpace(item.LinkUrl))
        {
            var action = new PdfDictionary(doc);
            action.Elements["/S"] = new PdfName("/URI");
            action.Elements["/URI"] = new PdfString(item.LinkUrl.Trim());
            annot.Elements["/A"] = action;
        }
        else if (item.LinkPageIndex is int targetIdx && targetIdx >= 0 && targetIdx < doc.PageCount)
        {
            var dest = new PdfArray(doc);
            dest.Elements.Add(doc.Pages[targetIdx].Reference!);
            dest.Elements.Add(new PdfName("/Fit"));
            annot.Elements["/Dest"] = dest;
        }

        annot.Elements[PdfEditableAnnotationService.WinPdfMetaKey] =
            new PdfString(PdfEditableAnnotationService.SerializeMeta(item), PdfStringEncoding.Unicode);

        if (!string.IsNullOrWhiteSpace(item.LinkDisplayText))
        {
            var boxX = item.Bounds.X * visW;
            var boxY = item.Bounds.Y * visH;
            var formObj = BuildAppearanceForm(doc, transform, pdfRect, (fgfx, _, _) =>
            {
                var state = fgfx.Save();
                fgfx.TranslateTransform(-boxX, -boxY);
                DrawLinkDisplayText(fgfx, visW, visH, item);
                fgfx.Restore(state);
            });
            AttachAppearance(doc, annot, formObj);
        }

        AddAnnotationToPage(doc, page, annot);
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
        PdfFormAndCommentService.ApplyFormFieldValues(doc, formFields);
    }

    private static void FlattenFormFields(PdfDocument doc, IReadOnlyList<PdfInteractiveFormField> formFields)
    {
        var font = new XFont("Arial", 10, XFontStyleEx.Regular);
        foreach (var group in formFields.GroupBy(f => f.PageIndex))
        {
            if ((uint)group.Key >= (uint)doc.PageCount) continue;
            var page = doc.Pages[group.Key];
            var transform = new PdfPageCoordinateTransform(page);
            var pageW = transform.VisualWidth;
            var pageH = transform.VisualHeight;

            using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
            var state = gfx.Save();
            transform.ApplyVisualTransform(gfx);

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
                else if (field.Kind == PdfFormFieldKind.RadioButton)
                {
                    if (field.BoolValue)
                    {
                        var diameter = Math.Max(4.0, Math.Min(rect.Width, rect.Height) * 0.54);
                        var cx = rect.X + (rect.Width - diameter) * 0.5;
                        var cy = rect.Y + (rect.Height - diameter) * 0.5;
                        gfx.DrawEllipse(XBrushes.Black, new XRect(cx, cy, diameter, diameter));
                    }
                }
                else if (!string.IsNullOrWhiteSpace(field.TextValue))
                {
                    var tf = new XTextFormatter(gfx);
                    tf.DrawString(field.TextValue, font, XBrushes.Black, new XRect(rect.X + 2, rect.Y + 1, rect.Width - 4, rect.Height - 2));
                }
            }

            gfx.Restore(state);
        }
    }

    private static void AddStickyNoteAnnotation(
        PdfDocument doc,
        PdfPage page,
        PdfPageCoordinateTransform transform,
        PdfNormalizedRect normRect,
        string author,
        string contents,
        uint colorArgb,
        AnnotationItem? sourceItem)
    {
        // PDF 1.7 §12.5.3 / §12.5.6.4: Print (4) | NoZoom (8) | NoRotate (16) = 28
        // Keeps both the sticky-note icon and its popup upright on /Rotate 90/180/270 landscape pages.
        // With NoRotate set, PDF viewers anchor (rect.Left, rect.Top) at the visual top-left point and
        // extend rightward/downward in upright visual space.
        const int StickyNoteFlags = 4 | 8 | 16;
        const double noteSizePt = 20.0;
        var (noteAnchorX, noteAnchorY) = transform.VisualNormalizedToPdfUserSpace(normRect.X, normRect.Y);
        var pdfRect = new PdfRectangle(
            new XPoint(noteAnchorX, noteAnchorY - noteSizePt),
            new XPoint(noteAnchorX + noteSizePt, noteAnchorY));

        var note = new PdfTextAnnotation
        {
            Title = string.IsNullOrWhiteSpace(author) ? Environment.UserName : author,
            Contents = contents,
            Icon = PdfTextAnnotationIcon.Comment,
            Color = ToXColor(colorArgb, 1.0),
            Rectangle = pdfRect
        };
        note.Elements["/F"] = new PdfInteger(StickyNoteFlags);
        if (sourceItem is not null)
        {
            note.Elements[PdfEditableAnnotationService.WinPdfMetaKey] =
                new PdfString(PdfEditableAnnotationService.SerializeMeta(sourceItem), PdfStringEncoding.Unicode);
        }
        page.Annotations.Add(note);

        // Explicitly link an upright /Popup annotation with NoRotate | NoZoom so Chromium/Edge/Acrobat
        // never render the comment popup text rotated 90° on landscape (/Rotate 90/270) pages
        if (note.Reference is not null)
        {
            const double popupW = 180.0;
            const double popupH = 84.0;
            var visW = Math.Max(1.0, transform.VisualWidth);
            var visH = Math.Max(1.0, transform.VisualHeight);
            var iconX = normRect.X * visW;
            var iconY = normRect.Y * visH;
            var popupVisX = iconX + 24.0 + popupW <= visW ? iconX + 24.0 : Math.Max(8.0, iconX - popupW - 6.0);
            var popupVisY = iconY + popupH <= visH ? iconY : Math.Max(8.0, visH - popupH - 8.0);
            var (anchorX, anchorY) = transform.VisualNormalizedToPdfUserSpace(popupVisX / visW, popupVisY / visH);

            var popup = new PdfDictionary(doc);
            popup.Elements["/Type"] = new PdfName("/Annot");
            popup.Elements["/Subtype"] = new PdfName("/Popup");
            popup.Elements["/Rect"] = new PdfRectangle(
                new XPoint(anchorX, anchorY - popupH),
                new XPoint(anchorX + popupW, anchorY));
            popup.Elements["/F"] = new PdfInteger(StickyNoteFlags);
            popup.Elements["/Open"] = new PdfBoolean(false);
            popup.Elements["/Parent"] = note.Reference;
            AddAnnotationToPage(doc, page, popup);
            if (popup.Reference is not null)
                note.Elements["/Popup"] = popup.Reference;
        }
    }

    private static void DrawFlattenedNoteBadge(
        XGraphics gfx,
        double pageW,
        double pageH,
        PdfNormalizedRect normRect,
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

    private static void AddTextMarkupAnnotation(
        PdfDocument doc,
        PdfPage page,
        PdfPageCoordinateTransform transform,
        AnnotationItem item)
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
            var (tl, tr, bl, br) = transform.VisualNormalizedRectToPdfQuadPoints(nr);

            foreach (var pt in new[] { tl, tr, bl, br })
            {
                if (pt.X < minX) minX = pt.X;
                if (pt.X > maxX) maxX = pt.X;
                if (pt.Y < minY) minY = pt.Y;
                if (pt.Y > maxY) maxY = pt.Y;
            }

            // PDF QuadPoints order: top-left, top-right, bottom-left, bottom-right
            quadPoints.Elements.Add(new PdfReal(tl.X));
            quadPoints.Elements.Add(new PdfReal(tl.Y));
            quadPoints.Elements.Add(new PdfReal(tr.X));
            quadPoints.Elements.Add(new PdfReal(tr.Y));
            quadPoints.Elements.Add(new PdfReal(bl.X));
            quadPoints.Elements.Add(new PdfReal(bl.Y));
            quadPoints.Elements.Add(new PdfReal(br.X));
            quadPoints.Elements.Add(new PdfReal(br.Y));
        }

        var annot = new PdfDictionary(doc);
        annot.Elements["/Type"] = new PdfName("/Annot");
        annot.Elements["/Subtype"] = new PdfName(subtype);
        annot.Elements["/Rect"] = new PdfRectangle(new XPoint(minX, minY), new XPoint(maxX, maxY));
        annot.Elements["/QuadPoints"] = quadPoints;
        annot.Elements["/C"] = MakeRgbArray(doc, item.ColorArgb);
        annot.Elements["/CA"] = new PdfReal(item.Kind == AnnotationToolKind.Highlight
            ? Math.Clamp(item.Opacity * 0.55, 0.25, 0.85)
            : Math.Clamp(item.Opacity, 0.4, 1.0));
        annot.Elements["/F"] = new PdfInteger(4); // Print flag
        if (!string.IsNullOrWhiteSpace(item.Author))
            annot.Elements["/T"] = new PdfString(item.Author, PdfStringEncoding.Unicode);
        if (!string.IsNullOrWhiteSpace(item.Text))
            annot.Elements["/Contents"] = new PdfString(item.Text, PdfStringEncoding.Unicode);
        annot.Elements[PdfEditableAnnotationService.WinPdfMetaKey] =
            new PdfString(PdfEditableAnnotationService.SerializeMeta(item), PdfStringEncoding.Unicode);

        AddAnnotationToPage(doc, page, annot);
    }

    private static XRect ComputeVisualAnnotationRect(double pageW, double pageH, AnnotationItem item)
    {
        var minW = item.Kind switch
        {
            AnnotationToolKind.TextBox => 16.0,
            AnnotationToolKind.AddText => 12.0,
            _ => 4.0
        };
        var minH = item.Kind switch
        {
            AnnotationToolKind.TextBox => 14.0,
            AnnotationToolKind.AddText => 12.0,
            _ => 4.0
        };

        return new XRect(
            item.Bounds.X * pageW,
            item.Bounds.Y * pageH,
            Math.Max(minW, item.Bounds.Width * pageW),
            Math.Max(minH, item.Bounds.Height * pageH));
    }

    private static void DrawAnnotationVector(XGraphics gfx, double pageW, double pageH, AnnotationItem item)
    {
        var color = ToXColor(item.ColorArgb, item.Opacity);
        var rect = ComputeVisualAnnotationRect(pageW, pageH, item);

        XGraphicsState? rotState = null;
        if (Math.Abs(item.RotationDegrees) > 0.05 && AnnotationRotationMath.IsRotatableKind(item.Kind))
        {
            var cx = rect.X + rect.Width * 0.5;
            var cy = rect.Y + rect.Height * 0.5;
            rotState = gfx.Save();
            gfx.TranslateTransform(cx, cy);
            gfx.RotateTransform(item.RotationDegrees);
            gfx.TranslateTransform(-cx, -cy);
        }

        try
        {
            DrawAnnotationVectorCore(gfx, pageW, pageH, item, color, rect);
        }
        finally
        {
            if (rotState is not null)
                gfx.Restore(rotState);
        }
    }

    private static void DrawAnnotationVectorCore(XGraphics gfx, double pageW, double pageH, AnnotationItem item, XColor color, XRect rect)
    {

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
                var drawRect = rect;
                var bgFill = XColor.FromArgb((int)Math.Clamp(item.Opacity * 230, 60, 240), 255, 253, 240);
                gfx.DrawRoundedRectangle(new XPen(color, 1.0), new XSolidBrush(bgFill), drawRect, new XSize(3, 3));
                var font = new XFont("Arial", Math.Clamp(item.FontSize, AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize), XFontStyleEx.Regular);
                var padX = Math.Min(4.5, drawRect.Width * 0.12);
                var padY = Math.Min(3.0, drawRect.Height * 0.14);
                var tf = new XTextFormatter(gfx);
                tf.DrawString(item.Text, font, new XSolidBrush(color),
                    new XRect(drawRect.X + padX, drawRect.Y + padY, Math.Max(8, drawRect.Width - padX * 2.0), Math.Max(8, drawRect.Height - padY * 2.0)));
                break;
            }

            case AnnotationToolKind.AddText:
            {
                if (string.IsNullOrWhiteSpace(item.Text)) break;
                var drawRect = rect;
                if (item.BackgroundCoverArgb is uint bgArgb)
                {
                    gfx.DrawRectangle(new XSolidBrush(ToXColor(bgArgb, 1.0)), drawRect);
                }
                var font = new XFont("Arial", Math.Clamp(item.FontSize, AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize), XFontStyleEx.Regular);
                var tf = new XTextFormatter(gfx);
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
        var font = new XFont("Arial", Math.Clamp(item.FontSize, AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize), XFontStyleEx.Underline);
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
