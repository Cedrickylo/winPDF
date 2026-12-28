using System.IO.Pipes;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;

namespace WinPdf.JobWorker;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        string? jobPipeName = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--job-pipe", StringComparison.OrdinalIgnoreCase))
            {
                jobPipeName = args[i + 1];
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(jobPipeName))
            return 2;

        return await RunJobModeAsync(jobPipeName).ConfigureAwait(false);
    }

    private static async Task<int> RunJobModeAsync(string pipeName)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(10_000).ConfigureAwait(false);
        }
        catch
        {
            return 3;
        }

        try
        {
            var req = await PdfWorkerProtocol.ReadMessageAsync(pipe, PdfWorkerJsonContext.Default.WorkerJobRequest).ConfigureAwait(false);
            if (req is null) return 4;

            var progressGate = new SemaphoreSlim(1, 1);
            var progress = new Progress<(int Current, int Total)>(p =>
            {
                _ = Task.Run(async () =>
                {
                    if (!await progressGate.WaitAsync(0).ConfigureAwait(false)) return;
                    try
                    {
                        if (!pipe.IsConnected) return;
                        await PdfWorkerProtocol.WriteMessageAsync(pipe, new WorkerJobMessage
                        {
                            IsProgress = true,
                            Current = p.Current,
                            Total = p.Total
                        }, PdfWorkerJsonContext.Default.WorkerJobMessage).ConfigureAwait(false);
                    }
                    catch { }
                    finally { progressGate.Release(); }
                });
            });

            WorkerJobMessage result;
            try
            {
                switch (req.Command)
                {
                    case PdfWorkerCommand.JobExportDocx:
                        await PdfExportService.ConvertPdfToDocxAsync(req.SourcePath, req.DestinationPath, req.PageIndices, req.UseOcrFallback, req.OcrLanguageTag, req.Password, progress).ConfigureAwait(false);
                        result = new WorkerJobMessage { Ok = true };
                        break;

                    case PdfWorkerCommand.JobExportXlsx:
                        await PdfExportService.ConvertPdfToXlsxAsync(req.SourcePath, req.DestinationPath, req.PageIndices, req.UseOcrFallback, req.OcrLanguageTag, req.Password, progress).ConfigureAwait(false);
                        result = new WorkerJobMessage { Ok = true };
                        break;

                    case PdfWorkerCommand.JobExportPptx:
                        await PdfExportService.ConvertPdfToPptxAsync(req.SourcePath, req.DestinationPath, req.PageIndices, req.Dpi, req.Password, progress).ConfigureAwait(false);
                        result = new WorkerJobMessage { Ok = true };
                        break;

                    case PdfWorkerCommand.JobExportText:
                        await PdfExportService.ConvertPdfToTextFileAsync(req.SourcePath, req.DestinationPath, (PdfTextExportFormat)req.TextFormat, req.PageIndices, req.UseOcrFallback, req.OcrLanguageTag, req.Password, progress).ConfigureAwait(false);
                        result = new WorkerJobMessage { Ok = true };
                        break;

                    case PdfWorkerCommand.JobOcrSearchable:
                        var ocr = await PdfOcrService.MakeSearchablePdfAsync(req.SourcePath, req.DestinationPath, req.PageIndices, req.OcrLanguageTag, req.Dpi, req.SkipPagesWithExistingText, req.Password, progress).ConfigureAwait(false);
                        result = new WorkerJobMessage
                        {
                            Ok = true,
                            OcrPagesProcessed = ocr.PagesProcessed,
                            OcrTotalWordsEmbedded = ocr.TotalWordsEmbedded,
                            OcrCombinedText = ocr.CombinedText
                        };
                        break;

                    default:
                        result = new WorkerJobMessage { Ok = false, ErrorMessage = $"Unknown job command: {req.Command}" };
                        break;
                }
            }
            catch (Exception ex)
            {
                result = new WorkerJobMessage { Ok = false, ErrorMessage = ex.Message };
            }

            await progressGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await PdfWorkerProtocol.WriteMessageAsync(pipe, result, PdfWorkerJsonContext.Default.WorkerJobMessage).ConfigureAwait(false);
            }
            finally
            {
                progressGate.Release();
            }

            return result.Ok ? 0 : 1;
        }
        catch
        {
            return 5;
        }
    }
}
