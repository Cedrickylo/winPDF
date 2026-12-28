using PdfSharp.Drawing;
using PdfSharp.Pdf;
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
}
