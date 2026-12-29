using System.Text;
using System.Text.Json;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;
using Xunit;

namespace WinPdf.Tests;

public sealed class QaAuditFixesTests
{
    static QaAuditFixesTests()
    {
        GlobalFontSettings.UseWindowsFontsUnderWindows = true;
    }

    private static string CreateTempPdf(int pages = 1, Action<PdfDocument>? customize = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"winpdf_qa_{Guid.NewGuid():N}.pdf");
        using var doc = new PdfDocument();
        var font = new XFont("Arial", 14, XFontStyleEx.Regular);
        for (var i = 0; i < pages; i++)
        {
            var page = doc.AddPage();
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawString($"Page {i + 1} content", font, XBrushes.DarkBlue, new XPoint(72, 100));
        }
        customize?.Invoke(doc);
        doc.Save(path);
        return path;
    }

    // [REND-01] Zero / negative / NaN / Infinity page dimension clamping
    [Theory]
    [InlineData(0f, 0f, 612f, 792f)]
    [InlineData(-100f, -50f, 612f, 792f)]
    [InlineData(float.NaN, 500f, 612f, 500f)]
    [InlineData(400f, float.PositiveInfinity, 400f, 792f)]
    [InlineData(0.25f, 0.5f, 1f, 1f)]
    [InlineData(595f, 842f, 595f, 842f)]
    public void SanitizePageDimensions_ClampsInvalidAndTinyValues(float inW, float inH, float expW, float expH)
    {
        var (w, h) = PdfiumDocumentSession.SanitizePageDimensions(inW, inH);
        Assert.Equal(expW, w);
        Assert.Equal(expH, h);
    }

    // [INT-01] Circular bookmark cycle guard, depth cap, and out-of-bounds page index validation
    [Fact]
    public void TraverseBookmarks_StopsOnSiblingAndAncestorCycles_CapsDepth_AndBoundsPageIndices()
    {
        // Graph:
        // Root (0) -> Node 1 (valid page 2) -> sibling Node 2 (out-of-bounds page 99) -> sibling cycle back to Node 1!
        // Node 1 -> child Node 3 (negative page -1) -> child cycle back to Node 1!
        var firstChild = new Dictionary<IntPtr, IntPtr>
        {
            [IntPtr.Zero] = new IntPtr(1),
            [new IntPtr(1)] = new IntPtr(3),
            [new IntPtr(3)] = new IntPtr(1) // ancestor cycle
        };
        var nextSibling = new Dictionary<IntPtr, IntPtr>
        {
            [new IntPtr(1)] = new IntPtr(2),
            [new IntPtr(2)] = new IntPtr(1) // sibling cycle
        };
        var pageTargets = new Dictionary<IntPtr, int?>
        {
            [new IntPtr(1)] = 2,
            [new IntPtr(2)] = 99, // >= pageCount (5) -> must become null
            [new IntPtr(3)] = -1  // < 0 -> must become null
        };

        var visited = new HashSet<IntPtr>();
        var nodes = PdfiumDocumentSession.TraverseBookmarks(
            IntPtr.Zero,
            pageCount: 5,
            p => firstChild.GetValueOrDefault(p, IntPtr.Zero),
            n => nextSibling.GetValueOrDefault(n, IntPtr.Zero),
            n => $"Bookmark {n}",
            n => pageTargets.GetValueOrDefault(n),
            visited,
            depth: 0);

        Assert.Equal(2, nodes.Count);
        Assert.Equal(2, nodes[0].PageIndex);
        Assert.Null(nodes[1].PageIndex);
        Assert.Single(nodes[0].Children);
        Assert.Null(nodes[0].Children[0].PageIndex);
        Assert.Empty(nodes[0].Children[0].Children);

        // Deep chain exceeding MaxBookmarkDepth (64) must terminate cleanly at cap
        var deepVisited = new HashSet<IntPtr>();
        var deepNodes = PdfiumDocumentSession.TraverseBookmarks(
            IntPtr.Zero,
            pageCount: 10,
            p => new IntPtr(p.ToInt64() + 1),
            _ => IntPtr.Zero,
            n => $"Level {n}",
            _ => 0,
            deepVisited,
            depth: 0,
            maxDepth: 64);

        var depthCount = 0;
        var cursor = deepNodes;
        while (cursor.Count > 0)
        {
            depthCount++;
            cursor = cursor[0].Children;
        }
        Assert.Equal(64, depthCount);
    }

    // [SEC-03] Magic-header %PDF- sniffing & 0-byte / non-PDF / corrupt rejection
    [Fact]
    public void Open_RejectsZeroByte_NonPdf_AndCorruptFiles_WithCleanExceptions()
    {
        var emptyPath = Path.Combine(Path.GetTempPath(), $"winpdf_empty_{Guid.NewGuid():N}.pdf");
        var nonPdfPath = Path.Combine(Path.GetTempPath(), $"winpdf_text_{Guid.NewGuid():N}.pdf");
        var corruptPath = Path.Combine(Path.GetTempPath(), $"winpdf_corrupt_{Guid.NewGuid():N}.pdf");
        try
        {
            File.WriteAllBytes(emptyPath, []);
            File.WriteAllText(nonPdfPath, "This is plain text, not a PDF file at all.");
            File.WriteAllText(corruptPath, "%PDF-1.7\n%truncated garbage without xref or pages");

            var exEmpty = Assert.Throws<InvalidDataException>(() => PdfiumDocumentSession.Open(emptyPath));
            Assert.Contains("empty", exEmpty.Message, StringComparison.OrdinalIgnoreCase);

            var exNonPdf = Assert.Throws<InvalidDataException>(() => PdfiumDocumentSession.Open(nonPdfPath));
            Assert.Contains("%PDF-", exNonPdf.Message, StringComparison.OrdinalIgnoreCase);

            var exCorrupt = Assert.ThrowsAny<Exception>(() => PdfiumDocumentSession.Open(corruptPath));
            Assert.DoesNotContain("PDFium error 3", exCorrupt.Message);

            // Header appearing within first 1024 bytes (e.g. offset 20) passes header check per PDF spec
            var offsetHeader = new byte[64];
            Array.Fill(offsetHeader, (byte)' ');
            Encoding.ASCII.GetBytes("%PDF-1.7").CopyTo(offsetHeader, 20);
            PdfiumDocumentSession.ValidatePdfHeaderBytes(offsetHeader, offsetHeader.Length, "offset.pdf");
        }
        finally
        {
            try { File.Delete(emptyPath); } catch { }
            try { File.Delete(nonPdfPath); } catch { }
            try { File.Delete(corruptPath); } catch { }
        }
    }

    // [SEC-02] Permission bit parsing & live session permissions
    [Fact]
    public void PdfDocumentPermissions_ParsesAllPdfSpecBitsAccurately()
    {
        var all = PdfDocumentPermissions.All;
        Assert.True(all.CanPrint);
        Assert.True(all.CanModify);
        Assert.True(all.CanCopyOrExtract);
        Assert.True(all.CanAnnotateOrFillForms);
        Assert.True(all.CanAssemble);
        Assert.False(all.HasAnyRestriction);

        var none = new PdfDocumentPermissions(0u);
        Assert.False(none.CanPrint);
        Assert.False(none.CanModify);
        Assert.False(none.CanCopyOrExtract);
        Assert.False(none.CanAnnotateOrFillForms);
        Assert.False(none.CanAssemble);
        Assert.True(none.HasAnyRestriction);

        var printAndFillOnly = new PdfDocumentPermissions(
            PdfDocumentPermissions.FlagPrint | PdfDocumentPermissions.FlagFillForms);
        Assert.True(printAndFillOnly.CanPrint);
        Assert.True(printAndFillOnly.CanAnnotateOrFillForms);
        Assert.False(printAndFillOnly.CanModify);
        Assert.False(printAndFillOnly.CanCopyOrExtract);
        Assert.False(printAndFillOnly.CanAssemble);

        var assembleOnly = new PdfDocumentPermissions(PdfDocumentPermissions.FlagAssemble);
        Assert.True(assembleOnly.CanAssemble);
        Assert.False(assembleOnly.CanModify);

        // Verify live unencrypted PDF grants full permissions & reads FileVersion
        var pdfPath = CreateTempPdf(1);
        try
        {
            using var session = PdfiumDocumentSession.Open(pdfPath);
            Assert.True(session.Permissions.CanPrint);
            Assert.True(session.Permissions.CanModify);
            Assert.True(session.Permissions.CanCopyOrExtract);
            Assert.True(session.Permissions.CanAnnotateOrFillForms);
            Assert.True(session.Permissions.CanAssemble);
            Assert.True(session.Info.FileVersion >= 14);
        }
        finally
        {
            try { File.Delete(pdfPath); } catch { }
        }
    }

    // [SEC-04] & [INT-06] Digital signature (/Sig / /ByteRange), Tagged PDF, and PDF/A detection
    [Fact]
    public void InspectCompliance_DetectsDigitalSignatures_TaggedPdf_AndPdfAMetadata()
    {
        var unsignedPath = CreateTempPdf(1);
        var signedPath = CreateTempPdf(1, doc =>
        {
            var sigVal = new PdfDictionary(doc);
            sigVal.Elements["/Type"] = new PdfName("/Sig");
            var byteRange = new PdfArray(doc);
            byteRange.Elements.Add(new PdfInteger(0));
            byteRange.Elements.Add(new PdfInteger(100));
            byteRange.Elements.Add(new PdfInteger(200));
            byteRange.Elements.Add(new PdfInteger(300));
            sigVal.Elements["/ByteRange"] = byteRange;
            doc.Internals.AddObject(sigVal);

            var sigField = new PdfDictionary(doc);
            sigField.Elements["/FT"] = new PdfName("/Sig");
            sigField.Elements["/T"] = new PdfString("Signature1");
            sigField.Elements["/V"] = sigVal.Reference!;
            doc.Internals.AddObject(sigField);

            var fields = new PdfArray(doc);
            fields.Elements.Add(sigField.Reference!);
            var acro = new PdfDictionary(doc);
            acro.Elements["/Fields"] = fields;
            doc.Internals.Catalog.Elements["/AcroForm"] = acro;
        });
        var taggedPdfAPath = CreateTempPdf(1, doc =>
        {
            var structTree = new PdfDictionary(doc);
            structTree.Elements["/Type"] = new PdfName("/StructTreeRoot");
            doc.Internals.AddObject(structTree);
            doc.Internals.Catalog.Elements["/StructTreeRoot"] = structTree.Reference!;

            var xmp = "<?xpacket begin=''?><rdf:RDF xmlns:pdfaid='http://www.aiim.org/pdfa/ns/id/'><rdf:Description><pdfaid:part>2</pdfaid:part><pdfaid:conformance>B</pdfaid:conformance></rdf:Description></rdf:RDF>";
            var meta = new PdfDictionary(doc);
            meta.Elements["/Type"] = new PdfName("/Metadata");
            meta.Elements["/Subtype"] = new PdfName("/XML");
            meta.CreateStream(Encoding.UTF8.GetBytes(xmp));
            doc.Internals.AddObject(meta);
            doc.Internals.Catalog.Elements["/Metadata"] = meta.Reference!;
        });

        try
        {
            Assert.False(PdfAnnotationSaver.HasDigitalSignatures(unsignedPath));
            var unsignedCompliance = PdfAnnotationSaver.InspectCompliance(unsignedPath);
            Assert.False(unsignedCompliance.HasDigitalSignatures);
            Assert.False(unsignedCompliance.IsTaggedPdf);
            Assert.False(unsignedCompliance.IsPdfA);

            Assert.True(PdfAnnotationSaver.HasDigitalSignatures(signedPath));

            var taggedCompliance = PdfAnnotationSaver.InspectCompliance(taggedPdfAPath);
            Assert.False(taggedCompliance.HasDigitalSignatures);
            Assert.True(taggedCompliance.IsTaggedPdf);
            Assert.True(taggedCompliance.IsPdfA);
            Assert.Equal("PDF/A-2b", taggedCompliance.PdfAConformance);
        }
        finally
        {
            try { File.Delete(unsignedPath); } catch { }
            try { File.Delete(signedPath); } catch { }
            try { File.Delete(taggedPdfAPath); } catch { }
        }
    }

    // [SEC-06] DPAPI RecoveryStore encryption round-trip + legacy unencrypted fallback
    [Fact]
    public void RecoveryStore_EncryptsManifestWithDpapi_AndReadsLegacyUnencryptedFallback()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"winpdf_rec_sec_{Guid.NewGuid():N}");
        var pdfPath = CreateTempPdf(1);
        try
        {
            var recId = "dpapi_test_1";
            var manifest = new RecoveryManifest
            {
                RecoveryId = recId,
                DisplayTitle = "Confidential Tax Return.pdf",
                OriginalFilePath = pdfPath,
                PageCount = 1,
                CurrentPageNumber = 1,
                FormFieldValues =
                [
                    new RecoveryFormFieldValue
                    {
                        Name = "SSN",
                        Kind = PdfFormFieldKind.Text,
                        TextValue = "SECRET-SENSITIVE-VALUE-999"
                    }
                ]
            };

            RecoveryStore.SaveSnapshot(manifest, pdfPath, forceCopyBasePdf: true, rootDir: tempRoot);

            var diskManifestPath = Path.Combine(tempRoot, recId, "manifest.json");
            Assert.True(File.Exists(diskManifestPath));
            var rawOnDisk = File.ReadAllText(diskManifestPath, Encoding.UTF8);
            Assert.StartsWith("WINPDF_DPAPI_V1:", rawOnDisk);
            Assert.DoesNotContain("SECRET-SENSITIVE-VALUE-999", rawOnDisk);
            Assert.DoesNotContain("Confidential Tax Return", rawOnDisk);

            // Round-trip decryption via LoadRecoverableEntries
            var loaded = RecoveryStore.LoadRecoverableEntries(ignoreActiveProcessCheck: true, rootDir: tempRoot);
            var entry = Assert.Single(loaded);
            Assert.Equal(recId, entry.RecoveryId);
            Assert.Equal("Confidential Tax Return.pdf", entry.DisplayTitle);
            Assert.Single(entry.Manifest.FormFieldValues);
            Assert.Equal("SECRET-SENSITIVE-VALUE-999", entry.Manifest.FormFieldValues[0].TextValue);

            // Legacy unencrypted plaintext JSON fallback
            var legacyId = "legacy_plain_1";
            var legacyDir = Path.Combine(tempRoot, legacyId);
            Directory.CreateDirectory(legacyDir);
            File.Copy(pdfPath, Path.Combine(legacyDir, "base.pdf"));
            var legacyManifest = new RecoveryManifest
            {
                RecoveryId = legacyId,
                DisplayTitle = "LegacyPlain.pdf",
                PageCount = 1,
                CurrentPageNumber = 1,
                CreatedUtc = DateTimeOffset.UtcNow,
                LastUpdatedUtc = DateTimeOffset.UtcNow
            };
            File.WriteAllText(
                Path.Combine(legacyDir, "manifest.json"),
                JsonSerializer.Serialize(legacyManifest),
                Encoding.UTF8);

            var allLoaded = RecoveryStore.LoadRecoverableEntries(ignoreActiveProcessCheck: true, rootDir: tempRoot);
            Assert.Equal(2, allLoaded.Count);
            Assert.Contains(allLoaded, e => e.RecoveryId == legacyId && e.DisplayTitle == "LegacyPlain.pdf");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
            try { File.Delete(pdfPath); } catch { }
        }
    }

    // [EXP-02] Image export collision avoidance & DPI clamping
    [Fact]
    public async Task ConvertPdfToImages_AvoidsOverwritingExistingFiles_AndClampsDpi()
    {
        var outDir = Path.Combine(Path.GetTempPath(), $"winpdf_imgexp_{Guid.NewGuid():N}");
        var pdfPath = CreateTempPdf(1);
        try
        {
            var firstRun = await PdfExportService.ConvertPdfToImagesAsync(
                pdfPath, outDir, "report", PdfImageExportFormat.Png, dpi: 1); // extreme low DPI clamped to >= 36
            var firstFile = Assert.Single(firstRun);
            Assert.Equal("report_page1.png", Path.GetFileName(firstFile));
            var originalBytes = await File.ReadAllBytesAsync(firstFile);

            // Second export to the same directory must NOT overwrite report_page1.png
            var secondRun = await PdfExportService.ConvertPdfToImagesAsync(
                pdfPath, outDir, "report", PdfImageExportFormat.Png, dpi: 9999); // extreme high DPI clamped to <= 600
            var secondFile = Assert.Single(secondRun);
            Assert.Equal("report_page1 (2).png", Path.GetFileName(secondFile));
            Assert.True(File.Exists(firstFile));
            Assert.True(File.Exists(secondFile));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(firstFile));
        }
        finally
        {
            try { if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true); } catch { }
            try { File.Delete(pdfPath); } catch { }
        }
    }

    // [EXP-04] Print page-range parsing, scaling dimensions, and grayscale rendering
    [Fact]
    public void PdfPrintOptionsHelper_ParsesRanges_RejectsInvalid_AndComputesScaling()
    {
        Assert.True(PdfPrintOptionsHelper.TryResolvePageRange("1, 3, 5-8", 10, out var pages, out var err));
        Assert.Null(err);
        Assert.Equal([0, 2, 4, 5, 6, 7], pages);

        Assert.True(PdfPrintOptionsHelper.TryResolvePageRange("", 4, out var allPages, out _));
        Assert.Equal([0, 1, 2, 3], allPages);

        Assert.False(PdfPrintOptionsHelper.TryResolvePageRange("0", 5, out _, out var zeroErr));
        Assert.NotNull(zeroErr);

        Assert.False(PdfPrintOptionsHelper.TryResolvePageRange("1, 99", 5, out _, out var oobErr));
        Assert.NotNull(oobErr);

        Assert.False(PdfPrintOptionsHelper.TryResolvePageRange("abc", 5, out _, out var fmtErr));
        Assert.NotNull(fmtErr);

        // Actual size: 612x792 pt -> 816x1056 DIP regardless of smaller printable area
        var (actW, actH) = PdfPrintOptionsHelper.ComputeScaledPageDimensions(612, 792, 400, 500, PdfPrintScalingMode.ActualSize);
        Assert.Equal(816.0, actW, precision: 1);
        Assert.Equal(1056.0, actH, precision: 1);

        // ShrinkToFit: small page stays at actual size (doesn't upscale), large page shrinks to fit
        var (smallW, smallH) = PdfPrintOptionsHelper.ComputeScaledPageDimensions(144, 144, 800, 1000, PdfPrintScalingMode.ShrinkToFit);
        Assert.Equal(192.0, smallW, precision: 1);
        Assert.Equal(192.0, smallH, precision: 1);

        var (shrunkW, shrunkH) = PdfPrintOptionsHelper.ComputeScaledPageDimensions(612, 792, 408, 528, PdfPrintScalingMode.ShrinkToFit);
        Assert.Equal(408.0, shrunkW, precision: 1);
        Assert.Equal(528.0, shrunkH, precision: 1);

        // Verify grayscale rendering flag produces pure monochrome pixels (B == G == R)
        var pdfPath = CreateTempPdf(1);
        try
        {
            using var session = PdfiumDocumentSession.Open(pdfPath);
            using var gray = session.RenderPage(0, 300, ReadingTheme.Light, 0, grayscale: true);
            for (var i = 0; i + 3 < gray.Pixels.Length; i += 4)
            {
                Assert.Equal(gray.Pixels[i], gray.Pixels[i + 1]);
                Assert.Equal(gray.Pixels[i + 1], gray.Pixels[i + 2]);
            }
        }
        finally
        {
            try { File.Delete(pdfPath); } catch { }
        }
    }

    // [INT-05] Executable attachment launch denylist
    [Theory]
    [InlineData("setup.exe", true)]
    [InlineData("script.PS1", true)]
    [InlineData("payload.bat", true)]
    [InlineData("macro.vbs", true)]
    [InlineData("sneaky.exe .", true)]
    [InlineData("shortcut.lnk", true)]
    [InlineData("shell.sh", true)]
    [InlineData("invoice.pdf", false)]
    [InlineData("notes.txt", false)]
    [InlineData("photo.png", false)]
    public void AttachmentSecurityHelper_BlocksExecutableExtensions(string fileName, bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, AttachmentSecurityHelper.IsDangerousAttachment(fileName));
    }

    // [REND-04] Text sanitization: strip control chars, NFC normalize, preserve RTL/CJK, detect corrupt ToUnicode
    [Fact]
    public void PdfTextSanitizer_CleansControlChars_NormalizesNfc_PreservesRtlAndCjk_AndFlagsCorruptMaps()
    {
        // Control garbage + NFD combining accent -> clean NFC
        var raw = "Cafe\u0301\0\u0007\u001B 日本語 مرحبا";
        var clean = PdfTextSanitizer.Sanitize(raw, preserveLineBreaks: false, out var suspect);
        Assert.False(suspect);
        Assert.Equal("Caf\u00E9 日本語 مرحبا", clean);

        // Corrupt ToUnicode (high ratio of U+FFFD and Private Use Area U+E001)
        var garbled = "\uFFFD\uE001\uE002\uE003abc";
        _ = PdfTextSanitizer.Sanitize(garbled, preserveLineBreaks: false, out var isCorrupt);
        Assert.True(isCorrupt);
    }

    // [INT-04] Explicit /AP /N appearance streams generated for AcroForm fields on save
    [Fact]
    public void ApplyFormFieldValues_GeneratesExplicitNormalAppearanceStreams()
    {
        var srcPath = CreateTempPdf(1, doc =>
        {
            var page = doc.Pages[0];
            page.Rotate = 90;

            var textWidget = new PdfDictionary(doc);
            textWidget.Elements["/Type"] = new PdfName("/Annot");
            textWidget.Elements["/Subtype"] = new PdfName("/Widget");
            textWidget.Elements["/FT"] = new PdfName("/Tx");
            textWidget.Elements["/T"] = new PdfString("FullName");
            textWidget.Elements["/Rect"] = new PdfRectangle(new XPoint(50, 50), new XPoint(250, 80));
            textWidget.Elements["/P"] = page.Reference!;
            doc.Internals.AddObject(textWidget);

            var checkWidget = new PdfDictionary(doc);
            checkWidget.Elements["/Type"] = new PdfName("/Annot");
            checkWidget.Elements["/Subtype"] = new PdfName("/Widget");
            checkWidget.Elements["/FT"] = new PdfName("/Btn");
            checkWidget.Elements["/T"] = new PdfString("AcceptTerms");
            checkWidget.Elements["/Rect"] = new PdfRectangle(new XPoint(50, 100), new XPoint(70, 120));
            checkWidget.Elements["/P"] = page.Reference!;
            doc.Internals.AddObject(checkWidget);

            var annots = new PdfArray(doc);
            annots.Elements.Add(textWidget.Reference!);
            annots.Elements.Add(checkWidget.Reference!);
            page.Elements["/Annots"] = annots;

            var fields = new PdfArray(doc);
            fields.Elements.Add(textWidget.Reference!);
            fields.Elements.Add(checkWidget.Reference!);
            var acro = new PdfDictionary(doc);
            acro.Elements["/Fields"] = fields;
            doc.Internals.Catalog.Elements["/AcroForm"] = acro;
        });

        var dstPath = Path.Combine(Path.GetTempPath(), $"winpdf_ap_out_{Guid.NewGuid():N}.pdf");
        try
        {
            using (var modDoc = PdfReader.Open(srcPath, PdfDocumentOpenMode.Modify))
            {
                var edited = new List<PdfInteractiveFormField>
                {
                    new()
                    {
                        Name = "FullName",
                        FieldName = "FullName",
                        PageIndex = 0,
                        Kind = PdfFormFieldKind.Text,
                        Rect = new PdfNormalizedRect(0.1, 0.1, 0.3, 0.05),
                        TextValue = "Ada Lovelace"
                    },
                    new()
                    {
                        Name = "AcceptTerms",
                        FieldName = "AcceptTerms",
                        OptionValue = "Yes",
                        PageIndex = 0,
                        Kind = PdfFormFieldKind.CheckBox,
                        Rect = new PdfNormalizedRect(0.1, 0.2, 0.04, 0.04),
                        BoolValue = true
                    }
                };

                PdfFormAndCommentService.ApplyFormFieldValues(modDoc, edited);
                modDoc.Save(dstPath);
            }

            using var verify = PdfReader.Open(dstPath, PdfDocumentOpenMode.Import);
            var annots = (PdfArray)verify.Pages[0].Elements["/Annots"]!;
            var txDict = (PdfDictionary)((PdfReference)annots.Elements[0]).Value;
            var cbDict = (PdfDictionary)((PdfReference)annots.Elements[1]).Value;

            Assert.True(txDict.Elements.ContainsKey("/AP"));
            var txAp = (PdfDictionary)txDict.Elements["/AP"]!;
            Assert.True(txAp.Elements.ContainsKey("/N"));

            Assert.True(cbDict.Elements.ContainsKey("/AP"));
            var cbAp = (PdfDictionary)cbDict.Elements["/AP"]!;
            var cbN = (PdfDictionary)cbAp.Elements["/N"]!;
            Assert.True(cbN.Elements.ContainsKey("/Yes"));
            Assert.True(cbN.Elements.ContainsKey("/Off"));
        }
        finally
        {
            try { File.Delete(srcPath); } catch { }
            try { File.Delete(dstPath); } catch { }
        }
    }

    [Fact]
    public async Task LoadFormFields_ExtractsNativeAppearanceMetadata_Da_Q_MkBg_MkCa_AndMaxLen()
    {
        // Pure parser tests
        var (pt, col) = PdfFormAndCommentService.ParseDefaultAppearance("/Helv 11.5 Tf 0.2 0.4 0.6 rg");
        Assert.Equal(11.5, pt);
        Assert.Equal(0xFF336699u, col);
        Assert.Equal("cross", PdfFormAndCommentService.MapCheckSymbolFromCaption("8"));
        Assert.Equal("check", PdfFormAndCommentService.MapCheckSymbolFromCaption("4"));
        Assert.Equal("circle", PdfFormAndCommentService.MapCheckSymbolFromCaption("l"));
        Assert.Equal("square", PdfFormAndCommentService.MapCheckSymbolFromCaption("n"));

        // Full PDF round-trip extraction
        var pdfPath = CreateTempPdf(1, doc =>
        {
            var page = doc.Pages[0];

            var tx = new PdfDictionary(doc);
            tx.Elements["/Type"] = new PdfName("/Annot");
            tx.Elements["/Subtype"] = new PdfName("/Widget");
            tx.Elements["/FT"] = new PdfName("/Tx");
            tx.Elements["/T"] = new PdfString("GivenName");
            tx.Elements["/DA"] = new PdfString("/Helv 10 Tf 0 0 0 rg");
            tx.Elements["/Q"] = new PdfInteger(1);
            tx.Elements["/MaxLen"] = new PdfInteger(40);
            tx.Elements["/Rect"] = new PdfRectangle(new XPoint(100, 600), new XPoint(300, 620));
            tx.Elements["/P"] = page.Reference!;
            var txMk = new PdfDictionary(doc);
            var yellowBg = new PdfArray(doc);
            yellowBg.Elements.Add(new PdfReal(1.0));
            yellowBg.Elements.Add(new PdfReal(1.0));
            yellowBg.Elements.Add(new PdfReal(0.6));
            txMk.Elements["/BG"] = yellowBg;
            tx.Elements["/MK"] = txMk;
            doc.Internals.AddObject(tx);

            var cb = new PdfDictionary(doc);
            cb.Elements["/Type"] = new PdfName("/Annot");
            cb.Elements["/Subtype"] = new PdfName("/Widget");
            cb.Elements["/FT"] = new PdfName("/Btn");
            cb.Elements["/T"] = new PdfString("English");
            cb.Elements["/Rect"] = new PdfRectangle(new XPoint(100, 560), new XPoint(112, 572));
            cb.Elements["/P"] = page.Reference!;
            var cbMk = new PdfDictionary(doc);
            cbMk.Elements["/CA"] = new PdfString("8");
            cb.Elements["/MK"] = cbMk;
            doc.Internals.AddObject(cb);

            var annots = new PdfArray(doc);
            annots.Elements.Add(tx.Reference!);
            annots.Elements.Add(cb.Reference!);
            page.Elements["/Annots"] = annots;

            var fields = new PdfArray(doc);
            fields.Elements.Add(tx.Reference!);
            fields.Elements.Add(cb.Reference!);
            var acro = new PdfDictionary(doc);
            acro.Elements["/Fields"] = fields;
            doc.Internals.Catalog.Elements["/AcroForm"] = acro;
        });

        try
        {
            var loaded = await PdfFormAndCommentService.LoadFormFieldsAsync(pdfPath);
            Assert.Equal(2, loaded.Count);

            var txField = Assert.Single(loaded, f => f.FieldName == "GivenName");
            Assert.Equal(10.0, txField.FontSizePoints);
            Assert.Equal(1, txField.Alignment);
            Assert.Equal(40, txField.MaxLength);
            Assert.Equal(0xFFFFFF99u, txField.BackgroundColorArgb);

            var cbField = Assert.Single(loaded, f => f.FieldName == "English");
            Assert.Equal("cross", cbField.CheckSymbol);
        }
        finally
        {
            try { File.Delete(pdfPath); } catch { }
        }
    }
}
