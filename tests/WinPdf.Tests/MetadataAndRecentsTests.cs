using System.Text.Json;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;
using Xunit;

namespace WinPdf.Tests;

public sealed class MetadataAndRecentsTests : IDisposable
{
    private readonly string _tempDir;

    public MetadataAndRecentsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"winpdf_meta_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void GetAppBrand_AndVersionDisplay_UseDynamicAssemblyVersion()
    {
        var version = PdfMetadataHelper.GetAppVersion();
        var display = PdfMetadataHelper.GetAppVersionDisplay();
        var brand = PdfMetadataHelper.GetAppBrand();

        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.Matches(@"^\d+\.\d+\.\d+", version);
        Assert.Equal($"v{version}", display);
        Assert.Equal($"WinPDF {version}", brand);
    }

    [Fact]
    public void CreateBlankDraft_SetsAuthorSubjectKeywords_AndBrandsCreatorAndProducer()
    {
        var draft = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
            Title: "Quarterly Report",
            PaperType: BlankPaperType.Lined,
            PageSize: PdfPaperSizePreset.Letter,
            Landscape: false,
            PageCount: 2,
            Author: "Jane Doe",
            Subject: "Q4 Financial Overview",
            Keywords: "finance, quarterly, report"));

        try
        {
            var expectedBrand = PdfMetadataHelper.GetAppBrand();

            // Verify via PDFium (same engine viewers use)
            using (var session = PdfiumDocumentSession.Open(draft.CacheFilePath))
            {
                Assert.Equal("Quarterly Report", session.Info.Title);
                Assert.Equal("Jane Doe", session.Info.Author);
                Assert.Equal("Q4 Financial Overview", session.Info.Subject);
                Assert.Equal("finance, quarterly, report", session.Info.Keywords);
                Assert.Equal(expectedBrand, session.Info.Creator);
                Assert.Equal(expectedBrand, session.Info.Producer);
                Assert.Equal(2, session.PageCount);
            }

            // Verify via PDFsharp parser as well (confirms xref/structure validity)
            using (var parsed = PdfReader.Open(draft.CacheFilePath, PdfDocumentOpenMode.Import))
            {
                Assert.Equal("Quarterly Report", parsed.Info.Title);
                Assert.Equal("Jane Doe", parsed.Info.Author);
                Assert.Equal("Q4 Financial Overview", parsed.Info.Subject);
                Assert.Equal("finance, quarterly, report", parsed.Info.Keywords);
                Assert.Equal(expectedBrand, parsed.Info.Creator);
                Assert.Equal(expectedBrand, parsed.Info.Producer);
            }
        }
        finally
        {
            PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
        }
    }

    [Fact]
    public void SaveBranded_HandlesLongerProducerBrand_WithValidXrefOffsets()
    {
        var outPath = Path.Combine(_tempDir, "long_brand.pdf");
        const string longBrand = "WinPDF 10.20.30-preview.12345";

        using (var doc = new PdfDocument())
        {
            PdfMetadataHelper.ApplyCreationMetadata(doc, "Long Brand Test", "Tester", "Xref Shift", "xref, test");
            doc.AddPage();
            doc.AddPage();
            PdfMetadataHelper.SaveBranded(doc, outPath, brandOverride: longBrand);
        }

        using (var session = PdfiumDocumentSession.Open(outPath))
        {
            Assert.Equal(2, session.PageCount);
            Assert.Equal(longBrand, session.Info.Producer);
            Assert.Equal("Tester", session.Info.Author);
            Assert.Equal("Xref Shift", session.Info.Subject);
            Assert.Equal("xref, test", session.Info.Keywords);
        }

        using (var parsed = PdfReader.Open(outPath, PdfDocumentOpenMode.Import))
        {
            Assert.Equal(2, parsed.PageCount);
            Assert.Equal(longBrand, parsed.Info.Producer);
        }
    }

    [Fact]
    public async Task AnnotationSave_PreservesMetadata_AndDoesNotDuplicateWinPdfProducer()
    {
        var draft = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
            Title: "Annotated Doc",
            PaperType: BlankPaperType.Blank,
            PageSize: PdfPaperSizePreset.A4,
            Landscape: false,
            PageCount: 1,
            Author: "Alex Smith",
            Subject: "Review Notes",
            Keywords: "notes, review"));

        var savedPath = Path.Combine(_tempDir, "annotated_saved.pdf");

        try
        {
            var note = new AnnotationItem
            {
                PageIndex = 0,
                Kind = AnnotationToolKind.StickyNote,
                Author = "Alex Smith",
                Text = "Check metadata preservation",
                Bounds = new PdfNormalizedRect(0.2, 0.2, 0.05, 0.05)
            };

            await PdfAnnotationSaver.SaveAsync(
                draft.CacheFilePath,
                savedPath,
                [note],
                [],
                [],
                flatten: false);

            var expectedBrand = PdfMetadataHelper.GetAppBrand();
            using var session = PdfiumDocumentSession.Open(savedPath);
            Assert.Equal("Annotated Doc", session.Info.Title);
            Assert.Equal("Alex Smith", session.Info.Author);
            Assert.Equal("Review Notes", session.Info.Subject);
            Assert.Equal("notes, review", session.Info.Keywords);
            Assert.Equal(expectedBrand, session.Info.Creator);
            Assert.Equal(expectedBrand, session.Info.Producer);
            Assert.DoesNotContain("Original:", session.Info.Producer ?? string.Empty);
        }
        finally
        {
            PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
        }
    }

    [Fact]
    public async Task ProtectWithPasswordAsync_KeepsEncryptionValid_AndBrandsCreator()
    {
        var draft = PdfCreatorService.CreateBlankDraft(new CreateBlankPdfOptions(
            Title: "Protected Doc",
            PaperType: BlankPaperType.Blank,
            PageSize: PdfPaperSizePreset.Letter,
            Landscape: false,
            PageCount: 1,
            Author: "Security Author",
            Subject: "Confidential",
            Keywords: "secret"));

        var protectedPath = Path.Combine(_tempDir, "protected.pdf");

        try
        {
            await PdfDocumentEditService.ProtectWithPasswordAsync(
                draft.CacheFilePath,
                protectedPath,
                userPassword: "open123",
                ownerPassword: "owner456");

            Assert.Throws<PdfPasswordRequiredException>(() => PdfiumDocumentSession.Open(protectedPath));

            var expectedBrand = PdfMetadataHelper.GetAppBrand();
            using var session = PdfiumDocumentSession.Open(protectedPath, "open123");
            Assert.Equal("Security Author", session.Info.Author);
            Assert.Equal("Confidential", session.Info.Subject);
            Assert.Equal("secret", session.Info.Keywords);
            Assert.Equal(expectedBrand, session.Info.Creator);
        }
        finally
        {
            PdfCreatorService.TryDeleteDraftFile(draft.CacheFilePath);
        }
    }

    [Fact]
    public void AppSettings_DefaultPdfAuthor_DefaultsToWindowsUserName()
    {
        var settings = new AppSettings();
        Assert.Equal(Environment.UserName, settings.DefaultPdfAuthor);
    }

    [Fact]
    public void RecentFilesStore_PopulatesLiveFileSizeAndLastModified_IncludingLegacyJson()
    {
        var samplePdf = Path.Combine(_tempDir, "sample.pdf");
        var storePath = Path.Combine(_tempDir, "recent.json");

        using (var doc = new PdfDocument())
        {
            doc.AddPage();
            PdfMetadataHelper.SaveBranded(doc, samplePdf);
        }

        var expectedWriteUtc = new DateTime(2026, 5, 15, 10, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(samplePdf, expectedWriteUtc);
        var expectedBytes = new FileInfo(samplePdf).Length;

        // 1. Fresh RecordTo + LoadFrom
        var recorded = RecentFilesStore.RecordTo(samplePdf, pageCount: 1, storePath);
        Assert.Single(recorded);
        Assert.Equal(expectedBytes, recorded[0].FileSizeBytes);
        Assert.NotNull(recorded[0].LastModifiedUtc);
        Assert.Equal(expectedWriteUtc, recorded[0].LastModifiedUtc!.Value.UtcDateTime);
        Assert.Equal(RecentFileEntry.FormatFileSize(expectedBytes), recorded[0].FileSizeDisplay);
        Assert.NotEqual("—", recorded[0].LastModifiedDisplay);
        Assert.Contains("Last modified:", recorded[0].LastModifiedTooltip);

        // 2. Legacy recent.json (without FileSizeBytes / LastModifiedUtc) enriches from disk on load
        var legacyJson = JsonSerializer.Serialize(new[]
        {
            new { FilePath = samplePdf, FileName = "sample.pdf", LastOpenedUtc = DateTimeOffset.UtcNow, PageCount = 1 }
        });
        File.WriteAllText(storePath, legacyJson);

        var loaded = RecentFilesStore.LoadFrom(storePath);
        Assert.Single(loaded);
        Assert.Equal(expectedBytes, loaded[0].FileSizeBytes);
        Assert.NotNull(loaded[0].LastModifiedUtc);
        Assert.Equal(expectedWriteUtc, loaded[0].LastModifiedUtc!.Value.UtcDateTime);
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(2048, "2.0 KB")]
    [InlineData(1_572_864, "1.50 MB")]
    [InlineData(2_147_483_648, "2.00 GB")]
    public void RecentFileEntry_FormatFileSize_FormatsExpectedUnits(long bytes, string expected)
    {
        Assert.Equal(expected, RecentFileEntry.FormatFileSize(bytes));
    }
}
