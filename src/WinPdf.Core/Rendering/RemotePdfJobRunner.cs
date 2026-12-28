using System.Diagnostics;
using System.IO.Pipes;
using WinPdf.Core.Services;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Runs heavy export and OCR operations in a short-lived <c>WinPdf.Worker.exe --job-pipe</c> process
/// when tab isolation is enabled, so memory spikes and native faults stay out of the UI process.
/// Falls back transparently to in-process execution when isolation is disabled or the worker binary is absent.
/// </summary>
public static class RemotePdfJobRunner
{
    public static Task ExportDocxAsync(
        string sourcePdfPath,
        string destinationDocxPath,
        IReadOnlyList<int>? pageIndices = null,
        bool useOcrFallback = true,
        string? ocrLanguageTag = null,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        if (!ShouldIsolate(out var workerExe))
            return PdfExportService.ConvertPdfToDocxAsync(sourcePdfPath, destinationDocxPath, pageIndices, useOcrFallback, ocrLanguageTag, password, progress, ct);

        return RunJobAsync(workerExe!, new WorkerJobRequest
        {
            Command = PdfWorkerCommand.JobExportDocx,
            SourcePath = sourcePdfPath,
            DestinationPath = destinationDocxPath,
            PageIndices = pageIndices?.ToArray(),
            UseOcrFallback = useOcrFallback,
            OcrLanguageTag = ocrLanguageTag,
            Password = password
        }, progress, ct);
    }

    public static Task ExportXlsxAsync(
        string sourcePdfPath,
        string destinationXlsxPath,
        IReadOnlyList<int>? pageIndices = null,
        bool useOcrFallback = true,
        string? ocrLanguageTag = null,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        if (!ShouldIsolate(out var workerExe))
            return PdfExportService.ConvertPdfToXlsxAsync(sourcePdfPath, destinationXlsxPath, pageIndices, useOcrFallback, ocrLanguageTag, password, progress, ct);

        return RunJobAsync(workerExe!, new WorkerJobRequest
        {
            Command = PdfWorkerCommand.JobExportXlsx,
            SourcePath = sourcePdfPath,
            DestinationPath = destinationXlsxPath,
            PageIndices = pageIndices?.ToArray(),
            UseOcrFallback = useOcrFallback,
            OcrLanguageTag = ocrLanguageTag,
            Password = password
        }, progress, ct);
    }

    public static Task ExportPptxAsync(
        string sourcePdfPath,
        string destinationPptxPath,
        IReadOnlyList<int>? pageIndices = null,
        int dpi = 150,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        if (!ShouldIsolate(out var workerExe))
            return PdfExportService.ConvertPdfToPptxAsync(sourcePdfPath, destinationPptxPath, pageIndices, dpi, password, progress, ct);

        return RunJobAsync(workerExe!, new WorkerJobRequest
        {
            Command = PdfWorkerCommand.JobExportPptx,
            SourcePath = sourcePdfPath,
            DestinationPath = destinationPptxPath,
            PageIndices = pageIndices?.ToArray(),
            Dpi = dpi,
            Password = password
        }, progress, ct);
    }

    public static Task ExportTextFileAsync(
        string sourcePdfPath,
        string destinationFilePath,
        PdfTextExportFormat format = PdfTextExportFormat.PlainText,
        IReadOnlyList<int>? pageIndices = null,
        bool useOcrFallback = true,
        string? ocrLanguageTag = null,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        if (!ShouldIsolate(out var workerExe))
            return PdfExportService.ConvertPdfToTextFileAsync(sourcePdfPath, destinationFilePath, format, pageIndices, useOcrFallback, ocrLanguageTag, password, progress, ct);

        return RunJobAsync(workerExe!, new WorkerJobRequest
        {
            Command = PdfWorkerCommand.JobExportText,
            SourcePath = sourcePdfPath,
            DestinationPath = destinationFilePath,
            TextFormat = (int)format,
            PageIndices = pageIndices?.ToArray(),
            UseOcrFallback = useOcrFallback,
            OcrLanguageTag = ocrLanguageTag,
            Password = password
        }, progress, ct);
    }

    public static async Task<SearchablePdfOcrResult> MakeSearchablePdfAsync(
        string sourcePdfPath,
        string destinationPdfPath,
        IReadOnlyList<int>? pageIndices = null,
        string? languageTag = null,
        int dpi = 220,
        bool skipPagesWithExistingText = false,
        string? password = null,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        if (!ShouldIsolate(out var workerExe))
            return await PdfOcrService.MakeSearchablePdfAsync(sourcePdfPath, destinationPdfPath, pageIndices, languageTag, dpi, skipPagesWithExistingText, password, progress, ct).ConfigureAwait(false);

        var final = await RunJobAsync(workerExe!, new WorkerJobRequest
        {
            Command = PdfWorkerCommand.JobOcrSearchable,
            SourcePath = sourcePdfPath,
            DestinationPath = destinationPdfPath,
            PageIndices = pageIndices?.ToArray(),
            OcrLanguageTag = languageTag,
            Dpi = dpi,
            SkipPagesWithExistingText = skipPagesWithExistingText,
            Password = password
        }, progress, ct).ConfigureAwait(false);

        return new SearchablePdfOcrResult(
            final.OcrPagesProcessed,
            final.OcrTotalWordsEmbedded,
            final.OcrCombinedText ?? string.Empty);
    }

    private static bool ShouldIsolate(out string? workerExe)
    {
        if (!AppSettingsStore.Current.IsolateTabs)
        {
            workerExe = null;
            return false;
        }
        var jobWorkerCandidate = Path.Combine(AppContext.BaseDirectory, "WinPdf.JobWorker.exe");
        if (File.Exists(jobWorkerCandidate))
        {
            workerExe = jobWorkerCandidate;
            return true;
        }
        workerExe = RemotePdfDocumentSession.ResolveWorkerExecutablePath();
        return workerExe is not null;
    }

    public static async Task<WorkerJobMessage> RunJobAsync(
        string workerExePath,
        WorkerJobRequest request,
        IProgress<(int Current, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        var pipeName = $"WinPdfJob_{Environment.ProcessId}_{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var psi = new ProcessStartInfo(workerExePath)
        {
            Arguments = $"--job-pipe \"{pipeName}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start WinPdf.Worker.exe for job.");
        Win32JobObject.AssignWorker(proc);

        using var cancelReg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));
            await pipe.WaitForConnectionAsync(connectCts.Token).ConfigureAwait(false);

            await PdfWorkerProtocol.WriteMessageAsync(pipe, request, PdfWorkerJsonContext.Default.WorkerJobRequest, ct).ConfigureAwait(false);

            while (true)
            {
                var msg = await PdfWorkerProtocol.ReadMessageAsync(pipe, PdfWorkerJsonContext.Default.WorkerJobMessage, ct).ConfigureAwait(false)
                    ?? throw new EndOfStreamException("Worker job exited unexpectedly before completing.");

                if (msg.IsProgress)
                {
                    progress?.Report((msg.Current, msg.Total));
                    continue;
                }

                if (!msg.Ok)
                    throw new InvalidOperationException(msg.ErrorMessage ?? "Background PDF job failed.");

                return msg;
            }
        }
        finally
        {
            try
            {
                if (!proc.HasExited && !proc.WaitForExit(1000))
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
            }
        }
    }
}
