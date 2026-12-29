using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WinPdf.Core.Interop;
using WinPdf.Core.Models;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Thread-safe PDFium document session for rendering, text extraction, search, bookmarks, and reading existing annotations.
/// Releases native handles deterministically on disposal.
/// </summary>
public sealed class PdfiumDocumentSession : IPdfDocumentSession
{
    private IntPtr _docHandle;
    private GCHandle _pinnedMemHandle;
    private bool _disposed;

    private PdfiumDocumentSession(
        IntPtr docHandle,
        PdfDocumentInfo info,
        IReadOnlyList<PdfPageInfo> pages,
        PdfDocumentPermissions permissions,
        GCHandle pinnedMemHandle = default,
        bool isPasswordProtected = false)
    {
        _docHandle = docHandle;
        _pinnedMemHandle = pinnedMemHandle;
        Info = info;
        Pages = pages;
        Permissions = permissions;
        IsPasswordProtected = isPasswordProtected;
    }

    public PdfDocumentInfo Info { get; }
    public IReadOnlyList<PdfPageInfo> Pages { get; }
    public int PageCount => Pages.Count;
    public bool IsPasswordProtected { get; }
    public PdfDocumentPermissions Permissions { get; }
    public bool HoldsFileHandle => !_pinnedMemHandle.IsAllocated;
    public bool IsIsolated => false;
    public int? WorkerProcessId => null;

    public const int MaxBookmarkDepth = 64;
    private const FileAttributes CloudRecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes CloudRecallOnDataAccess = (FileAttributes)0x00400000;
    private static ReadOnlySpan<byte> PdfMagicHeader => "%PDF-"u8;

    public event Action<string>? Crashed
    {
        add { }
        remove { }
    }

    public void SetBackgroundPriority(bool background) { }
    public void TrimWorkingSet() { }

    private const long MaxMemoryLoadBytes = 4L * 1024 * 1024;

    /// <summary>
    /// Detects OneDrive / cloud-only placeholder files that require network hydration before reading.
    /// </summary>
    public static bool IsCloudOnlyPlaceholder(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        try
        {
            var attrs = File.GetAttributes(filePath);
            return (attrs & (FileAttributes.Offline | CloudRecallOnDataAccess | CloudRecallOnOpen)) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Validates that a PDF buffer/file is non-empty and contains the <c>%PDF-</c> magic header within
    /// the first 1024 bytes (ISO 32000-1 §7.5.2).
    /// </summary>
    public static void ValidatePdfHeaderBytes(ReadOnlySpan<byte> headerBytes, long totalFileLength, string fileName)
    {
        if (totalFileLength <= 0 || headerBytes.Length == 0)
            throw new InvalidDataException($"The file '{fileName}' is empty (0 bytes) and cannot be opened as a PDF.");

        var searchLen = Math.Min(headerBytes.Length, 1024);
        if (headerBytes[..searchLen].IndexOf(PdfMagicHeader) < 0)
            throw new InvalidDataException($"The file '{fileName}' is not a valid PDF document (missing '%PDF-' header).");
    }

    /// <summary>
    /// Clamps PDFium page dimensions to >= 1 pt, falling back to US Letter (612 × 792 pt)
    /// whenever a dimension is zero, negative, NaN, or Infinity.
    /// </summary>
    public static (float Width, float Height) SanitizePageDimensions(float width, float height)
    {
        var validW = float.IsFinite(width) && width > 0f;
        var validH = float.IsFinite(height) && height > 0f;
        if (!validW && !validH) return (612f, 792f);
        var w = validW ? MathF.Max(1f, width) : 612f;
        var h = validH ? MathF.Max(1f, height) : 792f;
        return (w, h);
    }

    public static async Task<PdfiumDocumentSession> OpenAsync(string filePath, string? password = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException("PDF file not found.", filePath);

        if (IsCloudOnlyPlaceholder(filePath))
        {
            // Hydrate at least the header asynchronously with cancellation support so OneDrive stalls don't block uninterruptibly.
            await using var hydrateStream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.Asynchronous);
            var probe = new byte[1024];
            var read = await hydrateStream.ReadAsync(probe.AsMemory(0, probe.Length), ct).ConfigureAwait(false);
            ValidatePdfHeaderBytes(probe.AsSpan(0, read), hydrateStream.Length, Path.GetFileName(filePath));
        }

        return await Task.Run(() => Open(filePath, password), ct).ConfigureAwait(false);
    }

    public static unsafe PdfiumDocumentSession Open(string filePath, string? password = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException("PDF file not found.", filePath);

        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length <= 0)
            throw new InvalidDataException($"The file '{fileInfo.Name}' is empty (0 bytes) and cannot be opened as a PDF.");

        byte[]? memBytes = null;
        if (fileInfo.Length <= MaxMemoryLoadBytes)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= 0)
                throw new InvalidDataException($"The file '{fileInfo.Name}' is empty (0 bytes) and cannot be opened as a PDF.");
            memBytes = new byte[fs.Length];
            fs.ReadExactly(memBytes);
            ValidatePdfHeaderBytes(memBytes, memBytes.Length, fileInfo.Name);
        }
        else
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[(int)Math.Min(1024L, fs.Length)];
            var read = fs.Read(header, 0, header.Length);
            ValidatePdfHeaderBytes(header.AsSpan(0, read), fs.Length, fileInfo.Name);
        }

        PdfiumNative.EnsureInitialized();

        lock (PdfiumNative.SyncRoot)
        {
            GCHandle memHandle = default;
            IntPtr doc;

            if (memBytes is not null)
            {
                memHandle = GCHandle.Alloc(memBytes, GCHandleType.Pinned);
                doc = PdfiumNative.FPDF_LoadMemDocument((byte*)memHandle.AddrOfPinnedObject(), memBytes.Length, password);
                if (doc == IntPtr.Zero)
                {
                    var memErr = PdfiumNative.FPDF_GetLastError();
                    memHandle.Free();
                    memHandle = default;
                    if (memErr == PdfiumNative.FPDF_ERR_PASSWORD)
                        throw new PdfPasswordRequiredException(filePath);
                    throw CreateLoadException(fileInfo.Name, memErr);
                }
            }
            else
            {
                doc = PdfiumNative.FPDF_LoadDocument(filePath, password);
                if (doc == IntPtr.Zero)
                {
                    var err = PdfiumNative.FPDF_GetLastError();
                    if (err == PdfiumNative.FPDF_ERR_PASSWORD)
                        throw new PdfPasswordRequiredException(filePath);

                    // Fallback for non-ASCII Windows paths where PDFium's fopen fails with FPDF_ERR_FILE
                    if (err == PdfiumNative.FPDF_ERR_FILE)
                    {
                        var bytes = File.ReadAllBytes(filePath);
                        ValidatePdfHeaderBytes(bytes, bytes.Length, fileInfo.Name);
                        memHandle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                        doc = PdfiumNative.FPDF_LoadMemDocument((byte*)memHandle.AddrOfPinnedObject(), bytes.Length, password);
                        if (doc == IntPtr.Zero)
                        {
                            var memErr = PdfiumNative.FPDF_GetLastError();
                            memHandle.Free();
                            memHandle = default;
                            if (memErr == PdfiumNative.FPDF_ERR_PASSWORD)
                                throw new PdfPasswordRequiredException(filePath);
                            throw CreateLoadException(fileInfo.Name, memErr);
                        }
                    }
                    else
                    {
                        throw CreateLoadException(fileInfo.Name, err);
                    }
                }
            }

            try
            {
                var pageCount = PdfiumNative.FPDF_GetPageCount(doc);
                if (pageCount <= 0)
                    throw new InvalidDataException($"The PDF file '{fileInfo.Name}' contains no readable pages or is corrupted.");

                var pages = new List<PdfPageInfo>(pageCount);
                for (var i = 0; i < pageCount; i++)
                {
                    if (PdfiumNative.FPDF_GetPageSizeByIndexF(doc, i, out var size) != 0)
                    {
                        var (w, h) = SanitizePageDimensions(size.Width, size.Height);
                        pages.Add(new PdfPageInfo(i, w, h));
                    }
                    else
                    {
                        pages.Add(new PdfPageInfo(i, 612f, 792f));
                    }
                }

                var rawPermissions = PdfiumNative.FPDF_GetDocPermissions(doc);
                var permissions = new PdfDocumentPermissions(rawPermissions);
                var fileVersion = PdfiumNative.FPDF_GetFileVersion(doc, out var ver) != 0 ? ver : 0;

                var title = ReadMetaText(doc, "Title");
                var author = ReadMetaText(doc, "Author");
                var subject = ReadMetaText(doc, "Subject");
                var keywords = ReadMetaText(doc, "Keywords");
                var creator = ReadMetaText(doc, "Creator");
                var producer = ReadMetaText(doc, "Producer");

                var docInfo = new PdfDocumentInfo(
                    filePath,
                    fileInfo.Name,
                    string.IsNullOrWhiteSpace(title) ? null : title,
                    string.IsNullOrWhiteSpace(author) ? null : author,
                    pageCount,
                    fileInfo.Length,
                    string.IsNullOrWhiteSpace(subject) ? null : subject,
                    string.IsNullOrWhiteSpace(keywords) ? null : keywords,
                    string.IsNullOrWhiteSpace(creator) ? null : creator,
                    string.IsNullOrWhiteSpace(producer) ? null : producer,
                    fileInfo.Exists ? new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero) : null,
                    fileVersion);

                return new PdfiumDocumentSession(doc, docInfo, pages, permissions, memHandle, isPasswordProtected: !string.IsNullOrEmpty(password));
            }
            catch
            {
                PdfiumNative.FPDF_CloseDocument(doc);
                if (memHandle.IsAllocated) memHandle.Free();
                throw;
            }
        }
    }

    private static Exception CreateLoadException(string fileName, uint pdfiumError) => pdfiumError switch
    {
        PdfiumNative.FPDF_ERR_FORMAT or PdfiumNative.FPDF_ERR_PAGE =>
            new InvalidDataException($"Could not open '{fileName}': {PdfiumNative.DescribeError(pdfiumError)}"),
        _ => new InvalidOperationException($"Could not open '{fileName}': {PdfiumNative.DescribeError(pdfiumError)}")
    };

    public Task<RenderedPageBitmap> RenderPageAsync(
        int pageIndex,
        int targetWidthPx,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool cropMargins = false,
        bool hideAnnotations = false,
        bool computeLuminanceGrid = true,
        int maxWidthPx = 3200,
        double maxMegapixels = 12.0,
        bool grayscale = false)
    {
        return Task.Run(() => RenderPage(pageIndex, targetWidthPx, theme, rotationSteps, ct, customPalette, cropMargins, hideAnnotations, computeLuminanceGrid, maxWidthPx, maxMegapixels, grayscale), ct);
    }

    public unsafe RenderedPageBitmap RenderPage(
        int pageIndex,
        int targetWidthPx,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool cropMargins = false,
        bool hideAnnotations = false,
        bool computeLuminanceGrid = true,
        int maxWidthPx = 3200,
        double maxMegapixels = 12.0,
        bool grayscale = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)pageIndex >= (uint)Pages.Count)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        ct.ThrowIfCancellationRequested();

        var palette = customPalette ?? ReadingColorPalette.DefaultCustom;
        var normRot = ((rotationSteps % 4) + 4) % 4;
        var pageInfo = Pages[pageIndex];
        var rotated = (normRot & 1) == 1;
        var logicalW = rotated ? pageInfo.HeightPoints : pageInfo.WidthPoints;
        var logicalH = rotated ? pageInfo.WidthPoints : pageInfo.HeightPoints;

        var (widthPx, heightPx) = DisplayScaleMath.ComputeBoundedPdfBitmapSize(
            logicalW,
            logicalH,
            targetWidthPx,
            minDimPx: 32,
            maxWidthPx: maxWidthPx,
            maxHeightPx: Math.Max(2400, (int)(maxWidthPx * 1.5)),
            maxMegapixels: maxMegapixels);
        var stride = widthPx * 4;
        var byteLength = stride * heightPx;

        var buffer = BitmapBufferPool.Rent(byteLength, out var isPooled);
        try
        {
            ct.ThrowIfCancellationRequested();

            lock (PdfiumNative.SyncRoot)
            {
                ObjectDisposedException.ThrowIf(_disposed || _docHandle == IntPtr.Zero, this);

                var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
                if (page == IntPtr.Zero)
                {
                    var err = PdfiumNative.FPDF_GetLastError();
                    throw new InvalidOperationException($"Failed to decode PDF page {pageIndex + 1}: {PdfiumNative.DescribeError(err)}");
                }

                try
                {
                    fixed (byte* ptr = buffer)
                    {
                        var bmp = PdfiumNative.FPDFBitmap_CreateEx(
                            widthPx,
                            heightPx,
                            PdfiumNative.FPDFBitmap_BGRA,
                            ptr,
                            stride);

                        if (bmp == IntPtr.Zero)
                            throw new OutOfMemoryException($"Failed to allocate PDFium bitmap {widthPx}x{heightPx}.");

                        try
                        {
                            PdfiumNative.FPDFBitmap_FillRect(bmp, 0, 0, widthPx, heightPx, 0xFFFFFFFF);
                            var renderFlags = hideAnnotations
                                ? PdfiumNative.FPDF_LCD_TEXT
                                : (PdfiumNative.FPDF_ANNOT | PdfiumNative.FPDF_LCD_TEXT);
                            if (grayscale)
                                renderFlags |= PdfiumNative.FPDF_GRAYSCALE;
                            PdfiumNative.FPDF_RenderPageBitmap(
                                bmp,
                                page,
                                0,
                                0,
                                widthPx,
                                heightPx,
                                normRot,
                                renderFlags);
                        }
                        finally
                        {
                            PdfiumNative.FPDFBitmap_Destroy(bmp);
                        }
                    }
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }

            ct.ThrowIfCancellationRequested();

            if (cropMargins)
            {
                var cropped = CropWhitespaceBgra(buffer, widthPx, heightPx, out var cropW, out var cropH, out var cropByteLen, out var croppedIsPooled);
                if (cropped is not null)
                {
                    BitmapBufferPool.Return(buffer, isPooled);
                    buffer = cropped;
                    isPooled = croppedIsPooled;
                    widthPx = cropW;
                    heightPx = cropH;
                    byteLength = cropByteLen;
                }
            }

            if (theme != ReadingTheme.Light)
            {
                ApplyReadingTheme(buffer.AsSpan(0, byteLength), theme, palette);
            }

            var lumGrid = computeLuminanceGrid
                ? PageLuminanceGrid.FromBgra(buffer.AsSpan(0, byteLength), widthPx, heightPx)
                : null;
            return new RenderedPageBitmap(pageIndex, widthPx, heightPx, theme, palette, normRot, cropMargins, buffer, byteLength, hideAnnotations, lumGrid, isPooled);
        }
        catch
        {
            BitmapBufferPool.Return(buffer, isPooled);
            throw;
        }
    }

    public Task<RenderedPageBitmap> RenderPageRegionAsync(
        int pageIndex,
        int fullPageWidthPx,
        PdfNormalizedRect region,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool hideAnnotations = false,
        int maxRegionWidthPx = 2560,
        double maxRegionMegapixels = 6.0)
    {
        return Task.Run(() => RenderPageRegion(
            pageIndex,
            fullPageWidthPx,
            region,
            theme,
            rotationSteps,
            ct,
            customPalette,
            hideAnnotations,
            maxRegionWidthPx,
            maxRegionMegapixels), ct);
    }

    public unsafe RenderedPageBitmap RenderPageRegion(
        int pageIndex,
        int fullPageWidthPx,
        PdfNormalizedRect region,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool hideAnnotations = false,
        int maxRegionWidthPx = 2560,
        double maxRegionMegapixels = 6.0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)pageIndex >= (uint)Pages.Count)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        ct.ThrowIfCancellationRequested();

        var palette = customPalette ?? ReadingColorPalette.DefaultCustom;
        var normRot = ((rotationSteps % 4) + 4) % 4;
        var pageInfo = Pages[pageIndex];
        var rotated = (normRot & 1) == 1;
        var logicalW = Math.Max(1.0, rotated ? pageInfo.HeightPoints : pageInfo.WidthPoints);
        var logicalH = Math.Max(1.0, rotated ? pageInfo.WidthPoints : pageInfo.HeightPoints);

        var fullW = Math.Clamp(fullPageWidthPx, 64, 16384);
        var fullH = Math.Max(64, (int)Math.Round(fullW * (logicalH / logicalW)));

        var rx = Math.Clamp(region.X, 0.0, 0.999);
        var ry = Math.Clamp(region.Y, 0.0, 0.999);
        var rw = Math.Clamp(region.Width, 0.001, 1.0 - rx);
        var rh = Math.Clamp(region.Height, 0.001, 1.0 - ry);

        var clipX = Math.Clamp((int)Math.Floor(rx * fullW), 0, Math.Max(0, fullW - 1));
        var clipY = Math.Clamp((int)Math.Floor(ry * fullH), 0, Math.Max(0, fullH - 1));
        var clipW = Math.Clamp((int)Math.Ceiling(rw * fullW), 1, fullW - clipX);
        var clipH = Math.Clamp((int)Math.Ceiling(rh * fullH), 1, fullH - clipY);

        // Downscale uniformly if the requested clip region itself exceeds our bounded edge/megapixel budget.
        double scale = 1.0;
        if (clipW > maxRegionWidthPx)
            scale = Math.Min(scale, maxRegionWidthPx / (double)clipW);
        var maxRegionHeightPx = Math.Max(1024, (int)(maxRegionWidthPx * 1.5));
        if (clipH * scale > maxRegionHeightPx)
            scale = Math.Min(scale, maxRegionHeightPx / (double)clipH);
        var maxPixels = Math.Max(100_000.0, maxRegionMegapixels * 1_000_000.0);
        var scaledPixels = (clipW * scale) * (clipH * scale);
        if (scaledPixels > maxPixels)
            scale *= Math.Sqrt(maxPixels / scaledPixels);

        if (scale < 0.999)
        {
            fullW = Math.Max(64, (int)Math.Round(fullW * scale));
            fullH = Math.Max(64, (int)Math.Round(fullH * scale));
            clipX = Math.Clamp((int)Math.Floor(rx * fullW), 0, Math.Max(0, fullW - 1));
            clipY = Math.Clamp((int)Math.Floor(ry * fullH), 0, Math.Max(0, fullH - 1));
            clipW = Math.Clamp((int)Math.Ceiling(rw * fullW), 1, fullW - clipX);
            clipH = Math.Clamp((int)Math.Ceiling(rh * fullH), 1, fullH - clipY);
        }

        var stride = clipW * 4;
        var byteLength = stride * clipH;
        var buffer = BitmapBufferPool.Rent(byteLength, out var isPooled);
        try
        {
            ct.ThrowIfCancellationRequested();

            lock (PdfiumNative.SyncRoot)
            {
                ObjectDisposedException.ThrowIf(_disposed || _docHandle == IntPtr.Zero, this);

                var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
                if (page == IntPtr.Zero)
                {
                    var err = PdfiumNative.FPDF_GetLastError();
                    throw new InvalidOperationException($"Failed to decode PDF page {pageIndex + 1}: {PdfiumNative.DescribeError(err)}");
                }

                try
                {
                    fixed (byte* ptr = buffer)
                    {
                        var bmp = PdfiumNative.FPDFBitmap_CreateEx(
                            clipW,
                            clipH,
                            PdfiumNative.FPDFBitmap_BGRA,
                            ptr,
                            stride);

                        if (bmp == IntPtr.Zero)
                            throw new OutOfMemoryException($"Failed to allocate PDFium region bitmap {clipW}x{clipH}.");

                        try
                        {
                            PdfiumNative.FPDFBitmap_FillRect(bmp, 0, 0, clipW, clipH, 0xFFFFFFFF);
                            var renderFlags = hideAnnotations
                                ? PdfiumNative.FPDF_LCD_TEXT
                                : (PdfiumNative.FPDF_ANNOT | PdfiumNative.FPDF_LCD_TEXT);
                            PdfiumNative.FPDF_RenderPageBitmap(
                                bmp,
                                page,
                                -clipX,
                                -clipY,
                                fullW,
                                fullH,
                                normRot,
                                renderFlags);
                        }
                        finally
                        {
                            PdfiumNative.FPDFBitmap_Destroy(bmp);
                        }
                    }
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }

            ct.ThrowIfCancellationRequested();

            if (theme != ReadingTheme.Light)
            {
                ApplyReadingTheme(buffer.AsSpan(0, byteLength), theme, palette);
            }

            return new RenderedPageBitmap(
                pageIndex,
                clipW,
                clipH,
                theme,
                palette,
                normRot,
                cropMargins: false,
                buffer,
                byteLength,
                hideAnnotations,
                luminanceGrid: null,
                isPooled: isPooled);
        }
        catch
        {
            BitmapBufferPool.Return(buffer, isPooled);
            throw;
        }
    }

    /// <summary>
    /// Metadata returned by direct-to-pointer rendering methods used by the out-of-process worker.
    /// </summary>
    public readonly record struct DirectRenderResult(
        int PixelWidth,
        int PixelHeight,
        int ByteLength,
        int RotationSteps,
        bool HideAnnotations,
        ReadingTheme Theme,
        ReadingColorPalette CustomPalette,
        PageLuminanceGrid? LuminanceGrid);

    /// <summary>
    /// Renders a full page directly into caller-provided unmanaged memory (such as a MemoryMappedFile view),
    /// eliminating the intermediate managed pixel buffer and copy.
    /// </summary>
    public unsafe DirectRenderResult RenderPageDirect(
        int pageIndex,
        int targetWidthPx,
        Func<int, (IntPtr Pointer, Action Release)> acquireTarget,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool hideAnnotations = false,
        bool computeLuminanceGrid = true,
        int maxWidthPx = 3200,
        double maxMegapixels = 12.0,
        bool grayscale = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)pageIndex >= (uint)Pages.Count)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        ct.ThrowIfCancellationRequested();

        var palette = customPalette ?? ReadingColorPalette.DefaultCustom;
        var normRot = ((rotationSteps % 4) + 4) % 4;
        var pageInfo = Pages[pageIndex];
        var rotated = (normRot & 1) == 1;
        var logicalW = rotated ? pageInfo.HeightPoints : pageInfo.WidthPoints;
        var logicalH = rotated ? pageInfo.WidthPoints : pageInfo.HeightPoints;

        var (widthPx, heightPx) = DisplayScaleMath.ComputeBoundedPdfBitmapSize(
            logicalW,
            logicalH,
            targetWidthPx,
            minDimPx: 32,
            maxWidthPx: maxWidthPx,
            maxHeightPx: Math.Max(2400, (int)(maxWidthPx * 1.5)),
            maxMegapixels: maxMegapixels);
        var stride = widthPx * 4;
        var byteLength = stride * heightPx;

        var (targetPtr, releaseTarget) = acquireTarget(byteLength);
        try
        {
            var ptr = (byte*)targetPtr;
            ct.ThrowIfCancellationRequested();

            lock (PdfiumNative.SyncRoot)
            {
                ObjectDisposedException.ThrowIf(_disposed || _docHandle == IntPtr.Zero, this);

                var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
                if (page == IntPtr.Zero)
                {
                    var err = PdfiumNative.FPDF_GetLastError();
                    throw new InvalidOperationException($"Failed to decode PDF page {pageIndex + 1}: {PdfiumNative.DescribeError(err)}");
                }

                try
                {
                    var bmp = PdfiumNative.FPDFBitmap_CreateEx(
                        widthPx,
                        heightPx,
                        PdfiumNative.FPDFBitmap_BGRA,
                        ptr,
                        stride);

                    if (bmp == IntPtr.Zero)
                        throw new OutOfMemoryException($"Failed to allocate PDFium bitmap {widthPx}x{heightPx}.");

                    try
                    {
                        PdfiumNative.FPDFBitmap_FillRect(bmp, 0, 0, widthPx, heightPx, 0xFFFFFFFF);
                        var renderFlags = hideAnnotations
                            ? PdfiumNative.FPDF_LCD_TEXT
                            : (PdfiumNative.FPDF_ANNOT | PdfiumNative.FPDF_LCD_TEXT);
                        if (grayscale)
                            renderFlags |= PdfiumNative.FPDF_GRAYSCALE;
                        PdfiumNative.FPDF_RenderPageBitmap(
                            bmp,
                            page,
                            0,
                            0,
                            widthPx,
                            heightPx,
                            normRot,
                            renderFlags);
                    }
                    finally
                    {
                        PdfiumNative.FPDFBitmap_Destroy(bmp);
                    }
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }

            ct.ThrowIfCancellationRequested();

            var span = new Span<byte>(ptr, byteLength);
            if (theme != ReadingTheme.Light)
            {
                ApplyReadingTheme(span, theme, palette);
            }

            var lumGrid = computeLuminanceGrid
                ? PageLuminanceGrid.FromBgra(span, widthPx, heightPx)
                : null;
            return new DirectRenderResult(widthPx, heightPx, byteLength, normRot, hideAnnotations, theme, palette, lumGrid);
        }
        finally
        {
            releaseTarget();
        }
    }

    /// <summary>
    /// Renders a clipped sub-region directly into caller-provided unmanaged memory (such as a MemoryMappedFile view),
    /// eliminating the intermediate managed pixel buffer and copy.
    /// </summary>
    public unsafe DirectRenderResult RenderPageRegionDirect(
        int pageIndex,
        int fullPageWidthPx,
        PdfNormalizedRect region,
        Func<int, (IntPtr Pointer, Action Release)> acquireTarget,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool hideAnnotations = false,
        int maxRegionWidthPx = 2560,
        double maxRegionMegapixels = 6.0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)pageIndex >= (uint)Pages.Count)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        ct.ThrowIfCancellationRequested();

        var palette = customPalette ?? ReadingColorPalette.DefaultCustom;
        var normRot = ((rotationSteps % 4) + 4) % 4;
        var pageInfo = Pages[pageIndex];
        var rotated = (normRot & 1) == 1;
        var logicalW = Math.Max(1.0, rotated ? pageInfo.HeightPoints : pageInfo.WidthPoints);
        var logicalH = Math.Max(1.0, rotated ? pageInfo.WidthPoints : pageInfo.HeightPoints);

        var fullW = Math.Clamp(fullPageWidthPx, 64, 16384);
        var fullH = Math.Max(64, (int)Math.Round(fullW * (logicalH / logicalW)));

        var rx = Math.Clamp(region.X, 0.0, 0.999);
        var ry = Math.Clamp(region.Y, 0.0, 0.999);
        var rw = Math.Clamp(region.Width, 0.001, 1.0 - rx);
        var rh = Math.Clamp(region.Height, 0.001, 1.0 - ry);

        var clipX = Math.Clamp((int)Math.Floor(rx * fullW), 0, Math.Max(0, fullW - 1));
        var clipY = Math.Clamp((int)Math.Floor(ry * fullH), 0, Math.Max(0, fullH - 1));
        var clipW = Math.Clamp((int)Math.Ceiling(rw * fullW), 1, fullW - clipX);
        var clipH = Math.Clamp((int)Math.Ceiling(rh * fullH), 1, fullH - clipY);

        double scale = 1.0;
        if (clipW > maxRegionWidthPx)
            scale = Math.Min(scale, maxRegionWidthPx / (double)clipW);
        var maxRegionHeightPx = Math.Max(1024, (int)(maxRegionWidthPx * 1.5));
        if (clipH * scale > maxRegionHeightPx)
            scale = Math.Min(scale, maxRegionHeightPx / (double)clipH);
        var maxPixels = Math.Max(100_000.0, maxRegionMegapixels * 1_000_000.0);
        var scaledPixels = (clipW * scale) * (clipH * scale);
        if (scaledPixels > maxPixels)
            scale *= Math.Sqrt(maxPixels / scaledPixels);

        if (scale < 0.999)
        {
            fullW = Math.Max(64, (int)Math.Round(fullW * scale));
            fullH = Math.Max(64, (int)Math.Round(fullH * scale));
            clipX = Math.Clamp((int)Math.Floor(rx * fullW), 0, Math.Max(0, fullW - 1));
            clipY = Math.Clamp((int)Math.Floor(ry * fullH), 0, Math.Max(0, fullH - 1));
            clipW = Math.Clamp((int)Math.Ceiling(rw * fullW), 1, fullW - clipX);
            clipH = Math.Clamp((int)Math.Ceiling(rh * fullH), 1, fullH - clipY);
        }

        var stride = clipW * 4;
        var byteLength = stride * clipH;
        var (targetPtr, releaseTarget) = acquireTarget(byteLength);
        try
        {
            var ptr = (byte*)targetPtr;
            ct.ThrowIfCancellationRequested();

            lock (PdfiumNative.SyncRoot)
            {
                ObjectDisposedException.ThrowIf(_disposed || _docHandle == IntPtr.Zero, this);

                var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
                if (page == IntPtr.Zero)
                {
                    var err = PdfiumNative.FPDF_GetLastError();
                    throw new InvalidOperationException($"Failed to decode PDF page {pageIndex + 1}: {PdfiumNative.DescribeError(err)}");
                }

                try
                {
                    var bmp = PdfiumNative.FPDFBitmap_CreateEx(
                        clipW,
                        clipH,
                        PdfiumNative.FPDFBitmap_BGRA,
                        ptr,
                        stride);

                    if (bmp == IntPtr.Zero)
                        throw new OutOfMemoryException($"Failed to allocate PDFium region bitmap {clipW}x{clipH}.");

                    try
                    {
                        PdfiumNative.FPDFBitmap_FillRect(bmp, 0, 0, clipW, clipH, 0xFFFFFFFF);
                        var renderFlags = hideAnnotations
                            ? PdfiumNative.FPDF_LCD_TEXT
                            : (PdfiumNative.FPDF_ANNOT | PdfiumNative.FPDF_LCD_TEXT);
                        PdfiumNative.FPDF_RenderPageBitmap(
                            bmp,
                            page,
                            -clipX,
                            -clipY,
                            fullW,
                            fullH,
                            normRot,
                            renderFlags);
                    }
                    finally
                    {
                        PdfiumNative.FPDFBitmap_Destroy(bmp);
                    }
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }

            ct.ThrowIfCancellationRequested();

            if (theme != ReadingTheme.Light)
            {
                ApplyReadingTheme(new Span<byte>(ptr, byteLength), theme, palette);
            }

            return new DirectRenderResult(clipW, clipH, byteLength, normRot, hideAnnotations, theme, palette, LuminanceGrid: null);
        }
        finally
        {
            releaseTarget();
        }
    }

    /// <summary>
    /// Detects the tight non-white content bounding box and returns a cropped BGRA buffer with small padding.
    /// Returns null if the page is blank or already tight.
    /// </summary>
    private static byte[]? CropWhitespaceBgra(byte[] src, int w, int h, out int outW, out int outH, out int outByteLen, out bool outIsPooled)
    {
        outW = w;
        outH = h;
        outByteLen = w * h * 4;
        outIsPooled = false;

        int minX = w, minY = h, maxX = -1, maxY = -1;
        var stride = w * 4;
        const int step = 2; // sample every 2px for speed

        for (var y = 0; y < h; y += step)
        {
            var row = y * stride;
            for (var x = 0; x < w; x += step)
            {
                var idx = row + x * 4;
                // Non-white threshold (< 244 on any channel)
                if (src[idx] < 244 || src[idx + 1] < 244 || src[idx + 2] < 244)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX <= minX || maxY <= minY) return null;

        var padX = Math.Max(8, w / 48);
        var padY = Math.Max(8, h / 48);
        minX = Math.Max(0, minX - padX);
        minY = Math.Max(0, minY - padY);
        maxX = Math.Min(w - 1, maxX + padX);
        maxY = Math.Min(h - 1, maxY + padY);

        var cw = maxX - minX + 1;
        var ch = maxY - minY + 1;
        if (cw >= w * 0.96 && ch >= h * 0.96) return null;
        if (cw < 32 || ch < 32) return null;

        var dstStride = cw * 4;
        var dstLen = dstStride * ch;
        var dst = BitmapBufferPool.Rent(dstLen, out outIsPooled);
        for (var row = 0; row < ch; row++)
        {
            Buffer.BlockCopy(src, (minY + row) * stride + minX * 4, dst, row * dstStride, dstStride);
        }

        outW = cw;
        outH = ch;
        outByteLen = dstLen;
        return dst;
    }

    /// <summary>
    /// Resolves exact per-line text bounding boxes and text content for a normalized drag from (normX1, normY1)
    /// to (normX2, normY2). Returns empty LineRects if no actual PDF text characters lie under the drag.
    /// </summary>
    public unsafe PdfTextSelectionResult GetTextSelection(
        int pageIndex,
        double normX1,
        double normY1,
        double normX2,
        double normY2,
        bool preserveLineBreaks = false,
        bool expandToWord = false)
    {
        if (_disposed || (uint)pageIndex >= (uint)Pages.Count)
            return new PdfTextSelectionResult([], string.Empty);

        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed || _docHandle == IntPtr.Zero)
                return new PdfTextSelectionResult([], string.Empty);

            var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
            if (page == IntPtr.Zero)
                return new PdfTextSelectionResult([], string.Empty);

            try
            {
                var pageW = Math.Max(1.0, PdfiumNative.FPDF_GetPageWidthF(page));
                var pageH = Math.Max(1.0, PdfiumNative.FPDF_GetPageHeightF(page));
                var textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage == IntPtr.Zero)
                    return new PdfTextSelectionResult([], string.Empty);

                try
                {
                    var totalChars = PdfiumNative.FPDFText_CountChars(textPage);
                    if (totalChars <= 0)
                        return new PdfTextSelectionResult([], string.Empty);

                    var (pdfX1, pdfY1) = VisualNormToPdfiumPage(page, normX1, normY1);
                    var (pdfX2, pdfY2) = VisualNormToPdfiumPage(page, normX2, normY2);

                    var isSinglePointWord = expandToWord &&
                        Math.Abs(normX1 - normX2) < 1e-6 &&
                        Math.Abs(normY1 - normY2) < 1e-6;

                    var idx1 = PdfiumNative.FPDFText_GetCharIndexAtPos(textPage, pdfX1, pdfY1, 8.0, 8.0);
                    var idx2 = PdfiumNative.FPDFText_GetCharIndexAtPos(textPage, pdfX2, pdfY2, 8.0, 8.0);

                    if (!isSinglePointWord)
                    {
                        if (idx1 < 0)
                            idx1 = FindNearestCharIndex(textPage, totalChars, pdfX1, pdfY1, maxDistancePt: 24.0);
                        if (idx2 < 0)
                        {
                            idx2 = PdfiumNative.FPDFText_GetCharIndexAtPos(textPage, pdfX2, pdfY2, 24.0, 24.0);
                            if (idx2 < 0 && idx1 >= 0)
                                idx2 = FindNearestCharIndex(textPage, totalChars, pdfX2, pdfY2, maxDistancePt: double.PositiveInfinity);
                        }
                    }

                    var lineRects = new List<PdfNormalizedRect>();
                    var textBuilder = new System.Text.StringBuilder();

                    if (idx1 >= 0 && idx2 >= 0)
                    {
                        var start = Math.Min(idx1, idx2);
                        var end = Math.Max(idx1, idx2);
                        if (expandToWord)
                        {
                            static bool IsWordChar(char c) =>
                                char.IsLetterOrDigit(c) || c is '_' or '\'' or '\u2019';

                            var startCh = (char)PdfiumNative.FPDFText_GetUnicode(textPage, start);
                            var endCh = (char)PdfiumNative.FPDFText_GetUnicode(textPage, end);

                            if (start == end && char.IsWhiteSpace(startCh))
                                return new PdfTextSelectionResult([], string.Empty);

                            if (IsWordChar(startCh))
                            {
                                while (start > 0 && IsWordChar((char)PdfiumNative.FPDFText_GetUnicode(textPage, start - 1)))
                                    start--;
                            }

                            if (IsWordChar(endCh))
                            {
                                while (end + 1 < totalChars && IsWordChar((char)PdfiumNative.FPDFText_GetUnicode(textPage, end + 1)))
                                    end++;
                            }
                        }
                        var count = (end - start) + 1;
                        CollectTextRange(page, textPage, start, count, lineRects, textBuilder, preserveLineBreaks);
                    }
                    else
                    {
                        // Sweep-box fallback: find any non-whitespace glyphs intersected by the dragged box
                        var minX = Math.Min(pdfX1, pdfX2);
                        var maxX = Math.Max(pdfX1, pdfX2);
                        var minY = Math.Min(pdfY1, pdfY2);
                        var maxY = Math.Max(pdfY1, pdfY2);
                        // Ensure a thin horizontal/vertical drag still hits glyphs along that line
                        if (maxY - minY < 4.0) { minY -= 3.0; maxY += 3.0; }
                        if (maxX - minX < 4.0) { minX -= 3.0; maxX += 3.0; }

                        var runStart = -1;
                        for (var i = 0; i < totalChars; i++)
                        {
                            var ch = PdfiumNative.FPDFText_GetUnicode(textPage, i);
                            var isHit = false;
                            if (ch > 32 && PdfiumNative.FPDFText_GetCharBox(textPage, i, out var cl, out var cr, out var cb, out var ct) != 0)
                            {
                                var cw = cr - cl;
                                var chH = ct - cb;
                                if (cw > 0.1 && chH > 0.1 && cr >= minX && cl <= maxX && ct >= minY && cb <= maxY)
                                    isHit = true;
                            }

                            if (isHit)
                            {
                                if (runStart < 0) runStart = i;
                            }
                            else if (runStart >= 0)
                            {
                                // Allow single spaces inside a contiguous selected word run
                                if (ch == 32 && i + 1 < totalChars &&
                                    PdfiumNative.FPDFText_GetCharBox(textPage, i + 1, out var nl, out var nr, out var nb, out var nt) != 0 &&
                                    nr >= minX && nl <= maxX && nt >= minY && nb <= maxY)
                                {
                                    continue;
                                }

                                CollectTextRange(page, textPage, runStart, i - runStart, lineRects, textBuilder, preserveLineBreaks);
                                runStart = -1;
                            }
                        }

                        if (runStart >= 0)
                        {
                            CollectTextRange(page, textPage, runStart, totalChars - runStart, lineRects, textBuilder, preserveLineBreaks);
                        }
                    }

                    var sanitized = PdfTextSanitizer.Sanitize(textBuilder.ToString(), preserveLineBreaks, out var suspectEncoding);
                    return new PdfTextSelectionResult(lineRects, sanitized.Trim(), suspectEncoding);
                }
                finally
                {
                    PdfiumNative.FPDFText_ClosePage(textPage);
                }
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    private static int FindNearestCharIndex(IntPtr textPage, int totalChars, double pdfX, double pdfY, double maxDistancePt)
    {
        var bestIdx = -1;
        var bestScore = double.PositiveInfinity;
        var maxDistSq = double.IsPositiveInfinity(maxDistancePt) ? double.PositiveInfinity : maxDistancePt * maxDistancePt;

        for (var i = 0; i < totalChars; i++)
        {
            var ch = PdfiumNative.FPDFText_GetUnicode(textPage, i);
            if (ch <= 32) continue;
            if (PdfiumNative.FPDFText_GetCharBox(textPage, i, out var cl, out var cr, out var cb, out var ct) == 0)
                continue;
            if (cr - cl <= 0.1 || ct - cb <= 0.1)
                continue;

            var dx = pdfX < cl ? cl - pdfX : (pdfX > cr ? pdfX - cr : 0.0);
            var dy = pdfY < cb ? cb - pdfY : (pdfY > ct ? pdfY - ct : 0.0);
            var distSq = dx * dx + dy * dy;
            if (distSq > maxDistSq) continue;

            // Weight vertical distance higher so dragging across horizontal margins stays on the same line
            var score = dx * dx + (dy * 2.5) * (dy * 2.5);
            if (score < bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    /// <summary>
    /// Resolves the full text line and bounding box at a visual normalized point (for in-place editing of saved PDF text).
    /// </summary>
    public unsafe (PdfNormalizedRect Bounds, string Text, double EstimatedFontSize)? GetTextLineAtPoint(
        int pageIndex,
        double normX,
        double normY)
    {
        if (_disposed || (uint)pageIndex >= (uint)Pages.Count)
            return null;

        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed || _docHandle == IntPtr.Zero)
                return null;

            var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
            if (page == IntPtr.Zero) return null;

            try
            {
                var textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage == IntPtr.Zero) return null;

                try
                {
                    var totalChars = PdfiumNative.FPDFText_CountChars(textPage);
                    if (totalChars <= 0) return null;

                    var (pdfX, pdfY) = VisualNormToPdfiumPage(page, normX, normY);
                    var hitIdx = PdfiumNative.FPDFText_GetCharIndexAtPos(textPage, pdfX, pdfY, 10.0, 10.0);
                    if (hitIdx < 0 || hitIdx >= totalChars) return null;

                    if (PdfiumNative.FPDFText_GetCharBox(textPage, hitIdx, out var hl, out var hr, out var hb, out var ht) == 0)
                        return null;

                    var hitNorm = PdfiumPageRectToVisualNorm(page, hl, ht, hr, hb);
                    var refMidY = hitNorm.Y + hitNorm.Height * 0.5;
                    var refH = Math.Max(0.008, hitNorm.Height);
                    var pageVisH = Math.Max(1.0, Pages[pageIndex].HeightPoints);
                    var estFontPt = Math.Clamp(refH * pageVisH * 0.92, 8.0, 48.0);

                    var start = hitIdx;
                    while (start > 0)
                    {
                        var prevCh = PdfiumNative.FPDFText_GetUnicode(textPage, start - 1);
                        if (prevCh is '\r' or '\n') break;
                        if (prevCh > 32 && PdfiumNative.FPDFText_GetCharBox(textPage, start - 1, out var pl, out var pr, out var pb, out var pt) != 0)
                        {
                            var pn = PdfiumPageRectToVisualNorm(page, pl, pt, pr, pb);
                            if (Math.Abs((pn.Y + pn.Height * 0.5) - refMidY) > refH * 0.85)
                                break;
                        }
                        start--;
                    }

                    var end = hitIdx;
                    while (end + 1 < totalChars)
                    {
                        var nextCh = PdfiumNative.FPDFText_GetUnicode(textPage, end + 1);
                        if (nextCh is '\r' or '\n') break;
                        if (nextCh > 32 && PdfiumNative.FPDFText_GetCharBox(textPage, end + 1, out var nl, out var nr, out var nb, out var nt) != 0)
                        {
                            var nn = PdfiumPageRectToVisualNorm(page, nl, nt, nr, nb);
                            if (Math.Abs((nn.Y + nn.Height * 0.5) - refMidY) > refH * 0.85)
                                break;
                        }
                        end++;
                    }

                    var lineRects = new List<PdfNormalizedRect>();
                    var sb = new System.Text.StringBuilder();
                    CollectTextRange(page, textPage, start, end - start + 1, lineRects, sb);
                    var text = PdfTextSanitizer.Sanitize(sb.ToString(), preserveLineBreaks: false, out _).Trim();
                    if (lineRects.Count == 0 || string.IsNullOrWhiteSpace(text))
                        return null;

                    var minX = lineRects.Min(r => r.X);
                    var minY = lineRects.Min(r => r.Y);
                    var maxX = lineRects.Max(r => r.X + r.Width);
                    var maxY = lineRects.Max(r => r.Y + r.Height);
                    var bounds = new PdfNormalizedRect(
                        Math.Clamp(minX, 0, 0.99),
                        Math.Clamp(minY, 0, 0.99),
                        Math.Clamp(maxX - minX, 0.015, 1.0 - minX),
                        Math.Clamp(maxY - minY, 0.012, 1.0 - minY));

                    return (bounds, text, estFontPt);
                }
                finally
                {
                    PdfiumNative.FPDFText_ClosePage(textPage);
                }
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    private const int VirtualDeviceSize = 100_000;

    private static (double PdfX, double PdfY) VisualNormToPdfiumPage(IntPtr page, double normX, double normY)
    {
        var dx = (int)Math.Round(Math.Clamp(normX, 0.0, 1.0) * VirtualDeviceSize);
        var dy = (int)Math.Round(Math.Clamp(normY, 0.0, 1.0) * VirtualDeviceSize);
        if (PdfiumNative.FPDF_DeviceToPage(page, 0, 0, VirtualDeviceSize, VirtualDeviceSize, 0, dx, dy, out var px, out var py) != 0)
            return (px, py);

        var pageW = Math.Max(1.0, PdfiumNative.FPDF_GetPageWidthF(page));
        var pageH = Math.Max(1.0, PdfiumNative.FPDF_GetPageHeightF(page));
        return (Math.Clamp(normX, 0, 1) * pageW, (1.0 - Math.Clamp(normY, 0, 1)) * pageH);
    }

    private static PdfNormalizedRect PdfiumPageRectToVisualNorm(IntPtr page, double left, double top, double right, double bottom)
    {
        if (PdfiumNative.FPDF_PageToDevice(page, 0, 0, VirtualDeviceSize, VirtualDeviceSize, 0, left, top, out var dx1, out var dy1) != 0 &&
            PdfiumNative.FPDF_PageToDevice(page, 0, 0, VirtualDeviceSize, VirtualDeviceSize, 0, right, bottom, out var dx2, out var dy2) != 0)
        {
            var nx1 = Math.Clamp(Math.Min(dx1, dx2) / (double)VirtualDeviceSize, 0.0, 1.0);
            var nx2 = Math.Clamp(Math.Max(dx1, dx2) / (double)VirtualDeviceSize, 0.0, 1.0);
            var ny1 = Math.Clamp(Math.Min(dy1, dy2) / (double)VirtualDeviceSize, 0.0, 1.0);
            var ny2 = Math.Clamp(Math.Max(dy1, dy2) / (double)VirtualDeviceSize, 0.0, 1.0);
            return new PdfNormalizedRect(nx1, ny1, Math.Max(0.0, nx2 - nx1), Math.Max(0.0, ny2 - ny1));
        }

        var pageW = Math.Max(1.0, PdfiumNative.FPDF_GetPageWidthF(page));
        var pageH = Math.Max(1.0, PdfiumNative.FPDF_GetPageHeightF(page));
        var nx = Math.Clamp(left / pageW, 0, 1);
        var ny = Math.Clamp((pageH - top) / pageH, 0, 1);
        var nw = Math.Clamp((right - left) / pageW, 0, 1 - nx);
        var nh = Math.Clamp((top - bottom) / pageH, 0, 1 - ny);
        return new PdfNormalizedRect(nx, ny, nw, nh);
    }

    private static unsafe void CollectTextRange(
        IntPtr page,
        IntPtr textPage,
        int startIndex,
        int count,
        List<PdfNormalizedRect> targetRects,
        System.Text.StringBuilder textBuilder,
        bool preserveLineBreaks = false)
    {
        if (count <= 0) return;

        var startRectCount = targetRects.Count;
        var rectCount = PdfiumNative.FPDFText_CountRects(textPage, startIndex, count);
        for (var r = 0; r < rectCount; r++)
        {
            if (PdfiumNative.FPDFText_GetRect(textPage, r, out var left, out var top, out var right, out var bottom) != 0)
            {
                var w = right - left;
                var h = top - bottom;
                if (w <= 0.5 || h <= 0.5) continue;
                targetRects.Add(PdfiumPageRectToVisualNorm(page, left, top, right, bottom));
            }
        }

        if (targetRects.Count > startRectCount)
        {
            var buf = new ushort[count + 2];
            fixed (ushort* ptr = buf)
            {
                var written = PdfiumNative.FPDFText_GetText(textPage, startIndex, count, ptr);
                if (written > 1)
                {
                    if (textBuilder.Length > 0)
                        textBuilder.Append(preserveLineBreaks ? Environment.NewLine : ' ');
                    var rawChunk = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<ushort, char>(ref buf[0]), written - 1).ToString();
                    var sanitizedChunk = PdfTextSanitizer.Sanitize(rawChunk, preserveLineBreaks, out _);
                    textBuilder.Append(sanitizedChunk);
                }
            }
        }
    }

    /// <summary>
    /// Resolves any clickable PDF link annotation (Web URI or internal GoTo page link) at normalized top-left coordinates.
    /// </summary>
    public unsafe PdfLinkHit? GetLinkAtPoint(int pageIndex, double normX, double normY)
    {
        if (_disposed || (uint)pageIndex >= (uint)Pages.Count)
            return null;

        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed || _docHandle == IntPtr.Zero)
                return null;

            var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
            if (page == IntPtr.Zero) return null;

            try
            {
                var (pdfX, pdfY) = VisualNormToPdfiumPage(page, normX, normY);

                var link = PdfiumNative.FPDFLink_GetLinkAtPoint(page, pdfX, pdfY);
                if (link == IntPtr.Zero) return null;

                // 1. Check direct destination (GoTo page)
                var dest = PdfiumNative.FPDFLink_GetDest(_docHandle, link);
                if (dest != IntPtr.Zero)
                {
                    var targetIdx = PdfiumNative.FPDFDest_GetDestPageIndex(_docHandle, dest);
                    if (targetIdx >= 0 && targetIdx < Pages.Count)
                        return new PdfLinkHit(null, targetIdx);
                }

                // 2. Check link action (URI or GoTo action)
                var action = PdfiumNative.FPDFLink_GetAction(link);
                if (action == IntPtr.Zero) return null;

                var actionType = PdfiumNative.FPDFAction_GetType(action);
                if (actionType == PdfiumNative.PDFACTION_URI)
                {
                    var needed = PdfiumNative.FPDFAction_GetURIPath(_docHandle, action, null, 0);
                    if (needed > 1)
                    {
                        var buf = new byte[needed];
                        fixed (byte* ptr = buf)
                        {
                            PdfiumNative.FPDFAction_GetURIPath(_docHandle, action, ptr, needed);
                        }
                        var uri = System.Text.Encoding.UTF8.GetString(buf, 0, (int)needed - 1).Trim();
                        if (!string.IsNullOrWhiteSpace(uri))
                            return new PdfLinkHit(uri, null);
                    }
                }
                else if (actionType == PdfiumNative.PDFACTION_GOTO)
                {
                    var actDest = PdfiumNative.FPDFAction_GetDest(_docHandle, action);
                    if (actDest != IntPtr.Zero)
                    {
                        var targetIdx = PdfiumNative.FPDFDest_GetDestPageIndex(_docHandle, actDest);
                        if (targetIdx >= 0 && targetIdx < Pages.Count)
                            return new PdfLinkHit(null, targetIdx);
                    }
                }

                return null;
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    public Task<IReadOnlyList<PdfBookmarkNode>> GetBookmarksAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lock (PdfiumNative.SyncRoot)
            {
                ObjectDisposedException.ThrowIf(_disposed || _docHandle == IntPtr.Zero, this);
                var visited = new HashSet<IntPtr>();
                return ReadBookmarkSiblings(_docHandle, IntPtr.Zero, Pages.Count, visited, depth: 0, ct);
            }
        }, ct);
    }

    public Task<IReadOnlyList<PdfAnnotationSummary>> GetAnnotationsAsync(CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<PdfAnnotationSummary>>(() =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var list = new List<PdfAnnotationSummary>();

            for (var pageIndex = 0; pageIndex < Pages.Count; pageIndex++)
            {
                ct.ThrowIfCancellationRequested();
                lock (PdfiumNative.SyncRoot)
                {
                    if (_disposed || _docHandle == IntPtr.Zero) return list;
                    var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
                    if (page == IntPtr.Zero) continue;
                    try
                    {
                        var pageW = Math.Max(1f, PdfiumNative.FPDF_GetPageWidthF(page));
                        var pageH = Math.Max(1f, PdfiumNative.FPDF_GetPageHeightF(page));
                        var count = PdfiumNative.FPDFPage_GetAnnotCount(page);
                        for (var a = 0; a < count; a++)
                        {
                            var annot = PdfiumNative.FPDFPage_GetAnnot(page, a);
                            if (annot == IntPtr.Zero) continue;
                            try
                            {
                                var subtypeId = PdfiumNative.FPDFAnnot_GetSubtype(annot);
                                // Skip Link (2), Popup (16), Widget (20) boilerplate unless it carries user text
                                if (subtypeId is 2 or 16 or 20) continue;

                                var subtypeName = MapAnnotSubtype(subtypeId);
                                var contents = ReadAnnotString(annot, "Contents");
                                var author = ReadAnnotString(annot, "T");

                                var normRect = new PdfNormalizedRect(0, 0, 0, 0);
                                if (PdfiumNative.FPDFAnnot_GetRect(annot, out var rf) != 0)
                                {
                                    normRect = PdfiumPageRectToVisualNorm(page, rf.Left, rf.Top, rf.Right, rf.Bottom);
                                }

                                uint argb = 0xFFFFD400;
                                if (PdfiumNative.FPDFAnnot_GetColor(annot, 0, out var r, out var g, out var b, out var alpha) != 0)
                                {
                                    argb = ((alpha & 0xFF) << 24) | ((r & 0xFF) << 16) | ((g & 0xFF) << 8) | (b & 0xFF);
                                }

                                list.Add(new PdfAnnotationSummary(
                                    pageIndex,
                                    a,
                                    subtypeName,
                                    contents ?? string.Empty,
                                    string.IsNullOrWhiteSpace(author) ? null : author,
                                    normRect,
                                    argb));
                            }
                            finally
                            {
                                PdfiumNative.FPDFPage_CloseAnnot(annot);
                            }
                        }
                    }
                    finally
                    {
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }
            }

            return list;
        }, ct);
    }

    private static string MapAnnotSubtype(int subtype) => subtype switch
    {
        1 => "Note",
        3 => "Free Text",
        4 => "Line",
        5 => "Rectangle",
        6 => "Ellipse",
        7 => "Polygon",
        8 => "Polyline",
        9 => "Highlight",
        10 => "Underline",
        11 => "Squiggly",
        12 => "Strikethrough",
        13 => "Stamp",
        14 => "Caret",
        15 => "Ink",
        17 => "Attachment",
        _ => "Annotation"
    };

    private static unsafe string? ReadAnnotString(IntPtr annot, string key)
    {
        var bytes = PdfiumNative.FPDFAnnot_GetStringValue(annot, key, null, 0);
        if (bytes <= 2) return null;

        var buf = new byte[bytes];
        fixed (byte* ptr = buf)
        {
            PdfiumNative.FPDFAnnot_GetStringValue(annot, key, ptr, bytes);
        }

        return System.Text.Encoding.Unicode.GetString(buf, 0, (int)bytes - 2).Trim();
    }

    public Task<string> ExtractPageTextAsync(int pageIndex, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if ((uint)pageIndex >= (uint)Pages.Count)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            lock (PdfiumNative.SyncRoot)
            {
                ObjectDisposedException.ThrowIf(_disposed || _docHandle == IntPtr.Zero, this);
                var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
                if (page == IntPtr.Zero) return string.Empty;
                try
                {
                    var textPage = PdfiumNative.FPDFText_LoadPage(page);
                    if (textPage == IntPtr.Zero) return string.Empty;
                    try
                    {
                        return ReadTextSlice(textPage, 0, PdfiumNative.FPDFText_CountChars(textPage));
                    }
                    finally
                    {
                        PdfiumNative.FPDFText_ClosePage(textPage);
                    }
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }
        }, ct);
    }

    public Task<IReadOnlyList<SearchMatch>> SearchAsync(
        string query,
        bool matchCase = false,
        bool matchWholeWord = false,
        CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<SearchMatch>>(() =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrWhiteSpace(query))
                return [];

            var normalizedQuery = PdfTextSanitizer.NormalizeSearchQuery(query);
            var results = new List<SearchMatch>();
            uint flags = 0;
            if (matchCase) flags |= PdfiumNative.FPDF_MATCHCASE;
            if (matchWholeWord) flags |= PdfiumNative.FPDF_MATCHWHOLEWORD;

            var utf16 = new ushort[normalizedQuery.Length + 1];
            for (var i = 0; i < normalizedQuery.Length; i++)
                utf16[i] = normalizedQuery[i];
            utf16[normalizedQuery.Length] = 0;

            for (var pageIndex = 0; pageIndex < Pages.Count; pageIndex++)
            {
                ct.ThrowIfCancellationRequested();

                lock (PdfiumNative.SyncRoot)
                {
                    if (_disposed || _docHandle == IntPtr.Zero)
                        return results;

                    var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
                    if (page == IntPtr.Zero) continue;

                    try
                    {
                        var pageW = Math.Max(1f, PdfiumNative.FPDF_GetPageWidthF(page));
                        var pageH = Math.Max(1f, PdfiumNative.FPDF_GetPageHeightF(page));
                        var textPage = PdfiumNative.FPDFText_LoadPage(page);
                        if (textPage == IntPtr.Zero) continue;

                        try
                        {
                            var totalChars = PdfiumNative.FPDFText_CountChars(textPage);
                            if (totalChars <= 0) continue;

                            SearchPageLocked(page, textPage, pageIndex, totalChars, utf16, flags, results, ct);
                        }
                        finally
                        {
                            PdfiumNative.FPDFText_ClosePage(textPage);
                        }
                    }
                    finally
                    {
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }
            }

            return results;
        }, ct);
    }

    private static unsafe void SearchPageLocked(
        IntPtr page,
        IntPtr textPage,
        int pageIndex,
        int totalChars,
        ushort[] queryUtf16,
        uint flags,
        List<SearchMatch> results,
        CancellationToken ct)
    {
        fixed (ushort* qPtr = queryUtf16)
        {
            var findHandle = PdfiumNative.FPDFText_FindStart(textPage, qPtr, flags, 0);
            if (findHandle == IntPtr.Zero) return;

            try
            {
                while (PdfiumNative.FPDFText_FindNext(findHandle) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var idx = PdfiumNative.FPDFText_GetSchResultIndex(findHandle);
                    var count = PdfiumNative.FPDFText_GetSchCount(findHandle);
                    if (count <= 0) continue;

                    var rectCount = PdfiumNative.FPDFText_CountRects(textPage, idx, count);
                    var rects = new List<PdfNormalizedRect>(Math.Max(1, rectCount));
                    for (var r = 0; r < rectCount; r++)
                    {
                        if (PdfiumNative.FPDFText_GetRect(textPage, r, out var left, out var top, out var right, out var bottom) != 0)
                        {
                            rects.Add(PdfiumPageRectToVisualNorm(page, left, top, right, bottom));
                        }
                    }

                    var snippetStart = Math.Max(0, idx - 24);
                    var snippetLen = Math.Min(totalChars - snippetStart, count + 48);
                    var snippet = ReadTextSlice(textPage, snippetStart, snippetLen)
                        .Replace('\r', ' ')
                        .Replace('\n', ' ')
                        .Trim();

                    results.Add(new SearchMatch(pageIndex, idx, count, snippet, rects));
                }
            }
            finally
            {
                PdfiumNative.FPDFText_FindClose(findHandle);
            }
        }
    }

    private static unsafe string ReadTextSlice(IntPtr textPage, int startIndex, int count)
    {
        if (count <= 0) return string.Empty;
        var buf = new ushort[count + 1];
        fixed (ushort* p = buf)
        {
            var written = PdfiumNative.FPDFText_GetText(textPage, startIndex, count, p);
            if (written <= 1) return string.Empty;
            var raw = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<ushort, char>(ref buf[0]), written - 1).ToString();
            return PdfTextSanitizer.Sanitize(raw, preserveLineBreaks: true, out _);
        }
    }

    private static unsafe string? ReadMetaText(IntPtr doc, string tag)
    {
        var bytesNeeded = PdfiumNative.FPDF_GetMetaText(doc, tag, null, 0);
        if (bytesNeeded <= 2) return null;

        var buf = new byte[bytesNeeded];
        fixed (byte* ptr = buf)
        {
            PdfiumNative.FPDF_GetMetaText(doc, tag, ptr, bytesNeeded);
        }

        return System.Text.Encoding.Unicode.GetString(buf, 0, (int)bytesNeeded - 2);
    }

    /// <summary>
    /// Traverses a bookmark tree with cycle detection, depth capping, and page-index bounds validation.
    /// Exposed internally so unit tests can verify circular and deeply nested outline trees deterministically.
    /// </summary>
    public static IReadOnlyList<PdfBookmarkNode> TraverseBookmarks(
        IntPtr parent,
        int pageCount,
        Func<IntPtr, IntPtr> getFirstChild,
        Func<IntPtr, IntPtr> getNextSibling,
        Func<IntPtr, string> getTitle,
        Func<IntPtr, int?> resolvePageIndex,
        HashSet<IntPtr> visited,
        int depth,
        CancellationToken ct = default,
        int maxDepth = MaxBookmarkDepth)
    {
        if (depth >= maxDepth)
            return [];

        var list = new List<PdfBookmarkNode>();
        var current = getFirstChild(parent);
        while (current != IntPtr.Zero)
        {
            ct.ThrowIfCancellationRequested();

            if (!visited.Add(current))
                break;

            var title = getTitle(current);
            var rawIdx = resolvePageIndex(current);
            int? targetPage = rawIdx is int idx && idx >= 0 && idx < pageCount ? idx : null;

            var children = TraverseBookmarks(
                current,
                pageCount,
                getFirstChild,
                getNextSibling,
                getTitle,
                resolvePageIndex,
                visited,
                depth + 1,
                ct,
                maxDepth);
            list.Add(new PdfBookmarkNode(title, targetPage, children));

            current = getNextSibling(current);
        }

        return list;
    }

    private static unsafe IReadOnlyList<PdfBookmarkNode> ReadBookmarkSiblings(
        IntPtr doc,
        IntPtr parent,
        int pageCount,
        HashSet<IntPtr> visited,
        int depth,
        CancellationToken ct)
    {
        return TraverseBookmarks(
            parent,
            pageCount,
            p => PdfiumNative.FPDFBookmark_GetFirstChild(doc, p),
            n => PdfiumNative.FPDFBookmark_GetNextSibling(doc, n),
            ReadBookmarkTitle,
            n => ResolveBookmarkPageIndex(doc, n, pageCount),
            visited,
            depth,
            ct,
            MaxBookmarkDepth);
    }

    private static unsafe string ReadBookmarkTitle(IntPtr bookmark)
    {
        var bytes = PdfiumNative.FPDFBookmark_GetTitle(bookmark, null, 0);
        if (bytes <= 2) return "(Untitled)";

        var buf = new byte[bytes];
        fixed (byte* ptr = buf)
        {
            PdfiumNative.FPDFBookmark_GetTitle(bookmark, ptr, bytes);
        }
        var title = System.Text.Encoding.Unicode.GetString(buf, 0, (int)bytes - 2).Trim();
        return string.IsNullOrEmpty(title) ? "(Untitled)" : title;
    }

    private static int? ResolveBookmarkPageIndex(IntPtr doc, IntPtr bookmark, int pageCount)
    {
        var dest = PdfiumNative.FPDFBookmark_GetDest(doc, bookmark);
        if (dest == IntPtr.Zero)
        {
            var action = PdfiumNative.FPDFBookmark_GetAction(bookmark);
            if (action != IntPtr.Zero && PdfiumNative.FPDFAction_GetType(action) == PdfiumNative.PDFACTION_GOTO)
            {
                dest = PdfiumNative.FPDFAction_GetDest(doc, action);
            }
        }

        if (dest != IntPtr.Zero)
        {
            var idx = PdfiumNative.FPDFDest_GetDestPageIndex(doc, dest);
            if (idx >= 0 && idx < pageCount)
                return idx;
        }

        return null;
    }

    private static void ApplyReadingTheme(Span<byte> bgra, ReadingTheme theme, ReadingColorPalette custom)
    {
        if (theme == ReadingTheme.Dark)
        {
            for (var i = 0; i < bgra.Length; i += 4)
            {
                byte b = bgra[i];
                byte g = bgra[i + 1];
                byte r = bgra[i + 2];

                bgra[i] = (byte)(30 + ((255 - b) * 200) / 255);
                bgra[i + 1] = (byte)(30 + ((255 - g) * 200) / 255);
                bgra[i + 2] = (byte)(30 + ((255 - r) * 200) / 255);
            }
        }
        else if (theme == ReadingTheme.Sepia)
        {
            for (var i = 0; i < bgra.Length; i += 4)
            {
                bgra[i] = (byte)((bgra[i] * 217) >> 8);
                bgra[i + 1] = (byte)((bgra[i + 1] * 237) >> 8);
                bgra[i + 2] = (byte)((bgra[i + 2] * 246) >> 8);
            }
        }
        else if (theme == ReadingTheme.Custom)
        {
            // Remap luminance linearly between ForegroundArgb (at black) and BackgroundArgb (at white)
            int bgR = (int)((custom.BackgroundArgb >> 16) & 0xFF);
            int bgG = (int)((custom.BackgroundArgb >> 8) & 0xFF);
            int bgB = (int)(custom.BackgroundArgb & 0xFF);
            int fgR = (int)((custom.ForegroundArgb >> 16) & 0xFF);
            int fgG = (int)((custom.ForegroundArgb >> 8) & 0xFF);
            int fgB = (int)(custom.ForegroundArgb & 0xFF);

            for (var i = 0; i < bgra.Length; i += 4)
            {
                int b = bgra[i];
                int g = bgra[i + 1];
                int r = bgra[i + 2];
                // Perceptual luminance 0..255 (0=ink, 255=paper)
                int lum = (r * 77 + g * 150 + b * 29) >> 8;
                bgra[i] = (byte)(fgB + ((bgB - fgB) * lum) / 255);
                bgra[i + 1] = (byte)(fgG + ((bgG - fgG) * lum) / 255);
                bgra[i + 2] = (byte)(fgR + ((bgR - fgR) * lum) / 255);
            }
        }
    }

    public void Dispose()
    {
        lock (PdfiumNative.SyncRoot)
        {
            if (_disposed) return;
            _disposed = true;
            if (_docHandle != IntPtr.Zero)
            {
                PdfiumNative.FPDF_CloseDocument(_docHandle);
                _docHandle = IntPtr.Zero;
            }
            if (_pinnedMemHandle.IsAllocated)
            {
                _pinnedMemHandle.Free();
            }
        }
    }
}
