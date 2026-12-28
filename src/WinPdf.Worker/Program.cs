using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;

namespace WinPdf.Worker;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        string? pipeName = null;
        string? jobPipeName = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--pipe", StringComparison.OrdinalIgnoreCase))
            {
                pipeName = args[i + 1];
                break;
            }
            if (string.Equals(args[i], "--job-pipe", StringComparison.OrdinalIgnoreCase))
            {
                jobPipeName = args[i + 1];
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(jobPipeName))
            return await RunJobModeAsync(jobPipeName).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(pipeName))
            return 2;

        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(10_000).ConfigureAwait(false);
        }
        catch
        {
            return 3;
        }

        PdfiumDocumentSession? session = null;
        MemoryMappedFile? sharedMem = null;
        MemoryMappedViewAccessor? sharedView = null;
        string sharedMemName = $"Local\\WinPdfWorker_{Environment.ProcessId}_{Guid.NewGuid():N}";
        long sharedMemCapacity = 0;

        try
        {
            while (pipe.IsConnected)
            {
                WorkerRequest? req;
                try
                {
                    req = await PdfWorkerProtocol.ReadMessageAsync(pipe, PdfWorkerJsonContext.Default.WorkerRequest).ConfigureAwait(false);
                }
                catch (EndOfStreamException)
                {
                    break;
                }
                catch (IOException)
                {
                    break;
                }

                if (req is null)
                    break;

                if (req.Command == PdfWorkerCommand.Close)
                {
                    await PdfWorkerProtocol.WriteMessageAsync(pipe, new WorkerResponse { Ok = true }, PdfWorkerJsonContext.Default.WorkerResponse).ConfigureAwait(false);
                    break;
                }

                var resp = await HandleRequestAsync(req).ConfigureAwait(false);
                try
                {
                    await PdfWorkerProtocol.WriteMessageAsync(pipe, resp, PdfWorkerJsonContext.Default.WorkerResponse).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    break;
                }
            }
        }
        finally
        {
            sharedView?.Dispose();
            sharedMem?.Dispose();
            session?.Dispose();
        }

        return 0;

        async Task<WorkerResponse> HandleRequestAsync(WorkerRequest req)
        {
            try
            {
                switch (req.Command)
                {
                    case PdfWorkerCommand.Open:
                    {
                        if (string.IsNullOrWhiteSpace(req.FilePath))
                            return Fail("ArgumentException", "FilePath is required.");

                        session?.Dispose();
                        session = await PdfiumDocumentSession.OpenAsync(req.FilePath, req.Password).ConfigureAwait(false);
                        return new WorkerResponse
                        {
                            Ok = true,
                            OpenResult = new WorkerOpenResult
                            {
                                Info = session.Info,
                                Pages = [.. session.Pages],
                                IsPasswordProtected = session.IsPasswordProtected,
                                HoldsFileHandle = session.HoldsFileHandle
                            }
                        };
                    }

                    case PdfWorkerCommand.Render:
                    {
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        if (!req.CropMargins)
                        {
                            var dr = await Task.Run(() => session.RenderPageDirect(
                                req.PageIndex,
                                req.TargetWidthPx,
                                AcquireSharedMemoryPointer,
                                req.Theme,
                                req.RotationSteps,
                                CancellationToken.None,
                                req.CustomPalette,
                                req.HideAnnotations,
                                req.ComputeLuminanceGrid,
                                req.MaxWidthPx,
                                req.MaxMegapixels)).ConfigureAwait(false);

                            return new WorkerResponse
                            {
                                Ok = true,
                                RenderResult = new WorkerRenderResult
                                {
                                    SharedMemoryName = sharedMemName,
                                    PixelWidth = dr.PixelWidth,
                                    PixelHeight = dr.PixelHeight,
                                    ByteLength = dr.ByteLength,
                                    RotationSteps = dr.RotationSteps,
                                    CropMargins = false,
                                    HideAnnotations = dr.HideAnnotations,
                                    Theme = dr.Theme,
                                    CustomPalette = dr.CustomPalette,
                                    LuminanceCells = dr.LuminanceGrid?.CopyCells()
                                }
                            };
                        }

                        using var bmp = await session.RenderPageAsync(
                            req.PageIndex,
                            req.TargetWidthPx,
                            req.Theme,
                            req.RotationSteps,
                            CancellationToken.None,
                            req.CustomPalette,
                            req.CropMargins,
                            req.HideAnnotations,
                            req.ComputeLuminanceGrid,
                            req.MaxWidthPx,
                            req.MaxMegapixels).ConfigureAwait(false);

                        EnsureSharedMemory(bmp.ByteLength);
                        var seg = bmp.GetBufferSegment();
                        sharedView!.WriteArray(0, seg.Array!, seg.Offset, seg.Count);

                        return new WorkerResponse
                        {
                            Ok = true,
                            RenderResult = new WorkerRenderResult
                            {
                                SharedMemoryName = sharedMemName,
                                PixelWidth = bmp.PixelWidth,
                                PixelHeight = bmp.PixelHeight,
                                ByteLength = bmp.ByteLength,
                                RotationSteps = bmp.RotationSteps,
                                CropMargins = bmp.CropMargins,
                                HideAnnotations = bmp.HideAnnotations,
                                Theme = bmp.Theme,
                                CustomPalette = bmp.CustomPalette,
                                LuminanceCells = bmp.LuminanceGrid?.CopyCells()
                            }
                        };
                    }

                    case PdfWorkerCommand.RenderRegion:
                    {
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        var dr = await Task.Run(() => session.RenderPageRegionDirect(
                            req.PageIndex,
                            req.TargetWidthPx,
                            new PdfNormalizedRect(req.ClipX, req.ClipY, req.ClipW, req.ClipH),
                            AcquireSharedMemoryPointer,
                            req.Theme,
                            req.RotationSteps,
                            CancellationToken.None,
                            req.CustomPalette,
                            req.HideAnnotations,
                            req.MaxWidthPx,
                            req.MaxMegapixels)).ConfigureAwait(false);

                        return new WorkerResponse
                        {
                            Ok = true,
                            RenderResult = new WorkerRenderResult
                            {
                                SharedMemoryName = sharedMemName,
                                PixelWidth = dr.PixelWidth,
                                PixelHeight = dr.PixelHeight,
                                ByteLength = dr.ByteLength,
                                RotationSteps = dr.RotationSteps,
                                CropMargins = false,
                                HideAnnotations = dr.HideAnnotations,
                                Theme = dr.Theme,
                                CustomPalette = dr.CustomPalette,
                                LuminanceCells = null
                            }
                        };
                    }

                    case PdfWorkerCommand.TextSelection:
                    {
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        return new WorkerResponse
                        {
                            Ok = true,
                            TextSelectionResult = session.GetTextSelection(req.PageIndex, req.NormX1, req.NormY1, req.NormX2, req.NormY2)
                        };
                    }

                    case PdfWorkerCommand.TextLineAtPoint:
                    {
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        var line = session.GetTextLineAtPoint(req.PageIndex, req.NormX1, req.NormY1);
                        return new WorkerResponse
                        {
                            Ok = true,
                            TextLineResult = line is null
                                ? null
                                : new WorkerTextLineResult
                                {
                                    Bounds = line.Value.Bounds,
                                    Text = line.Value.Text,
                                    EstimatedFontSize = line.Value.EstimatedFontSize
                                }
                        };
                    }

                    case PdfWorkerCommand.LinkAtPoint:
                    {
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        return new WorkerResponse
                        {
                            Ok = true,
                            LinkHitResult = session.GetLinkAtPoint(req.PageIndex, req.NormX1, req.NormY1)
                        };
                    }

                    case PdfWorkerCommand.Bookmarks:
                    {
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        var list = await session.GetBookmarksAsync().ConfigureAwait(false);
                        return new WorkerResponse { Ok = true, BookmarksResult = [.. list] };
                    }

                    case PdfWorkerCommand.Annotations:
                    {
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        var list = await session.GetAnnotationsAsync().ConfigureAwait(false);
                        return new WorkerResponse { Ok = true, AnnotationsResult = [.. list] };
                    }

                    case PdfWorkerCommand.ExtractPageText:
                    {
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        var text = await session.ExtractPageTextAsync(req.PageIndex).ConfigureAwait(false);
                        return new WorkerResponse { Ok = true, PageTextResult = text };
                    }

                    case PdfWorkerCommand.Search:
                    {
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        var matches = await session.SearchAsync(req.Query ?? string.Empty, req.MatchCase, req.MatchWholeWord).ConfigureAwait(false);
                        return new WorkerResponse { Ok = true, SearchResult = [.. matches] };
                    }

                    case PdfWorkerCommand.TrimMemory:
                    {
                        sharedView?.Dispose();
                        sharedMem?.Dispose();
                        sharedView = null;
                        sharedMem = null;
                        sharedMemCapacity = 0;
                        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                        Win32JobObject.TrimCurrentProcessWorkingSet();
                        return new WorkerResponse { Ok = true };
                    }

                    default:
                        return Fail("NotSupportedException", $"Unknown command: {req.Command}");
                }
            }
            catch (PdfPasswordRequiredException ex)
            {
                return Fail("PdfPasswordRequiredException", ex.Message);
            }
            catch (FileNotFoundException ex)
            {
                return Fail("FileNotFoundException", ex.Message);
            }
            catch (Exception ex)
            {
                return Fail(ex.GetType().Name, ex.Message);
            }
        }

        unsafe (IntPtr Pointer, Action Release) AcquireSharedMemoryPointer(int requiredBytes)
        {
            EnsureSharedMemory(requiredBytes);
            var view = sharedView!;
            byte* basePtr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
            var offset = view.PointerOffset;
            return ((IntPtr)(basePtr + offset), () => view.SafeMemoryMappedViewHandle.ReleasePointer());
        }

        void EnsureSharedMemory(int requiredBytes)
        {
            const long ShrinkThresholdBytes = 16L * 1024 * 1024;
            var shouldShrink = sharedMemCapacity > ShrinkThresholdBytes && requiredBytes <= sharedMemCapacity / 3;
            if (!shouldShrink && sharedMem is not null && sharedView is not null && sharedMemCapacity >= requiredBytes)
                return;

            sharedView?.Dispose();
            sharedMem?.Dispose();

            // Give the mapping a new name on resize so the UI always maps the new section cleanly.
            sharedMemName = $"Local\\WinPdfWorker_{Environment.ProcessId}_{Guid.NewGuid():N}";
            sharedMemCapacity = Math.Max(requiredBytes, 4 * 1024 * 1024);
            sharedMem = MemoryMappedFile.CreateNew(sharedMemName, sharedMemCapacity, MemoryMappedFileAccess.ReadWrite);
            sharedView = sharedMem.CreateViewAccessor(0, sharedMemCapacity, MemoryMappedFileAccess.ReadWrite);
        }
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

    private static WorkerResponse Fail(string errorType, string message) => new()
    {
        Ok = false,
        ErrorType = errorType,
        ErrorMessage = message
    };
}
