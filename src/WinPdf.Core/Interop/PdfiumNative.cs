using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace WinPdf.Core.Interop;

/// <summary>
/// Source-generated, Native-AOT-compatible P/Invoke bindings for PDFium (pdfium.dll).
/// All PDFium calls must be synchronized externally via <see cref="SyncRoot"/> because PDFium is not thread-safe.
/// </summary>
public static partial class PdfiumNative
{
    private const string LibraryName = "pdfium";

    public static readonly Lock SyncRoot = new();
    private static bool _initialized;
    private static readonly List<string> _extraFontDirectories = [];
    private static IntPtr _nativeFontPathArray;
    private static readonly List<IntPtr> _nativeFontPathStrings = [];

    // Render flags
    public const int FPDF_ANNOT = 0x01;
    public const int FPDF_LCD_TEXT = 0x02;
    public const int FPDF_GRAYSCALE = 0x08;
    public const int FPDF_REVERSE_BYTE_ORDER = 0x10;

    // Bitmap format
    public const int FPDFBitmap_BGRA = 4;

    // Search flags
    public const uint FPDF_MATCHCASE = 0x00000001;
    public const uint FPDF_MATCHWHOLEWORD = 0x00000002;

    // Error codes
    public const uint FPDF_ERR_SUCCESS = 0;
    public const uint FPDF_ERR_UNKNOWN = 1;
    public const uint FPDF_ERR_FILE = 2;
    public const uint FPDF_ERR_FORMAT = 3;
    public const uint FPDF_ERR_PASSWORD = 4;
    public const uint FPDF_ERR_SECURITY = 5;
    public const uint FPDF_ERR_PAGE = 6;

    static PdfiumNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(PdfiumNative).Assembly, ResolvePdfium);
    }

    private static IntPtr ResolvePdfium(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;

        if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var handle))
            return handle;

        var baseDir = AppContext.BaseDirectory;
        var rid = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "win-arm64",
            Architecture.X86 => "win-x86",
            _ => "win-x64"
        };

        string[] candidates =
        [
            Path.Combine(baseDir, "pdfium.dll"),
            Path.Combine(baseDir, "runtimes", rid, "native", "pdfium.dll"),
            Path.Combine(baseDir, rid, "pdfium.dll")
        ];

        foreach (var path in candidates)
        {
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out handle))
                return handle;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// Registers additional font directories to pass to PDFium via <c>FPDF_InitLibraryWithConfig</c>
    /// before initialization (in addition to Windows system and per-user font directories).
    /// </summary>
    public static void ConfigureFontDirectories(IEnumerable<string>? directories)
    {
        lock (SyncRoot)
        {
            _extraFontDirectories.Clear();
            if (directories is null) return;
            foreach (var dir in directories)
            {
                if (!string.IsNullOrWhiteSpace(dir))
                    _extraFontDirectories.Add(dir.Trim());
            }
        }
    }

    public static IReadOnlyList<string> GetEffectiveFontDirectories()
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (Directory.Exists(path) && seen.Add(path))
                    dirs.Add(path);
            }
            catch
            {
            }
        }

        lock (SyncRoot)
        {
            foreach (var extra in _extraFontDirectories)
                TryAdd(extra);
        }

        TryAdd(Environment.GetFolderPath(Environment.SpecialFolder.Fonts));
        TryAdd(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts"));
        return dirs;
    }

    public static string DescribeError(uint errorCode) => errorCode switch
    {
        FPDF_ERR_SUCCESS => "No error",
        FPDF_ERR_FILE => "The file could not be found or read from disk.",
        FPDF_ERR_FORMAT => "The file is corrupted, truncated, or not in a supported PDF format.",
        FPDF_ERR_PASSWORD => "A password is required or the supplied password is incorrect.",
        FPDF_ERR_SECURITY => "The document uses an unsupported encryption or security handler.",
        FPDF_ERR_PAGE => "A page in the document could not be decoded or is damaged.",
        _ => $"PDF engine decode failure (code {errorCode})."
    };

    public static unsafe void EnsureInitialized()
    {
        lock (SyncRoot)
        {
            if (_initialized) return;

            var fontDirs = GetEffectiveFontDirectories();
            IntPtr fontArrayPtr = IntPtr.Zero;
            if (fontDirs.Count > 0)
            {
                // Allocate a persistent null-terminated char** array of UTF-8 font directory paths.
                // PDFium retains this pointer until FPDF_DestroyLibrary().
                fontArrayPtr = Marshal.AllocCoTaskMem((fontDirs.Count + 1) * IntPtr.Size);
                for (var i = 0; i < fontDirs.Count; i++)
                {
                    var strPtr = Marshal.StringToCoTaskMemUTF8(fontDirs[i]);
                    _nativeFontPathStrings.Add(strPtr);
                    Marshal.WriteIntPtr(fontArrayPtr, i * IntPtr.Size, strPtr);
                }
                Marshal.WriteIntPtr(fontArrayPtr, fontDirs.Count * IntPtr.Size, IntPtr.Zero);
                _nativeFontPathArray = fontArrayPtr;
            }

            var config = new FPDF_LIBRARY_CONFIG
            {
                Version = 2,
                UserFontPaths = fontArrayPtr,
                Isolate = IntPtr.Zero,
                V8EmbedderSlot = 0
            };
            FPDF_InitLibraryWithConfig(&config);
            _initialized = true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FPDF_LIBRARY_CONFIG
    {
        public int Version;
        public IntPtr UserFontPaths;
        public IntPtr Isolate;
        public uint V8EmbedderSlot;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FS_SIZEF
    {
        public float Width;
        public float Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FS_RECTF
    {
        public float Left;
        public float Top;
        public float Right;
        public float Bottom;
    }

    // Library lifecycle
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void FPDF_InitLibrary();

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe partial void FPDF_InitLibraryWithConfig(FPDF_LIBRARY_CONFIG* config);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void FPDF_DestroyLibrary();

    // Document lifecycle
    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDF_LoadDocument(string filePath, string? password);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe partial IntPtr FPDF_LoadMemDocument(byte* dataBuf, int size, string? password);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void FPDF_CloseDocument(IntPtr document);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial uint FPDF_GetLastError();

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial uint FPDF_GetDocPermissions(IntPtr document);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDF_GetFileVersion(IntPtr document, out int fileVersion);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDF_GetPageCount(IntPtr document);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDF_GetPageSizeByIndexF(IntPtr document, int pageIndex, out FS_SIZEF size);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDF_LoadPage(IntPtr document, int pageIndex);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void FPDF_ClosePage(IntPtr page);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial float FPDF_GetPageWidthF(IntPtr page);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial float FPDF_GetPageHeightF(IntPtr page);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDF_DeviceToPage(
        IntPtr page,
        int startX,
        int startY,
        int sizeX,
        int sizeY,
        int rotate,
        int deviceX,
        int deviceY,
        out double pageX,
        out double pageY);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDF_PageToDevice(
        IntPtr page,
        int startX,
        int startY,
        int sizeX,
        int sizeY,
        int rotate,
        double pageX,
        double pageY,
        out int deviceX,
        out int deviceY);

    // Bitmap rendering
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDFBitmap_Create(int width, int height, int alpha);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe partial IntPtr FPDFBitmap_CreateEx(int width, int height, int format, void* firstScan, int stride);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDFBitmap_GetBuffer(IntPtr bitmap);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFBitmap_GetStride(IntPtr bitmap);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void FPDFBitmap_Destroy(IntPtr bitmap);

    // Metadata
    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe partial uint FPDF_GetMetaText(IntPtr document, string tag, void* buffer, uint buflen);

    // Text extraction & search
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDFText_LoadPage(IntPtr page);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void FPDFText_ClosePage(IntPtr textPage);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFText_CountChars(IntPtr textPage);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe partial int FPDFText_GetText(IntPtr textPage, int startIndex, int count, ushort* result);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFText_CountRects(IntPtr textPage, int startIndex, int count);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFText_GetRect(IntPtr textPage, int rectIndex, out double left, out double top, out double right, out double bottom);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFText_GetCharIndexAtPos(IntPtr textPage, double x, double y, double xTolerance, double yTolerance);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFText_GetCharBox(IntPtr textPage, int index, out double left, out double right, out double bottom, out double top);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial uint FPDFText_GetUnicode(IntPtr textPage, int index);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe partial IntPtr FPDFText_FindStart(IntPtr textPage, ushort* findWhat, uint flags, int startIndex);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFText_FindNext(IntPtr handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFText_GetSchResultIndex(IntPtr handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFText_GetSchCount(IntPtr handle);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void FPDFText_FindClose(IntPtr handle);

    // Bookmarks / Outline
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDFBookmark_GetFirstChild(IntPtr document, IntPtr bookmark);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDFBookmark_GetNextSibling(IntPtr document, IntPtr bookmark);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe partial uint FPDFBookmark_GetTitle(IntPtr bookmark, void* buffer, uint buflen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDFBookmark_GetDest(IntPtr document, IntPtr bookmark);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDFBookmark_GetAction(IntPtr bookmark);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFDest_GetDestPageIndex(IntPtr document, IntPtr dest);

    // Links & Actions
    public const uint PDFACTION_UNSUPPORTED = 0;
    public const uint PDFACTION_GOTO = 1;
    public const uint PDFACTION_REMOTEGOTO = 2;
    public const uint PDFACTION_URI = 3;
    public const uint PDFACTION_LAUNCH = 4;

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDFLink_GetLinkAtPoint(IntPtr page, double x, double y);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDFLink_GetDest(IntPtr document, IntPtr link);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDFLink_GetAction(IntPtr link);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial uint FPDFAction_GetType(IntPtr action);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDFAction_GetDest(IntPtr document, IntPtr action);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe partial uint FPDFAction_GetURIPath(IntPtr document, IntPtr action, void* buffer, uint buflen);

    // Annotations (read existing PDF annotations)
    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFPage_GetAnnotCount(IntPtr page);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr FPDFPage_GetAnnot(IntPtr page, int index);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void FPDFPage_CloseAnnot(IntPtr annot);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFAnnot_GetSubtype(IntPtr annot);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFAnnot_GetRect(IntPtr annot, out FS_RECTF rect);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe partial uint FPDFAnnot_GetStringValue(IntPtr annot, string key, void* buffer, uint buflen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FPDFAnnot_GetColor(IntPtr annot, int type, out uint r, out uint g, out uint b, out uint a);
}
