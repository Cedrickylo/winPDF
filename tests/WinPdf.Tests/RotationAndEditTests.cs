using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;
using Xunit;

namespace WinPdf.Tests;

public sealed class RotationAndEditTests
{
    private static string MakeRotatedPdf(int rotate)
    {
        var path = Path.Combine(Path.GetTempPath(), $"winpdf_rot_{Guid.NewGuid():N}.pdf");
        using var doc = new PdfDocument();
        var page = doc.AddPage();
        page.Rotate = rotate;
        doc.Save(path);
        return path;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task EditableAnnotations_RoundTripOnRotatedPages(int rotate)
    {
        var src = MakeRotatedPdf(rotate);
        var dst = Path.Combine(Path.GetTempPath(), $"winpdf_rot_out_{Guid.NewGuid():N}.pdf");
        try
        {
            var bounds = new PdfNormalizedRect(0.2, 0.3, 0.3, 0.08);
            var items = new List<AnnotationItem>
            {
                new() { PageIndex = 0, Kind = AnnotationToolKind.AddText, Bounds = bounds, Text = "Hello Rotated", FontSize = 16, ColorArgb = 0xFF141416 },
                new() { PageIndex = 0, Kind = AnnotationToolKind.Rectangle, Bounds = new PdfNormalizedRect(0.5, 0.5, 0.2, 0.1), ColorArgb = 0xFFD93025 },
                new() { PageIndex = 0, Kind = AnnotationToolKind.StickyNote, Bounds = new PdfNormalizedRect(0.7, 0.1, 0.04, 0.04), Text = "note" }
            };
            await PdfAnnotationSaver.SaveAsync(src, dst, items, [], [], flatten: false);

            var loaded = await PdfEditableAnnotationService.LoadEditableAnnotationsAsync(dst);
            Assert.Equal(3, loaded.Items.Count);
            var text = Assert.Single(loaded.Items, i => i.Kind == AnnotationToolKind.AddText);
            Assert.Equal("Hello Rotated", text.Text);
            Assert.Equal(bounds.X, text.Bounds.X, 3);
            Assert.Equal(bounds.Y, text.Bounds.Y, 3);

            var note = Assert.Single(loaded.Items, i => i.Kind == AnnotationToolKind.StickyNote);
            Assert.Equal(0.7, note.Bounds.X, 1);
            Assert.Equal(0.1, note.Bounds.Y, 1);

            using var session = await PdfiumDocumentSession.OpenAsync(dst);
            Assert.NotEmpty(await session.SearchAsync("Hello Rotated"));

            // Rectangle outline must be drawn at its visual location on the displayed (rotated) page
            using var bmp = await session.RenderPageAsync(0, 600, ReadingTheme.Light);
            int redInRegion = 0;
            var x0 = (int)(0.5 * bmp.PixelWidth); var x1 = (int)(0.7 * bmp.PixelWidth) + 6;
            var y0 = (int)(0.5 * bmp.PixelHeight); var y1 = (int)(0.6 * bmp.PixelHeight) + 6;
            for (var y = y0 - 6; y < Math.Min(y1, bmp.PixelHeight); y++)
                for (var x = x0 - 6; x < Math.Min(x1, bmp.PixelWidth); x++)
                {
                    var i = (y * bmp.PixelWidth + x) * 4;
                    if (bmp.Pixels[i + 2] > 180 && bmp.Pixels[i + 1] < 110) redInRegion++;
                }
            Assert.True(redInRegion > 30, $"rotate={rotate} red={redInRegion}");
        }
        finally
        {
            File.Delete(src);
            if (File.Exists(dst)) File.Delete(dst);
        }
    }

    private static PdfDictionary? ResolveDict(PdfItem? item) =>
        item is PdfReference r ? r.Value as PdfDictionary : item as PdfDictionary;

    private static PdfArray? ResolveArray(PdfItem? item) =>
        item is PdfReference r ? r.Value as PdfArray : item as PdfArray;

    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task StickyNote_OnRotatedLandscapePage_SetsNoRotateFlagsAndPrunesPopupOnResave(int rotate)
    {
        var src = MakeRotatedPdf(rotate);
        var dst1 = Path.Combine(Path.GetTempPath(), $"winpdf_note1_{Guid.NewGuid():N}.pdf");
        var dst2 = Path.Combine(Path.GetTempPath(), $"winpdf_note2_{Guid.NewGuid():N}.pdf");
        try
        {
            var items = new List<AnnotationItem>
            {
                new()
                {
                    PageIndex = 0,
                    Kind = AnnotationToolKind.StickyNote,
                    Bounds = new PdfNormalizedRect(0.4, 0.7, 0.03, 0.03),
                    Author = "cedri",
                    Text = "test12"
                }
            };

            await PdfAnnotationSaver.SaveAsync(src, dst1, items, [], [], flatten: false);

            using (var doc = PdfSharp.Pdf.IO.PdfReader.Open(dst1, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import))
            {
                var annots = ResolveArray(doc.Pages[0].Elements["/Annots"]);
                Assert.NotNull(annots);
                var dicts = annots!.Elements.Select(ResolveDict).Where(d => d is not null).ToList();
                var textAnnot = Assert.Single(dicts, d => d!.Elements.GetName("/Subtype") == "/Text")!;
                var popupAnnot = Assert.Single(dicts, d => d!.Elements.GetName("/Subtype") == "/Popup")!;

                Assert.Equal(28, textAnnot.Elements.GetInteger("/F")); // Print | NoZoom | NoRotate
                Assert.Equal(28, popupAnnot.Elements.GetInteger("/F"));
                Assert.NotNull(textAnnot.Elements["/Popup"]);
            }

            // Re-save with replacement and verify no orphaned /Popup remains
            var loaded = await PdfEditableAnnotationService.LoadEditableAnnotationsAsync(dst1);
            var replaceMap = loaded.LoadedAnnotIndicesByPage.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<int>)kv.Value);
            await PdfAnnotationSaver.SaveAsync(dst1, dst2, [], [], [], flatten: false, replaceAnnotIndicesByPage: replaceMap);

            using (var doc2 = PdfSharp.Pdf.IO.PdfReader.Open(dst2, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import))
            {
                var annots2 = ResolveArray(doc2.Pages[0].Elements["/Annots"]);
                var remainingCount = annots2?.Elements.Count ?? 0;
                Assert.Equal(0, remainingCount);
            }
        }
        finally
        {
            File.Delete(src);
            if (File.Exists(dst1)) File.Delete(dst1);
            if (File.Exists(dst2)) File.Delete(dst2);
        }
    }

    [Fact]
    public async Task CompactRotatedTextBox_PreservesCompactSizeWithout96PtInflation()
    {
        var src = MakeRotatedPdf(90); // 792x612 visual landscape
        var dst = Path.Combine(Path.GetTempPath(), $"winpdf_tb_{Guid.NewGuid():N}.pdf");
        try
        {
            // ~46pt x 22pt compact "test" box rotated -20 degrees
            var item = new AnnotationItem
            {
                PageIndex = 0,
                Kind = AnnotationToolKind.TextBox,
                Bounds = new PdfNormalizedRect(0.45, 0.45, 46.0 / 792.0, 22.0 / 612.0),
                Text = "test",
                FontSize = 14,
                ColorArgb = 0xFFD93025,
                RotationDegrees = -20.0
            };

            await PdfAnnotationSaver.SaveAsync(src, dst, [item], [], [], flatten: false);

            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(dst, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            var page = doc.Pages[0];
            var transform = new PdfPageCoordinateTransform(page);
            var annots = ResolveArray(page.Elements["/Annots"]);
            Assert.NotNull(annots);
            var ft = ResolveDict(annots!.Elements[0])!;
            Assert.Equal("/FreeText", ft.Elements.GetName("/Subtype"));

            var rectArr = ResolveArray(ft.Elements["/Rect"])!;
            var pdfRect = new PdfRectangle(
                new XPoint(((PdfReal)rectArr.Elements[0]).Value, ((PdfReal)rectArr.Elements[1]).Value),
                new XPoint(((PdfReal)rectArr.Elements[2]).Value, ((PdfReal)rectArr.Elements[3]).Value));
            var visNorm = transform.PdfRectangleToVisualNormalizedRect(pdfRect);
            var visWidthPt = visNorm.Width * transform.VisualWidth;

            // Rotated 46x22 box AABB is ~51pt + padding (~59pt), definitely NOT inflated to >= 96pt!
            Assert.InRange(visWidthPt, 46.0, 72.0);
        }
        finally
        {
            File.Delete(src);
            if (File.Exists(dst)) File.Delete(dst);
        }
    }
}
