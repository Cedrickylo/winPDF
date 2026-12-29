using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinPdf.Core.Models;

namespace WinPdf.Core.Rendering;

/// <summary>
/// AOT/trim-safe length-prefixed JSON IPC protocol shared between WinPdf.App and WinPdf.Worker.
/// Rendered BGRA bitmaps are transferred via a shared <see cref="System.IO.MemoryMappedFiles.MemoryMappedFile"/>
/// rather than over the pipe.
/// </summary>
public static class PdfWorkerProtocol
{
    public const int MaxMessageBytes = 32 * 1024 * 1024;

    public static async Task WriteMessageAsync<T>(Stream stream, T message, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, CancellationToken ct = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, typeInfo);
        if (payload.Length > MaxMessageBytes)
            throw new InvalidOperationException($"IPC payload ({payload.Length} bytes) exceeds limit.");

        var lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, payload.Length);
        await stream.WriteAsync(lenBuf, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static void WriteMessage<T>(Stream stream, T message, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, typeInfo);
        if (payload.Length > MaxMessageBytes)
            throw new InvalidOperationException($"IPC payload ({payload.Length} bytes) exceeds limit.");

        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, payload.Length);
        stream.Write(lenBuf);
        stream.Write(payload);
        stream.Flush();
    }

    public static async Task<T?> ReadMessageAsync<T>(Stream stream, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, CancellationToken ct = default)
    {
        var lenBuf = new byte[4];
        var read = await ReadExactOrEofAsync(stream, lenBuf, ct).ConfigureAwait(false);
        if (read == 0) return default;
        if (read < 4) throw new EndOfStreamException("Truncated IPC frame header.");

        var length = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (length <= 0 || length > MaxMessageBytes)
            throw new InvalidDataException($"Invalid IPC frame length: {length}.");

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize(payload, typeInfo);
    }

    public static T? ReadMessage<T>(Stream stream, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        var read = ReadExactOrEof(stream, lenBuf);
        if (read == 0) return default;
        if (read < 4) throw new EndOfStreamException("Truncated IPC frame header.");

        var length = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (length <= 0 || length > MaxMessageBytes)
            throw new InvalidDataException($"Invalid IPC frame length: {length}.");

        var payload = new byte[length];
        stream.ReadExactly(payload);
        return JsonSerializer.Deserialize(payload, typeInfo);
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (n == 0) return total;
            total += n;
        }
        return total;
    }

    private static int ReadExactOrEof(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer[total..]);
            if (n == 0) return total;
            total += n;
        }
        return total;
    }
}

public static class PdfWorkerCommand
{
    public const string Open = "open";
    public const string Render = "render";
    public const string RenderRegion = "renderRegion";
    public const string TextSelection = "textSelection";
    public const string TextLineAtPoint = "textLineAtPoint";
    public const string LinkAtPoint = "linkAtPoint";
    public const string Bookmarks = "bookmarks";
    public const string Annotations = "annotations";
    public const string ExtractPageText = "extractPageText";
    public const string Search = "search";
    public const string TrimMemory = "trimMemory";
    public const string CloseDocument = "closeDocument";
    public const string Close = "close";

    // Short-lived heavy job commands (run via --job-pipe, then worker exits)
    public const string JobExportDocx = "jobExportDocx";
    public const string JobExportXlsx = "jobExportXlsx";
    public const string JobExportPptx = "jobExportPptx";
    public const string JobExportText = "jobExportText";
    public const string JobOcrSearchable = "jobOcrSearchable";
}

public sealed class WorkerJobRequest
{
    public string Command { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public int[]? PageIndices { get; set; }
    public bool UseOcrFallback { get; set; } = true;
    public string? OcrLanguageTag { get; set; }
    public string? Password { get; set; }
    public int Dpi { get; set; } = 150;
    public int TextFormat { get; set; }
    public bool SkipPagesWithExistingText { get; set; }
}

public sealed class WorkerJobMessage
{
    public bool IsProgress { get; set; }
    public int Current { get; set; }
    public int Total { get; set; }
    public bool Ok { get; set; }
    public string? ErrorMessage { get; set; }
    public int OcrPagesProcessed { get; set; }
    public int OcrTotalWordsEmbedded { get; set; }
    public string? OcrCombinedText { get; set; }
}

public sealed class WorkerRequest
{
    public string Command { get; set; } = string.Empty;
    public int DocumentId { get; set; }
    public string? FilePath { get; set; }
    public string? Password { get; set; }
    public int PageIndex { get; set; }
    public int TargetWidthPx { get; set; }
    public ReadingTheme Theme { get; set; }
    public int RotationSteps { get; set; }
    public ReadingColorPalette? CustomPalette { get; set; }
    public bool CropMargins { get; set; }
    public bool HideAnnotations { get; set; }
    public bool Grayscale { get; set; }
    public bool ComputeLuminanceGrid { get; set; } = true;
    public int MaxWidthPx { get; set; } = 2560;
    public double MaxMegapixels { get; set; } = 8.0;
    public double ClipX { get; set; }
    public double ClipY { get; set; }
    public double ClipW { get; set; } = 1.0;
    public double ClipH { get; set; } = 1.0;
    public double NormX1 { get; set; }
    public double NormY1 { get; set; }
    public double NormX2 { get; set; }
    public double NormY2 { get; set; }
    public bool PreserveLineBreaks { get; set; }
    public bool ExpandToWord { get; set; }
    public string? Query { get; set; }
    public bool MatchCase { get; set; }
    public bool MatchWholeWord { get; set; }
}

public sealed class WorkerResponse
{
    public bool Ok { get; set; }
    public string? ErrorType { get; set; }
    public string? ErrorMessage { get; set; }
    public WorkerOpenResult? OpenResult { get; set; }
    public WorkerRenderResult? RenderResult { get; set; }
    public PdfTextSelectionResult? TextSelectionResult { get; set; }
    public WorkerTextLineResult? TextLineResult { get; set; }
    public PdfLinkHit? LinkHitResult { get; set; }
    public List<PdfBookmarkNode>? BookmarksResult { get; set; }
    public List<PdfAnnotationSummary>? AnnotationsResult { get; set; }
    public string? PageTextResult { get; set; }
    public List<SearchMatch>? SearchResult { get; set; }
}

public sealed class WorkerOpenResult
{
    public int DocumentId { get; set; }
    public required PdfDocumentInfo Info { get; set; }
    public required List<PdfPageInfo> Pages { get; set; }
    public bool IsPasswordProtected { get; set; }
    public uint RawPermissions { get; set; } = 0xFFFFFFFFu;
    public bool HoldsFileHandle { get; set; }
}

public sealed class WorkerRenderResult
{
    public required string SharedMemoryName { get; set; }
    public int PixelWidth { get; set; }
    public int PixelHeight { get; set; }
    public int ByteLength { get; set; }
    public int RotationSteps { get; set; }
    public bool CropMargins { get; set; }
    public bool HideAnnotations { get; set; }
    public ReadingTheme Theme { get; set; }
    public ReadingColorPalette CustomPalette { get; set; }
    public byte[]? LuminanceCells { get; set; }
}

public sealed class WorkerTextLineResult
{
    public PdfNormalizedRect Bounds { get; set; }
    public required string Text { get; set; }
    public double EstimatedFontSize { get; set; }
}

[JsonSerializable(typeof(WorkerRequest))]
[JsonSerializable(typeof(WorkerResponse))]
[JsonSerializable(typeof(WorkerJobRequest))]
[JsonSerializable(typeof(WorkerJobMessage))]
public partial class PdfWorkerJsonContext : JsonSerializerContext;
