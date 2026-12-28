using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace WinPdf.ShellExt;

public enum WTS_ALPHATYPE : uint
{
    WTSAT_UNKNOWN = 0,
    WTSAT_RGB = 1,
    WTSAT_ARGB = 2
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("B824B49D-22AC-4161-AC8A-9916E8FA3F7F")]
public interface IInitializeWithStream
{
    [PreserveSig]
    int Initialize(IStream pstream, uint grfMode);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("E357FCCD-A995-4576-B01F-234630154E96")]
public interface IThumbnailProvider
{
    [PreserveSig]
    int GetThumbnail(uint cx, out IntPtr phbmp, out WTS_ALPHATYPE pdwAlpha);
}

/// <summary>
/// Lightweight File Explorer PDF thumbnail provider using the bundled pdfium.dll.
/// Renders page 1 into a 32-bpp DIB HBITMAP; File Explorer overlays the small WinPDF
/// icon in the bottom-right corner via the TypeOverlay CLSID value.
/// </summary>
[ComVisible(true)]
[Guid("E5B4C2A1-7D3F-4B9E-8F6A-2C4D9E1A3B5F")]
[ClassInterface(ClassInterfaceType.None)]
public sealed class PdfThumbnailProvider : IInitializeWithStream, IThumbnailProvider
{
    private const int S_OK = 0;
    private const int E_FAIL = unchecked((int)0x80004005);
    private const int MaxStreamBytes = 64 * 1024 * 1024;
    private const int FPDFBitmap_BGRA = 4;
    private const int FPDF_ANNOT = 0x01;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    private static readonly Lock PdfiumLock = new();
    private static bool _pdfiumLoaded;
    private byte[]? _pdfBytes;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BITMAPINFO pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);

    [DllImport("pdfium.dll")]
    private static extern void FPDF_InitLibrary();

    [DllImport("pdfium.dll")]
    private static extern unsafe IntPtr FPDF_LoadMemDocument(byte* dataBuf, int size, [MarshalAs(UnmanagedType.LPStr)] string? password);

    [DllImport("pdfium.dll")]
    private static extern void FPDF_CloseDocument(IntPtr document);

    [DllImport("pdfium.dll")]
    private static extern int FPDF_GetPageCount(IntPtr document);

    [DllImport("pdfium.dll")]
    private static extern IntPtr FPDF_LoadPage(IntPtr document, int pageIndex);

    [DllImport("pdfium.dll")]
    private static extern void FPDF_ClosePage(IntPtr page);

    [DllImport("pdfium.dll")]
    private static extern double FPDF_GetPageWidth(IntPtr page);

    [DllImport("pdfium.dll")]
    private static extern double FPDF_GetPageHeight(IntPtr page);

    [DllImport("pdfium.dll")]
    private static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, IntPtr firstScan, int stride);

    [DllImport("pdfium.dll")]
    private static extern void FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);

    [DllImport("pdfium.dll")]
    private static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [DllImport("pdfium.dll")]
    private static extern void FPDFBitmap_Destroy(IntPtr bitmap);

    private static void EnsurePdfiumInitialized()
    {
        if (_pdfiumLoaded) return;
        var baseDir = Path.GetDirectoryName(typeof(PdfThumbnailProvider).Assembly.Location) ?? AppContext.BaseDirectory;
        var pdfiumPath = Path.Combine(baseDir, "pdfium.dll");
        if (File.Exists(pdfiumPath))
        {
            _ = LoadLibraryW(pdfiumPath);
        }
        FPDF_InitLibrary();
        _pdfiumLoaded = true;
    }

    public int Initialize(IStream pstream, uint grfMode)
    {
        try
        {
            pstream.Stat(out var stat, 1 /* STATFLAG_NONAME */);
            if (stat.cbSize <= 0 || stat.cbSize > MaxStreamBytes)
                return E_FAIL;

            var length = (int)stat.cbSize;
            var buffer = new byte[length];
            var totalRead = 0;
            var chunk = new byte[Math.Min(65536, length)];
            var readPtr = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                while (totalRead < length)
                {
                    var toRead = Math.Min(chunk.Length, length - totalRead);
                    pstream.Read(chunk, toRead, readPtr);
                    var bytesRead = Marshal.ReadInt32(readPtr);
                    if (bytesRead <= 0) break;
                    Buffer.BlockCopy(chunk, 0, buffer, totalRead, bytesRead);
                    totalRead += bytesRead;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(readPtr);
            }

            if (totalRead <= 0)
                return E_FAIL;

            if (totalRead != length)
                Array.Resize(ref buffer, totalRead);

            _pdfBytes = buffer;
            return S_OK;
        }
        catch
        {
            return E_FAIL;
        }
    }

    public unsafe int GetThumbnail(uint cx, out IntPtr phbmp, out WTS_ALPHATYPE pdwAlpha)
    {
        phbmp = IntPtr.Zero;
        pdwAlpha = WTS_ALPHATYPE.WTSAT_UNKNOWN;

        var data = _pdfBytes;
        if (data is null || data.Length == 0 || cx == 0)
            return E_FAIL;

        try
        {
            lock (PdfiumLock)
            {
                EnsurePdfiumInitialized();

                fixed (byte* ptr = data)
                {
                    var doc = FPDF_LoadMemDocument(ptr, data.Length, null);
                    if (doc == IntPtr.Zero)
                        return E_FAIL;

                    try
                    {
                        if (FPDF_GetPageCount(doc) <= 0)
                            return E_FAIL;

                        var page = FPDF_LoadPage(doc, 0);
                        if (page == IntPtr.Zero)
                            return E_FAIL;

                        try
                        {
                            var pageW = Math.Max(1.0, FPDF_GetPageWidth(page));
                            var pageH = Math.Max(1.0, FPDF_GetPageHeight(page));
                            var scale = cx / Math.Max(pageW, pageH);
                            var width = Math.Clamp((int)Math.Round(pageW * scale), 16, (int)Math.Clamp(cx, 16u, 1024u));
                            var height = Math.Clamp((int)Math.Round(pageH * scale), 16, (int)Math.Clamp(cx, 16u, 1024u));
                            var stride = width * 4;

                            var bmi = new BITMAPINFO
                            {
                                bmiHeader = new BITMAPINFOHEADER
                                {
                                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                                    biWidth = width,
                                    biHeight = -height, // top-down DIB
                                    biPlanes = 1,
                                    biBitCount = 32,
                                    biCompression = BI_RGB,
                                    biSizeImage = (uint)(stride * height)
                                }
                            };

                            var hbmp = CreateDIBSection(IntPtr.Zero, ref bmi, DIB_RGB_COLORS, out var ppvBits, IntPtr.Zero, 0);
                            if (hbmp == IntPtr.Zero || ppvBits == IntPtr.Zero)
                                return E_FAIL;

                            var pdfBmp = FPDFBitmap_CreateEx(width, height, FPDFBitmap_BGRA, ppvBits, stride);
                            if (pdfBmp == IntPtr.Zero)
                                return E_FAIL;

                            try
                            {
                                FPDFBitmap_FillRect(pdfBmp, 0, 0, width, height, 0xFFFFFFFF);
                                FPDF_RenderPageBitmap(pdfBmp, page, 0, 0, width, height, 0, FPDF_ANNOT);
                            }
                            finally
                            {
                                FPDFBitmap_Destroy(pdfBmp);
                            }

                            phbmp = hbmp;
                            pdwAlpha = WTS_ALPHATYPE.WTSAT_RGB;
                            return S_OK;
                        }
                        finally
                        {
                            FPDF_ClosePage(page);
                        }
                    }
                    finally
                    {
                        FPDF_CloseDocument(doc);
                    }
                }
            }
        }
        catch
        {
            return E_FAIL;
        }
    }
}
