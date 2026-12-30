using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using WinPdf.Core.Models;
using WinPdf.Core.Services;

namespace WinPdf.Core.Annotations;

internal sealed class WinPdfAnnotMetaPayload
{
    public int V { get; set; } = 1;
    public string Id { get; set; } = string.Empty;
    public AnnotationToolKind Kind { get; set; }
    public PdfNormalizedRect Bounds { get; set; }
    public uint ColorArgb { get; set; } = 0xFFFFD400;
    public double StrokeWidth { get; set; } = 2.5;
    public double Opacity { get; set; } = 1.0;
    public double FontSize { get; set; } = 13.0;
    public string Text { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string? LinkUrl { get; set; }
    public int? LinkPageIndex { get; set; }
    public string? LinkDisplayText { get; set; }
    public string? FormMarkSymbol { get; set; }
    public uint? BackgroundCoverArgb { get; set; }
    public double RotationDegrees { get; set; }
    public List<List<NormalizedPoint>>? Strokes { get; set; }
    public List<PdfNormalizedRect>? TextRects { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WinPdfAnnotMetaPayload))]
internal partial class WinPdfAnnotMetaJsonContext : JsonSerializerContext;

public sealed record LoadedEditableAnnotationsResult(
    IReadOnlyList<AnnotationItem> Items,
    IReadOnlyDictionary<int, HashSet<int>> LoadedAnnotIndicesByPage);

/// <summary>
/// Loads saved PDF annotations (both WinPDF-saved rich annotations and standard PDF annotations from
/// Adobe Acrobat, PDFgear, Edge, Chrome, etc.) into editable <see cref="AnnotationItem"/> instances,
/// accurately converting coordinates on rotated and cropped pages.
/// </summary>
public static partial class PdfEditableAnnotationService
{
    internal const string WinPdfMetaKey = "/WinPdfMeta";
    internal const string WinPdfImageStreamKey = "/WinPdfImg";
    internal const string WinPdfImageExtKey = "/WinPdfImgExt";
    internal const string WinPdfSearchTextTagKey = "/WinPdfEditableText";

    [GeneratedRegex(@"\b(\d+(?:\.\d+)?)\s+Tf\b", RegexOptions.CultureInvariant)]
    private static partial Regex DaFontSizeRegex();

    internal static string SerializeMeta(AnnotationItem item)
    {
        var payload = new WinPdfAnnotMetaPayload
        {
            V = 1,
            Id = item.Id,
            Kind = item.Kind,
            Bounds = item.Bounds,
            ColorArgb = item.ColorArgb,
            StrokeWidth = item.StrokeWidth,
            Opacity = item.Opacity,
            FontSize = item.FontSize,
            Text = item.Text,
            Author = item.Author,
            LinkUrl = item.LinkUrl,
            LinkPageIndex = item.LinkPageIndex,
            LinkDisplayText = item.LinkDisplayText,
            FormMarkSymbol = item.FormMarkSymbol,
            BackgroundCoverArgb = item.BackgroundCoverArgb,
            RotationDegrees = item.RotationDegrees,
            Strokes = item.Strokes.Count > 0 ? item.Strokes : null,
            TextRects = item.TextRects.Count > 0 ? item.TextRects : null
        };
        return JsonSerializer.Serialize(payload, WinPdfAnnotMetaJsonContext.Default.WinPdfAnnotMetaPayload);
    }

    public static Task<LoadedEditableAnnotationsResult> LoadEditableAnnotationsAsync(
        string filePath,
        string? password = null,
        ICollection<string>? extractedTempFiles = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var items = new List<AnnotationItem>();
            var indicesByPage = new Dictionary<int, HashSet<int>>();
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return new LoadedEditableAnnotationsResult(items, indicesByPage);

            try
            {
                using var doc = string.IsNullOrEmpty(password)
                    ? PdfReader.Open(filePath, PdfDocumentOpenMode.Import)
                    : PdfReader.Open(filePath, password, PdfDocumentOpenMode.Import);

                var pageRefToIndex = new Dictionary<PdfObject, int>();
                for (var p = 0; p < doc.PageCount; p++)
                    pageRefToIndex[doc.Pages[p]] = p;

                for (var pageIdx = 0; pageIdx < doc.PageCount; pageIdx++)
                {
                    ct.ThrowIfCancellationRequested();
                    var page = doc.Pages[pageIdx];
                    var annots = ResolveArray(page.Elements["/Annots"]);
                    if (annots is null || annots.Elements.Count == 0) continue;

                    var transform = new PdfPageCoordinateTransform(page);
                    for (var aIdx = 0; aIdx < annots.Elements.Count; aIdx++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var dict = ResolveDict(annots.Elements[aIdx]);
                        if (dict is null) continue;

                        var subtype = dict.Elements.GetName("/Subtype");
                        // Skip AcroForm widgets, popup helper bubbles, and file attachments (managed separately)
                        if (subtype is "/Widget" or "/Popup" or "/FileAttachment")
                            continue;

                        var parsed = TryParseWinPdfMeta(dict, pageIdx, aIdx, transform, extractedTempFiles)
                            ?? TryParseStandardPdfAnnotation(dict, subtype, pageIdx, aIdx, transform, pageRefToIndex);

                        if (parsed is null) continue;

                        items.Add(parsed);
                        if (!indicesByPage.TryGetValue(pageIdx, out var set))
                        {
                            set = [];
                            indicesByPage[pageIdx] = set;
                        }
                        set.Add(aIdx);
                    }
                }
            }
            catch
            {
                // Gracefully ignore malformed annotation tables
            }

            return new LoadedEditableAnnotationsResult(items, indicesByPage);
        }, ct);
    }

    private static AnnotationItem? TryParseWinPdfMeta(
        PdfDictionary dict,
        int pageIndex,
        int annotIndex,
        PdfPageCoordinateTransform transform,
        ICollection<string>? extractedTempFiles)
    {
        var rawJson = ReadPdfString(dict.Elements[WinPdfMetaKey]);
        if (string.IsNullOrWhiteSpace(rawJson)) return null;

        try
        {
            var meta = JsonSerializer.Deserialize(rawJson, WinPdfAnnotMetaJsonContext.Default.WinPdfAnnotMetaPayload);
            if (meta is null || meta.Kind == AnnotationToolKind.None) return null;

            string? extractedImagePath = null;
            if (meta.Kind == AnnotationToolKind.Image)
            {
                var imgDict = ResolveDict(dict.Elements[WinPdfImageStreamKey]);
                var bytes = imgDict?.Stream?.UnfilteredValue ?? imgDict?.Stream?.Value;
                if (bytes is { Length: > 0 })
                {
                    var ext = ReadPdfString(dict.Elements[WinPdfImageExtKey]);
                    if (string.IsNullOrWhiteSpace(ext) || !ext.StartsWith('.'))
                        ext = ".png";
                    var dir = PdfCreatorService.DraftCacheDirectory;
                    Directory.CreateDirectory(dir);
                    extractedImagePath = Path.Combine(dir, $"annot_img_{Guid.NewGuid():N}{ext}");
                    File.WriteAllBytes(extractedImagePath, bytes);
                    extractedTempFiles?.Add(extractedImagePath);
                }
            }

            // Use stored visual bounds if valid, otherwise fall back to PDF /Rect transformed to current rotation
            var bounds = meta.Bounds;
            if (bounds.Width <= 0.0001 && bounds.Height <= 0.0001)
            {
                var rect = dict.Elements.GetRectangle("/Rect");
                if (rect is not null && !rect.IsZero)
                    bounds = transform.PdfRectangleToVisualNormalizedRect(rect);
            }

            var item = new AnnotationItem
            {
                Id = string.IsNullOrWhiteSpace(meta.Id) ? Guid.NewGuid().ToString("N") : meta.Id,
                PageIndex = pageIndex,
                Kind = meta.Kind,
                Bounds = bounds,
                ColorArgb = meta.ColorArgb,
                StrokeWidth = meta.StrokeWidth,
                Opacity = meta.Opacity,
                FontSize = meta.FontSize,
                Text = meta.Text ?? string.Empty,
                Author = string.IsNullOrWhiteSpace(meta.Author) ? Environment.UserName : meta.Author,
                ImagePath = extractedImagePath,
                LinkUrl = meta.LinkUrl,
                LinkPageIndex = meta.LinkPageIndex,
                LinkDisplayText = meta.LinkDisplayText,
                FormMarkSymbol = meta.FormMarkSymbol,
                BackgroundCoverArgb = meta.BackgroundCoverArgb,
                RotationDegrees = AnnotationRotationMath.NormalizeAngle(meta.RotationDegrees),
                SourceAnnotIndex = annotIndex,
                IsFromPdf = true,
                IsModified = false
            };

            if (meta.Strokes is not null)
            {
                foreach (var s in meta.Strokes)
                    item.Strokes.Add(s);
            }

            if (meta.TextRects is not null)
            {
                foreach (var r in meta.TextRects)
                    item.TextRects.Add(r);
            }

            return item;
        }
        catch
        {
            return null;
        }
    }

    private static AnnotationItem? TryParseStandardPdfAnnotation(
        PdfDictionary dict,
        string subtype,
        int pageIndex,
        int annotIndex,
        PdfPageCoordinateTransform transform,
        Dictionary<PdfObject, int> pageRefToIndex)
    {
        var rect = dict.Elements.GetRectangle("/Rect");
        if (rect is null || rect.IsZero) return null;

        var normBounds = transform.PdfRectangleToVisualNormalizedRect(rect);
        var colorArgb = ReadColorArgb(dict.Elements["/C"], subtype);
        var opacity = ReadOpacity(dict.Elements["/CA"], 1.0);
        var strokeWidth = ReadStrokeWidth(dict.Elements["/BS"], 2.0);
        var author = ReadPdfString(dict.Elements["/T"]);
        var contents = ReadPdfString(dict.Elements["/Contents"]);

        switch (subtype)
        {
            case "/Text":
                return new AnnotationItem
                {
                    PageIndex = pageIndex,
                    Kind = AnnotationToolKind.StickyNote,
                    Bounds = new PdfNormalizedRect(
                        normBounds.X,
                        normBounds.Y,
                        Math.Max(0.032, normBounds.Width),
                        Math.Max(0.032, normBounds.Height)),
                    ColorArgb = colorArgb,
                    Opacity = opacity,
                    Text = contents,
                    Author = string.IsNullOrWhiteSpace(author) ? Environment.UserName : author,
                    SourceAnnotIndex = annotIndex,
                    IsFromPdf = true
                };

            case "/FreeText":
            {
                var fontSize = ParseFontSizeFromDa(ReadPdfString(dict.Elements["/DA"]), 13.0);
                var hasBorder = strokeWidth > 0.1 && dict.Elements.ContainsKey("/IC");
                return new AnnotationItem
                {
                    PageIndex = pageIndex,
                    Kind = hasBorder ? AnnotationToolKind.TextBox : AnnotationToolKind.AddText,
                    Bounds = normBounds,
                    ColorArgb = colorArgb == 0xFFFFD400 ? 0xFF141416 : colorArgb,
                    Opacity = opacity,
                    FontSize = fontSize,
                    Text = contents,
                    Author = string.IsNullOrWhiteSpace(author) ? Environment.UserName : author,
                    SourceAnnotIndex = annotIndex,
                    IsFromPdf = true
                };
            }

            case "/Highlight":
            case "/Underline":
            case "/StrikeOut":
            {
                var kind = subtype switch
                {
                    "/Underline" => AnnotationToolKind.Underline,
                    "/StrikeOut" => AnnotationToolKind.Strikethrough,
                    _ => AnnotationToolKind.Highlight
                };
                var textRects = ReadQuadPointsRects(dict.Elements["/QuadPoints"], transform);
                if (textRects.Count == 0) textRects.Add(normBounds);
                return new AnnotationItem
                {
                    PageIndex = pageIndex,
                    Kind = kind,
                    Bounds = normBounds,
                    ColorArgb = colorArgb,
                    StrokeWidth = strokeWidth,
                    Opacity = kind == AnnotationToolKind.Highlight ? Math.Clamp(opacity / 0.55, 0.35, 1.0) : opacity,
                    Text = contents,
                    Author = string.IsNullOrWhiteSpace(author) ? Environment.UserName : author,
                    TextRects = textRects,
                    SourceAnnotIndex = annotIndex,
                    IsFromPdf = true
                };
            }

            case "/Square":
                return new AnnotationItem
                {
                    PageIndex = pageIndex,
                    Kind = AnnotationToolKind.Rectangle,
                    Bounds = normBounds,
                    ColorArgb = colorArgb,
                    StrokeWidth = strokeWidth,
                    Opacity = opacity,
                    Text = contents,
                    Author = string.IsNullOrWhiteSpace(author) ? Environment.UserName : author,
                    SourceAnnotIndex = annotIndex,
                    IsFromPdf = true
                };

            case "/Circle":
                return new AnnotationItem
                {
                    PageIndex = pageIndex,
                    Kind = AnnotationToolKind.Ellipse,
                    Bounds = normBounds,
                    ColorArgb = colorArgb,
                    StrokeWidth = strokeWidth,
                    Opacity = opacity,
                    Text = contents,
                    Author = string.IsNullOrWhiteSpace(author) ? Environment.UserName : author,
                    SourceAnnotIndex = annotIndex,
                    IsFromPdf = true
                };

            case "/Line":
            {
                var lineArr = ResolveArray(dict.Elements["/L"]);
                var strokes = new List<List<NormalizedPoint>>();
                if (lineArr is not null && lineArr.Elements.Count >= 4)
                {
                    var x1 = ReadReal(lineArr.Elements[0]);
                    var y1 = ReadReal(lineArr.Elements[1]);
                    var x2 = ReadReal(lineArr.Elements[2]);
                    var y2 = ReadReal(lineArr.Elements[3]);
                    var p1 = transform.PdfUserSpaceToVisualNormalized(x1, y1);
                    var p2 = transform.PdfUserSpaceToVisualNormalized(x2, y2);
                    strokes.Add([new NormalizedPoint(p1.Vx, p1.Vy), new NormalizedPoint(p2.Vx, p2.Vy)]);
                }
                else
                {
                    strokes.Add([
                        new NormalizedPoint(normBounds.X, normBounds.Y),
                        new NormalizedPoint(normBounds.X + normBounds.Width, normBounds.Y + normBounds.Height)
                    ]);
                }

                var isArrow = false;
                var le = ResolveArray(dict.Elements["/LE"]);
                if (le is not null)
                {
                    foreach (var el in le.Elements)
                    {
                        var nm = (el as PdfName)?.Value ?? string.Empty;
                        if (nm.Contains("Arrow", StringComparison.OrdinalIgnoreCase))
                        {
                            isArrow = true;
                            break;
                        }
                    }
                }

                return new AnnotationItem
                {
                    PageIndex = pageIndex,
                    Kind = isArrow ? AnnotationToolKind.Arrow : AnnotationToolKind.Line,
                    Bounds = normBounds,
                    ColorArgb = colorArgb,
                    StrokeWidth = strokeWidth,
                    Opacity = opacity,
                    Strokes = strokes,
                    Text = contents,
                    Author = string.IsNullOrWhiteSpace(author) ? Environment.UserName : author,
                    SourceAnnotIndex = annotIndex,
                    IsFromPdf = true
                };
            }

            case "/Ink":
            {
                var inkList = ResolveArray(dict.Elements["/InkList"]);
                var strokes = new List<List<NormalizedPoint>>();
                if (inkList is not null)
                {
                    foreach (var pathEl in inkList.Elements)
                    {
                        var coords = ResolveArray(pathEl);
                        if (coords is null || coords.Elements.Count < 4) continue;
                        var stroke = new List<NormalizedPoint>(coords.Elements.Count / 2);
                        for (var i = 0; i + 1 < coords.Elements.Count; i += 2)
                        {
                            var px = ReadReal(coords.Elements[i]);
                            var py = ReadReal(coords.Elements[i + 1]);
                            var (vx, vy) = transform.PdfUserSpaceToVisualNormalized(px, py);
                            stroke.Add(new NormalizedPoint(Math.Clamp(vx, 0, 1), Math.Clamp(vy, 0, 1)));
                        }
                        if (stroke.Count >= 2)
                            strokes.Add(stroke);
                    }
                }

                if (strokes.Count == 0) return null;
                return new AnnotationItem
                {
                    PageIndex = pageIndex,
                    Kind = AnnotationToolKind.Ink,
                    Bounds = normBounds,
                    ColorArgb = colorArgb,
                    StrokeWidth = strokeWidth,
                    Opacity = opacity,
                    Strokes = strokes,
                    Text = contents,
                    Author = string.IsNullOrWhiteSpace(author) ? Environment.UserName : author,
                    SourceAnnotIndex = annotIndex,
                    IsFromPdf = true
                };
            }

            case "/Stamp":
            {
                var stampName = !string.IsNullOrWhiteSpace(contents)
                    ? contents
                    : dict.Elements.GetName("/Name").TrimStart('/');
                if (string.IsNullOrWhiteSpace(stampName)) stampName = "APPROVED";
                return new AnnotationItem
                {
                    PageIndex = pageIndex,
                    Kind = AnnotationToolKind.Stamp,
                    Bounds = normBounds,
                    ColorArgb = colorArgb == 0xFFFFD400 ? 0xFF1E7E34 : colorArgb,
                    Opacity = opacity,
                    Text = stampName.ToUpperInvariant(),
                    Author = string.IsNullOrWhiteSpace(author) ? Environment.UserName : author,
                    SourceAnnotIndex = annotIndex,
                    IsFromPdf = true
                };
            }

            case "/Link":
            {
                string? url = null;
                int? targetPage = null;

                var action = ResolveDict(dict.Elements["/A"]);
                if (action is not null)
                {
                    var s = action.Elements.GetName("/S");
                    if (s == "/URI")
                        url = ReadPdfString(action.Elements["/URI"]);
                    else if (s == "/GoTo")
                        targetPage = ResolveDestPageIndex(action.Elements["/D"], pageRefToIndex);
                }
                else if (dict.Elements.ContainsKey("/Dest"))
                {
                    targetPage = ResolveDestPageIndex(dict.Elements["/Dest"], pageRefToIndex);
                }

                if (string.IsNullOrWhiteSpace(url) && !targetPage.HasValue)
                    return null;

                return new AnnotationItem
                {
                    PageIndex = pageIndex,
                    Kind = AnnotationToolKind.Link,
                    Bounds = normBounds,
                    ColorArgb = 0xFF0066CC,
                    LinkUrl = url,
                    LinkPageIndex = targetPage,
                    Text = !string.IsNullOrWhiteSpace(url) ? url : $"Page {targetPage!.Value + 1}",
                    SourceAnnotIndex = annotIndex,
                    IsFromPdf = true
                };
            }

            default:
                return null;
        }
    }

    private static int? ResolveDestPageIndex(PdfItem? destItem, Dictionary<PdfObject, int> pageRefToIndex)
    {
        var arr = ResolveArray(destItem);
        if (arr is null || arr.Elements.Count == 0) return null;
        var first = arr.Elements[0];
        if (first is PdfReference r && r.Value is PdfObject obj && pageRefToIndex.TryGetValue(obj, out var idx))
            return idx;
        if (first is PdfInteger pi && pi.Value >= 0)
            return pi.Value;
        return null;
    }

    private static List<PdfNormalizedRect> ReadQuadPointsRects(PdfItem? item, PdfPageCoordinateTransform transform)
    {
        var list = new List<PdfNormalizedRect>();
        var arr = ResolveArray(item);
        if (arr is null || arr.Elements.Count < 8) return list;

        for (var i = 0; i + 7 < arr.Elements.Count; i += 8)
        {
            double minX = 1.0, minY = 1.0, maxX = 0.0, maxY = 0.0;
            for (var k = 0; k < 8; k += 2)
            {
                var px = ReadReal(arr.Elements[i + k]);
                var py = ReadReal(arr.Elements[i + k + 1]);
                var (vx, vy) = transform.PdfUserSpaceToVisualNormalized(px, py);
                if (vx < minX) minX = vx;
                if (vx > maxX) maxX = vx;
                if (vy < minY) minY = vy;
                if (vy > maxY) maxY = vy;
            }
            minX = Math.Clamp(minX, 0, 1);
            minY = Math.Clamp(minY, 0, 1);
            maxX = Math.Clamp(maxX, 0, 1);
            maxY = Math.Clamp(maxY, 0, 1);
            if (maxX - minX > 0.001 && maxY - minY > 0.001)
                list.Add(new PdfNormalizedRect(minX, minY, maxX - minX, maxY - minY));
        }
        return list;
    }

    private static uint ReadColorArgb(PdfItem? item, string subtype)
    {
        var arr = ResolveArray(item);
        if (arr is not null && arr.Elements.Count >= 3)
        {
            var r = (byte)Math.Clamp(Math.Round(ReadReal(arr.Elements[0]) * 255.0), 0, 255);
            var g = (byte)Math.Clamp(Math.Round(ReadReal(arr.Elements[1]) * 255.0), 0, 255);
            var b = (byte)Math.Clamp(Math.Round(ReadReal(arr.Elements[2]) * 255.0), 0, 255);
            return (0xFFu << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
        }
        if (arr is not null && arr.Elements.Count == 1)
        {
            var gray = (byte)Math.Clamp(Math.Round(ReadReal(arr.Elements[0]) * 255.0), 0, 255);
            return (0xFFu << 24) | ((uint)gray << 16) | ((uint)gray << 8) | gray;
        }
        return subtype is "/Highlight" or "/Text" ? 0xFFFFD400 : 0xFFD93025;
    }

    private static double ReadOpacity(PdfItem? item, double fallback)
    {
        if (item is PdfReference r) item = r.Value;
        return item switch
        {
            PdfReal pr => Math.Clamp(pr.Value, 0.1, 1.0),
            PdfInteger pi => Math.Clamp(pi.Value, 0.1, 1.0),
            _ => fallback
        };
    }

    private static double ReadStrokeWidth(PdfItem? bsItem, double fallback)
    {
        var bs = ResolveDict(bsItem);
        if (bs is null || !bs.Elements.ContainsKey("/W")) return fallback;
        var w = ReadReal(bs.Elements["/W"]);
        return w >= 0 ? Math.Clamp(w, AnnotationLimits.MinStrokeWidth, AnnotationLimits.MaxStrokeWidth) : fallback;
    }

    private static double ParseFontSizeFromDa(string da, double fallback)
    {
        if (string.IsNullOrWhiteSpace(da)) return fallback;
        var m = DaFontSizeRegex().Match(da);
        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sz) &&
            sz >= AnnotationLimits.MinFontSize && sz <= AnnotationLimits.MaxFontSize)
            return sz;
        return fallback;
    }

    private static double ReadReal(PdfItem? item)
    {
        if (item is PdfReference r) item = r.Value;
        return item switch
        {
            PdfReal pr => pr.Value,
            PdfInteger pi => pi.Value,
            _ => 0.0
        };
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

    internal static PdfDictionary? ResolveDict(PdfItem? item) =>
        item is PdfReference r ? r.Value as PdfDictionary : item as PdfDictionary;

    internal static PdfArray? ResolveArray(PdfItem? item) =>
        item is PdfReference r ? r.Value as PdfArray : item as PdfArray;
}
