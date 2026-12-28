using System.Buffers;
using WinPdf.Core.Models;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Pooled BGRA8888 bitmap produced by PDFium. Disposing returns the pixel buffer immediately
/// to <see cref="ArrayPool{T}.Shared"/> to keep RAM usage flat across large documents.
/// </summary>
public sealed class RenderedPageBitmap : IDisposable
{
    private byte[]? _buffer;
    private readonly int _byteLength;

    public RenderedPageBitmap(
        int pageIndex,
        int pixelWidth,
        int pixelHeight,
        ReadingTheme theme,
        ReadingColorPalette customPalette,
        int rotationSteps,
        bool cropMargins,
        byte[] pooledBuffer,
        int byteLength,
        bool hideAnnotations = false,
        PageLuminanceGrid? luminanceGrid = null)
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
        _buffer = pooledBuffer;
        _byteLength = byteLength;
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
    public int ByteLength => _byteLength;
    public bool IsDisposed => _buffer is null;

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

    public void Dispose()
    {
        var buf = Interlocked.Exchange(ref _buffer, null);
        if (buf is not null)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
