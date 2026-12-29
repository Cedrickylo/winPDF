using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using WinPdf.Core.Services;

namespace WinPdf.App.ViewModels;

public enum BatchToolKind
{
    MergePdf = 0,
    SplitPdf = 1,
    CompressPdf = 2,
    WordToPdf = 3,
    ExcelToPdf = 4,
    PptToPdf = 5,
    ImageToPdf = 6,
    RtfToPdf = 7,
    TextToPdf = 8,
    PdfToWord = 9,
    PdfToExcel = 10,
    PdfToPpt = 11,
    PdfToImage = 12,
    PdfToText = 13,
    PdfToPng = 14,
    PdfToJpeg = 15,
    PdfToHtml = 16,
    PdfToXml = 17,
    PdfToRtf = 18,
    ProtectPdf = 19
}

public enum BatchItemStatus
{
    Ready = 0,
    Processing = 1,
    Succeeded = 2,
    Failed = 3
}

public sealed record BatchToolDescriptor(
    BatchToolKind Kind,
    string Title,
    string Subtitle,
    string PrimaryButtonLabel,
    string[] AcceptedExtensions,
    string ExtensionsDisplay,
    bool AcceptsPdfInput,
    bool ShowPageCountColumn,
    bool ShowRangeColumn,
    bool ShowSplitColumn,
    bool ShowSizeColumns,
    bool SupportsReorder);

public static class BatchToolCatalog
{
    private static readonly Dictionary<BatchToolKind, BatchToolDescriptor> Descriptors = new()
    {
        [BatchToolKind.MergePdf] = new(
            BatchToolKind.MergePdf,
            "Merge PDF",
            "Combine multiple PDF documents into a single PDF in your chosen order",
            "Merge",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: true,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: true),

        [BatchToolKind.SplitPdf] = new(
            BatchToolKind.SplitPdf,
            "Split PDF",
            "Split one or more PDF files by fixed page count or custom page ranges",
            "Split",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: false,
            ShowSplitColumn: true,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.CompressPdf] = new(
            BatchToolKind.CompressPdf,
            "Compress PDF",
            "Reduce PDF file sizes offline with lossless or image-optimized compression",
            "Compress",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: false,
            ShowRangeColumn: false,
            ShowSplitColumn: false,
            ShowSizeColumns: true,
            SupportsReorder: false),

        [BatchToolKind.ProtectPdf] = new(
            BatchToolKind.ProtectPdf,
            "Protect PDF",
            "Lock PDFs with open passwords and permission restrictions (printing, editing, copying, forms)",
            "Protect",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: false,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.WordToPdf] = new(
            BatchToolKind.WordToPdf,
            "Word to PDF",
            "Batch convert Word (.docx) documents into PDF files completely offline",
            "Convert",
            [".docx"],
            ".docx",
            AcceptsPdfInput: false,
            ShowPageCountColumn: false,
            ShowRangeColumn: false,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.ExcelToPdf] = new(
            BatchToolKind.ExcelToPdf,
            "Excel to PDF",
            "Batch convert Excel (.xlsx) spreadsheets into landscape PDF documents",
            "Convert",
            [".xlsx"],
            ".xlsx",
            AcceptsPdfInput: false,
            ShowPageCountColumn: false,
            ShowRangeColumn: false,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.PptToPdf] = new(
            BatchToolKind.PptToPdf,
            "PowerPoint to PDF",
            "Batch convert PowerPoint (.pptx) presentations into PDF slides",
            "Convert",
            [".pptx"],
            ".pptx",
            AcceptsPdfInput: false,
            ShowPageCountColumn: false,
            ShowRangeColumn: false,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.ImageToPdf] = new(
            BatchToolKind.ImageToPdf,
            "Image to PDF",
            "Convert images to separate PDFs or combine them into a single multi-page PDF",
            "Convert",
            [".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif", ".webp"],
            ".png, .jpg, .bmp, .tif, .webp",
            AcceptsPdfInput: false,
            ShowPageCountColumn: false,
            ShowRangeColumn: false,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: true),

        [BatchToolKind.RtfToPdf] = new(
            BatchToolKind.RtfToPdf,
            "RTF to PDF",
            "Batch convert Rich Text Format (.rtf) documents into PDF files",
            "Convert",
            [".rtf"],
            ".rtf",
            AcceptsPdfInput: false,
            ShowPageCountColumn: false,
            ShowRangeColumn: false,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.TextToPdf] = new(
            BatchToolKind.TextToPdf,
            "Text to PDF",
            "Batch convert plain text (.txt), Markdown (.md), and CSV (.csv) files to PDF",
            "Convert",
            [".txt", ".md", ".csv"],
            ".txt, .md, .csv",
            AcceptsPdfInput: false,
            ShowPageCountColumn: false,
            ShowRangeColumn: false,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.PdfToWord] = new(
            BatchToolKind.PdfToWord,
            "PDF to Word",
            "Batch convert PDFs to editable Word (.docx) documents with optional Windows OCR",
            "Convert",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: true,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.PdfToExcel] = new(
            BatchToolKind.PdfToExcel,
            "PDF to Excel",
            "Extract tables and structured text from PDFs into Excel (.xlsx) workbooks",
            "Convert",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: true,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.PdfToPpt] = new(
            BatchToolKind.PdfToPpt,
            "PDF to PowerPoint",
            "Render PDF pages cleanly onto PowerPoint (.pptx) presentation slides",
            "Convert",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: true,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.PdfToImage] = new(
            BatchToolKind.PdfToImage,
            "PDF to Image",
            "Batch export PDF pages to PNG, JPEG, BMP, or TIFF images with custom DPI and color",
            "Convert",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: true,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.PdfToText] = new(
            BatchToolKind.PdfToText,
            "PDF to TXT & Formats",
            "Batch export PDFs to Plain Text (.txt), Markdown, RTF, HTML, or XML with optional OCR",
            "Convert",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: true,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.PdfToPng] = new(
            BatchToolKind.PdfToPng,
            "PDF to PNG",
            "Batch export PDF pages to lossless PNG images with custom DPI, layout, and color",
            "Convert",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: true,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.PdfToJpeg] = new(
            BatchToolKind.PdfToJpeg,
            "PDF to JPEG",
            "Batch export PDF pages to compact JPEG images with custom DPI, layout, and color",
            "Convert",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: true,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.PdfToHtml] = new(
            BatchToolKind.PdfToHtml,
            "PDF to Web Pages",
            "Batch convert PDF documents into clean HTML (.html) web pages with optional OCR",
            "Convert",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: true,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.PdfToXml] = new(
            BatchToolKind.PdfToXml,
            "PDF to XML",
            "Batch export structured PDF text and layout into XML (.xml) documents",
            "Convert",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: true,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false),

        [BatchToolKind.PdfToRtf] = new(
            BatchToolKind.PdfToRtf,
            "PDF to RTF",
            "Batch convert PDF documents into Rich Text Format (.rtf) files with optional OCR",
            "Convert",
            [".pdf"],
            ".pdf",
            AcceptsPdfInput: true,
            ShowPageCountColumn: true,
            ShowRangeColumn: true,
            ShowSplitColumn: false,
            ShowSizeColumns: false,
            SupportsReorder: false)
    };

    public static BatchToolDescriptor Get(BatchToolKind kind) => Descriptors[kind];

    public static bool AcceptsFile(BatchToolKind kind, string filePath)
    {
        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext)) return false;
        return Descriptors[kind].AcceptedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}

public sealed partial class BatchQueueItem : ObservableObject
{
    public BatchQueueItem(string filePath, BatchToolDescriptor descriptor, int pageCount = 0)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        ExtensionBadge = ComputeBadge(filePath);
        FileSizeBytes = File.Exists(filePath) ? new FileInfo(filePath).Length : 0;
        FileSizeDisplay = BatchToolCatalog.FormatBytes(FileSizeBytes);
        Descriptor = descriptor;
        PageCount = pageCount;
        PageRangeText = "All";
        SplitExpression = "1";
        StatusText = "Ready";
    }

    public string FilePath { get; }
    public string FileName { get; }
    public string ExtensionBadge { get; }
    public long FileSizeBytes { get; }
    public string FileSizeDisplay { get; }
    public BatchToolDescriptor Descriptor { get; }

    /// <summary>Optional current/owner password supplied by the user for already-protected PDF inputs.</summary>
    public string? InputPassword { get; set; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageCountDisplay))]
    public partial int PageCount { get; set; }

    [ObservableProperty]
    public partial string PageRangeText { get; set; } = "All";

    [ObservableProperty]
    public partial string SplitExpression { get; set; } = "1";

    [ObservableProperty]
    public partial string CompressedSizeDisplay { get; set; } = "—";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReadyVisibility))]
    [NotifyPropertyChangedFor(nameof(IsProcessing))]
    [NotifyPropertyChangedFor(nameof(IsProcessingVisibility))]
    [NotifyPropertyChangedFor(nameof(IsSucceededVisibility))]
    [NotifyPropertyChangedFor(nameof(IsFailedVisibility))]
    [NotifyPropertyChangedFor(nameof(CanOpenOutputVisibility))]
    public partial BatchItemStatus Status { get; set; } = BatchItemStatus.Ready;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Ready";

    [ObservableProperty]
    public partial string? ErrorTooltip { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenOutputVisibility))]
    [NotifyPropertyChangedFor(nameof(OutputIsPdf))]
    public partial string? OutputPath { get; set; }

    [ObservableProperty]
    public partial bool IsOutputDirectory { get; set; }

    public string PageCountDisplay => PageCount > 0 ? PageCount.ToString() : "—";
    public bool OutputIsPdf => !string.IsNullOrWhiteSpace(OutputPath) &&
                               !IsOutputDirectory &&
                               string.Equals(Path.GetExtension(OutputPath), ".pdf", StringComparison.OrdinalIgnoreCase);

    public bool IsProcessing => Status == BatchItemStatus.Processing;
    public Visibility IsReadyVisibility => Status == BatchItemStatus.Ready ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IsProcessingVisibility => Status == BatchItemStatus.Processing ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IsSucceededVisibility => Status == BatchItemStatus.Succeeded ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IsFailedVisibility => Status == BatchItemStatus.Failed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CanOpenOutputVisibility => Status == BatchItemStatus.Succeeded && !string.IsNullOrWhiteSpace(OutputPath)
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility PageCountColumnVisibility => Descriptor.ShowPageCountColumn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RangeColumnVisibility => Descriptor.ShowRangeColumn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SplitColumnVisibility => Descriptor.ShowSplitColumn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SizeColumnsVisibility => Descriptor.ShowSizeColumns ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReorderButtonsVisibility => Descriptor.SupportsReorder ? Visibility.Visible : Visibility.Collapsed;

    private static string ComputeBadge(string filePath)
    {
        var ext = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(ext)) return "FILE";
        return ext.Length > 4 ? ext[..4] : ext;
    }
}
