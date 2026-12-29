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
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--pipe", StringComparison.OrdinalIgnoreCase))
            {
                pipeName = args[i + 1];
                break;
            }
        }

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

        var sessions = new Dictionary<int, PdfiumDocumentSession>();
        var nextDocumentId = 1;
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
            foreach (var s in sessions.Values)
            {
                try { s.Dispose(); } catch { }
            }
            sessions.Clear();
        }

        return 0;

        PdfiumDocumentSession? GetSession(int documentId)
        {
            if (sessions.TryGetValue(documentId, out var found))
                return found;
            // Backward compatibility for callers leaving DocumentId at default 0 with a single open doc.
            if (documentId == 0 && sessions.Count == 1)
            {
                foreach (var only in sessions.Values)
                    return only;
            }
            return null;
        }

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

                        var newSession = await PdfiumDocumentSession.OpenAsync(req.FilePath, req.Password).ConfigureAwait(false);
                        var docId = nextDocumentId++;
                        sessions[docId] = newSession;
                        return new WorkerResponse
                        {
                            Ok = true,
                            OpenResult = new WorkerOpenResult
                            {
                                DocumentId = docId,
                                Info = newSession.Info,
                                Pages = [.. newSession.Pages],
                                IsPasswordProtected = newSession.IsPasswordProtected,
                                RawPermissions = newSession.Permissions.RawFlags,
                                HoldsFileHandle = newSession.HoldsFileHandle
                            }
                        };
                    }

                    case PdfWorkerCommand.CloseDocument:
                    {
                        if (sessions.Remove(req.DocumentId, out var toClose))
                        {
                            toClose.Dispose();
                        }
                        else if (req.DocumentId == 0 && sessions.Count == 1)
                        {
                            foreach (var only in sessions.Values)
                                only.Dispose();
                            sessions.Clear();
                        }
                        return new WorkerResponse { Ok = true };
                    }

                    case PdfWorkerCommand.Render:
                    {
                        var session = GetSession(req.DocumentId);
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
                                req.MaxMegapixels,
                                req.Grayscale)).ConfigureAwait(false);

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
                            req.MaxMegapixels,
                            req.Grayscale).ConfigureAwait(false);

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
                        var session = GetSession(req.DocumentId);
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
                        var session = GetSession(req.DocumentId);
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        return new WorkerResponse
                        {
                            Ok = true,
                            TextSelectionResult = session.GetTextSelection(
                                req.PageIndex,
                                req.NormX1,
                                req.NormY1,
                                req.NormX2,
                                req.NormY2,
                                req.PreserveLineBreaks,
                                req.ExpandToWord)
                        };
                    }

                    case PdfWorkerCommand.TextLineAtPoint:
                    {
                        var session = GetSession(req.DocumentId);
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
                        var session = GetSession(req.DocumentId);
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        return new WorkerResponse
                        {
                            Ok = true,
                            LinkHitResult = session.GetLinkAtPoint(req.PageIndex, req.NormX1, req.NormY1)
                        };
                    }

                    case PdfWorkerCommand.Bookmarks:
                    {
                        var session = GetSession(req.DocumentId);
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        var list = await session.GetBookmarksAsync().ConfigureAwait(false);
                        return new WorkerResponse { Ok = true, BookmarksResult = [.. list] };
                    }

                    case PdfWorkerCommand.Annotations:
                    {
                        var session = GetSession(req.DocumentId);
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        var list = await session.GetAnnotationsAsync().ConfigureAwait(false);
                        return new WorkerResponse { Ok = true, AnnotationsResult = [.. list] };
                    }

                    case PdfWorkerCommand.ExtractPageText:
                    {
                        var session = GetSession(req.DocumentId);
                        if (session is null) return Fail("InvalidOperationException", "No document open.");
                        var text = await session.ExtractPageTextAsync(req.PageIndex).ConfigureAwait(false);
                        return new WorkerResponse { Ok = true, PageTextResult = text };
                    }

                    case PdfWorkerCommand.Search:
                    {
                        var session = GetSession(req.DocumentId);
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
            catch (InvalidDataException ex)
            {
                return Fail("InvalidDataException", ex.Message);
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

    private static WorkerResponse Fail(string errorType, string message) => new()
    {
        Ok = false,
        ErrorType = errorType,
        ErrorMessage = message
    };
}
