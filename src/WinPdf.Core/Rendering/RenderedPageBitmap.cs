using System.Buffers;
using WinPdf.Core.Models;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Allocates pixel buffers without power-of-two hoarding for large zoomed pages.
/// Buffers up to 1 MB reuse <see cref="ArrayPool{T}.Shared"/>; larger buffers allocate exact size
/// so they are not rounded up (e.g. 48 MB → 64 MB) or retained indefinitely in pool buckets.
/// </summary>
public static class BitmapBufferPool
{
    public const int PooledThresholdBytes = 1024 * 1024;

    public static byte[] Rent(int byteLength, out bool isPooled)
    {
        if (byteLength <= PooledThresholdBytes)
        {
            isPooled = true;
            return ArrayPool<byte>.Shared.Rent(byteLength);
        }

        isPooled = false;
        return GC.AllocateUninitializedArray<byte>(byteLength);
    }

    public static void Return(byte[] buffer, bool isPooled)
    {
        if (isPooled)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

/// <summary>
/// BGRA8888 bitmap produced by PDFium. Small buffers return to <see cref="ArrayPool{T}.Shared"/>
/// on disposal; large zoomed buffers are exact-sized and released immediately for reclamation.
/// </summary>
public sealed class RenderedPageBitmap : IDisposable
{
    private readonly Lock _gate = new();
    private byte[]? _buffer;
    private readonly int _byteLength;
    private readonly bool _isPooled;

    public RenderedPageBitmap(
        int pageIndex,
        int pixelWidth,
        int pixelHeight,
        ReadingTheme theme,
        ReadingColorPalette customPalette,
        int rotationSteps,
        bool cropMargins,
        byte[] buffer,
        int byteLength,
        bool hideAnnotations = false,
        PageLuminanceGrid? luminanceGrid = null,
        bool isPooled = true)
    {
        PageIndex = pageIndex;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        Theme = theme;
        CustomPalette = customPalette;
        RotationSteps = rotationSteps;
        CropMargins = cropMargins;
        HideAnnotations = hideAnnotations;
        LuminanceGrid = luminanceGrid;
        _buffer = buffer;
        _byteLength = byteLength;
        _isPooled = isPooled;
    }

    public int PageIndex { get; }
    public int PixelWidth { get; }
    public int PixelHeight { get; }
    public ReadingTheme Theme { get; }
    public ReadingColorPalette CustomPalette { get; }
    public int RotationSteps { get; }
    public bool CropMargins { get; }
    public bool HideAnnotations { get; }
    public PageLuminanceGrid? LuminanceGrid { get; }
    public int ByteLength
    {
        get
        {
            lock (_gate) return _buffer is null ? 0 : _byteLength;
        }
    }

    public bool HasPixels
    {
        get
        {
            lock (_gate) return _buffer is not null;
        }
    }

    public bool IsDisposed
    {
        get
        {
            lock (_gate) return _buffer is null;
        }
    }

    /// <summary>
    /// Releases the managed BGRA pixel buffer back to the pool once pixels have been uploaded
    /// to a GPU/UI surface (e.g. WriteableBitmap), keeping lightweight metadata and the luminance grid alive.
    /// Returns the number of resident bytes freed.
    /// </summary>
    public int ReleasePixelBuffer()
    {
        byte[]? buf;
        int freed;
        lock (_gate)
        {
            buf = _buffer;
            if (buf is null) return 0;
            freed = _byteLength;
            _buffer = null;
        }

        BitmapBufferPool.Return(buf, _isPooled);
        return freed;
    }

    public ReadOnlySpan<byte> Pixels
    {
        get
        {
            var buf = _buffer ?? throw new ObjectDisposedException(nameof(RenderedPageBitmap));
            return buf.AsSpan(0, _byteLength);
        }
    }

    public ArraySegment<byte> GetBufferSegment()
    {
        var buf = _buffer ?? throw new ObjectDisposedException(nameof(RenderedPageBitmap));
        return new ArraySegment<byte>(buf, 0, _byteLength);
    }

    /// <summary>
    /// Safely writes the bitmap's BGRA pixels directly to <paramref name="destination"/>
    /// without allocating an intermediate copy, synchronized against concurrent disposal.
    /// Returns false if the bitmap has already been disposed.
    /// </summary>
    public bool TryCopyPixelsTo(Stream destination)
    {
        lock (_gate)
        {
            var buf = _buffer;
            if (buf is null) return false;
            destination.Write(buf, 0, _byteLength);
            return true;
        }
    }

    public void Dispose()
    {
        byte[]? buf;
        lock (_gate)
        {
            buf = _buffer;
            _buffer = null;
        }

        if (buf is not null)
        {
            BitmapBufferPool.Return(buf, _isPooled);
        }
    }
}
