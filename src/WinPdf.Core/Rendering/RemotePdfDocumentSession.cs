using System.Buffers;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using WinPdf.Core.Models;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Out-of-process PDF document session backed by a dedicated <c>WinPdf.Worker.exe</c> process.
/// Communicates via a current-user-only named pipe and transfers rendered bitmaps through shared memory.
/// </summary>
public sealed class RemotePdfDocumentSession : IPdfDocumentSession
{
    private readonly Process _process;
    private readonly NamedPipeServerStream _pipe;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    private MemoryMappedFile? _cachedShm;
    private MemoryMappedViewAccessor? _cachedView;
    private string? _cachedShmName;
    private int _crashFired;
    private bool _disposed;

    private RemotePdfDocumentSession(
        Process process,
        NamedPipeServerStream pipe,
        WorkerOpenResult openResult)
    {
        _process = process;
        _pipe = pipe;
        Info = openResult.Info;
        Pages = openResult.Pages;
        IsPasswordProtected = openResult.IsPasswordProtected;
        HoldsFileHandle = openResult.HoldsFileHandle;

        _process.EnableRaisingEvents = true;
        _process.Exited += OnProcessExited;
    }

    public PdfDocumentInfo Info { get; }
    public IReadOnlyList<PdfPageInfo> Pages { get; }
    public int PageCount => Pages.Count;
    public bool IsPasswordProtected { get; }
    public bool HoldsFileHandle { get; }
    public bool IsIsolated => true;
    public int? WorkerProcessId => _process.Id;

    public event Action<string>? Crashed;

    public static string? ResolveWorkerExecutablePath()
    {
        var candidate = Path.Combine(AppContext.BaseDirectory, "WinPdf.Worker.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    public static async Task<RemotePdfDocumentSession> OpenAsync(
        string filePath,
        string? password = null,
        string? workerExePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException("PDF file not found.", filePath);

        var exe = workerExePath ?? ResolveWorkerExecutablePath()
            ?? throw new FileNotFoundException("WinPdf.Worker.exe was not found.");

        var pipeName = $"WinPdfWorker_{Environment.ProcessId}_{Guid.NewGuid():N}";
        var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                Arguments = $"--pipe \"{pipeName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start WinPdf.Worker.exe.");
            Win32JobObject.AssignWorker(proc);

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));
            await pipe.WaitForConnectionAsync(connectCts.Token).ConfigureAwait(false);

            var openReq = new WorkerRequest
            {
                Command = PdfWorkerCommand.Open,
                FilePath = filePath,
                Password = password
            };
            await PdfWorkerProtocol.WriteMessageAsync(pipe, openReq, PdfWorkerJsonContext.Default.WorkerRequest, ct).ConfigureAwait(false);
            var resp = await PdfWorkerProtocol.ReadMessageAsync(pipe, PdfWorkerJsonContext.Default.WorkerResponse, ct).ConfigureAwait(false)
                ?? throw new EndOfStreamException("Worker closed pipe during Open.");

            if (!resp.Ok || resp.OpenResult is null)
            {
                if (resp.ErrorType == "PdfPasswordRequiredException")
                    throw new PdfPasswordRequiredException(filePath);
                if (resp.ErrorType == "FileNotFoundException")
                    throw new FileNotFoundException(resp.ErrorMessage ?? "PDF file not found.", filePath);
                throw new InvalidOperationException(resp.ErrorMessage ?? "Worker failed to open PDF.");
            }

            return new RemotePdfDocumentSession(proc, pipe, resp.OpenResult);
        }
        catch
        {
            pipe.Dispose();
            if (proc is not null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
            }
            throw;
        }
    }

    public void SetBackgroundPriority(bool background)
    {
        if (_disposed) return;
        try
        {
            Win32JobObject.SetWorkerBackgroundPriority(_process.Id, background);
        }
        catch
        {
        }
    }

    public void TrimWorkingSet()
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (!_ioLock.Wait(0)) return;
                try
                {
                    if (_disposed || !_pipe.IsConnected) return;
                    _cachedView?.Dispose();
                    _cachedShm?.Dispose();
                    _cachedView = null;
                    _cachedShm = null;
                    _cachedShmName = null;
                    await PdfWorkerProtocol.WriteMessageAsync(_pipe, new WorkerRequest { Command = PdfWorkerCommand.TrimMemory }, PdfWorkerJsonContext.Default.WorkerRequest).ConfigureAwait(false);
                    _ = await PdfWorkerProtocol.ReadMessageAsync(_pipe, PdfWorkerJsonContext.Default.WorkerResponse).ConfigureAwait(false);
                }
                finally
                {
                    _ioLock.Release();
                }
            }
            catch
            {
            }
        });
    }

    public async Task<RenderedPageBitmap> RenderPageAsync(
        int pageIndex,
        int targetWidthPx,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool cropMargins = false,
        bool hideAnnotations = false,
        bool computeLuminanceGrid = true,
        int maxWidthPx = 3200,
        double maxMegapixels = 12.0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var req = new WorkerRequest
        {
            Command = PdfWorkerCommand.Render,
            PageIndex = pageIndex,
            TargetWidthPx = targetWidthPx,
            Theme = theme,
            RotationSteps = rotationSteps,
            CustomPalette = customPalette,
            CropMargins = cropMargins,
            HideAnnotations = hideAnnotations,
            ComputeLuminanceGrid = computeLuminanceGrid,
            MaxWidthPx = maxWidthPx,
            MaxMegapixels = maxMegapixels
        };

        // Hold _ioLock across the pipe round-trip AND the shared-memory copy so no concurrent
        // Render request can overwrite or recreate the worker's shared memory section before we read it.
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        byte[]? buffer = null;
        var isPooled = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var resp = await SendLockedAsync(req).ConfigureAwait(false);
            var rr = resp.RenderResult ?? throw new InvalidOperationException("Worker returned empty render result.");

            buffer = BitmapBufferPool.Rent(rr.ByteLength, out isPooled);
            EnsureSharedMemoryView(rr.SharedMemoryName);
            CopyFromSharedMemory(buffer, rr.ByteLength);

            PageLuminanceGrid? grid = null;
            if (rr.LuminanceCells is { Length: PageLuminanceGrid.GridSize * PageLuminanceGrid.GridSize })
                grid = new PageLuminanceGrid(rr.LuminanceCells);

            var result = new RenderedPageBitmap(
                pageIndex,
                rr.PixelWidth,
                rr.PixelHeight,
                rr.Theme,
                rr.CustomPalette,
                rr.RotationSteps,
                rr.CropMargins,
                buffer,
                rr.ByteLength,
                rr.HideAnnotations,
                grid,
                isPooled);
            buffer = null; // Ownership transferred to RenderedPageBitmap
            return result;
        }
        finally
        {
            if (buffer is not null)
                BitmapBufferPool.Return(buffer, isPooled);
            _ioLock.Release();
        }
    }

    public RenderedPageBitmap RenderPage(
        int pageIndex,
        int targetWidthPx,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool cropMargins = false,
        bool hideAnnotations = false,
        bool computeLuminanceGrid = true,
        int maxWidthPx = 3200,
        double maxMegapixels = 12.0)
    {
        return RenderPageAsync(pageIndex, targetWidthPx, theme, rotationSteps, ct, customPalette, cropMargins, hideAnnotations, computeLuminanceGrid, maxWidthPx, maxMegapixels)
            .GetAwaiter().GetResult();
    }

    public async Task<RenderedPageBitmap> RenderPageRegionAsync(
        int pageIndex,
        int fullPageWidthPx,
        PdfNormalizedRect region,
        ReadingTheme theme = ReadingTheme.Light,
        int rotationSteps = 0,
        CancellationToken ct = default,
        ReadingColorPalette? customPalette = null,
        bool hideAnnotations = false,
        int maxRegionWidthPx = 2560,
        double maxRegionMegapixels = 6.0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var req = new WorkerRequest
        {
            Command = PdfWorkerCommand.RenderRegion,
            PageIndex = pageIndex,
            TargetWidthPx = fullPageWidthPx,
            Theme = theme,
            RotationSteps = rotationSteps,
            CustomPalette = customPalette,
            HideAnnotations = hideAnnotations,
            ComputeLuminanceGrid = false,
            MaxWidthPx = maxRegionWidthPx,
            MaxMegapixels = maxRegionMegapixels,
            ClipX = region.X,
            ClipY = region.Y,
            ClipW = region.Width,
            ClipH = region.Height
        };

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        byte[]? buffer = null;
        var isPooled = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var resp = await SendLockedAsync(req).ConfigureAwait(false);
            var rr = resp.RenderResult ?? throw new InvalidOperationException("Worker returned empty render region result.");

            buffer = BitmapBufferPool.Rent(rr.ByteLength, out isPooled);
            EnsureSharedMemoryView(rr.SharedMemoryName);
            CopyFromSharedMemory(buffer, rr.ByteLength);

            var result = new RenderedPageBitmap(
                pageIndex,
                rr.PixelWidth,
                rr.PixelHeight,
                rr.Theme,
                rr.CustomPalette,
                rr.RotationSteps,
                cropMargins: false,
                buffer,
                rr.ByteLength,
                rr.HideAnnotations,
                luminanceGrid: null,
                isPooled: isPooled);
            buffer = null;
            return result;
        }
        finally
        {
            if (buffer is not null)
                BitmapBufferPool.Return(buffer, isPooled);
            _ioLock.Release();
        }
    }

    public PdfTextSelectionResult GetTextSelection(int pageIndex, double normX1, double normY1, double normX2, double normY2)
    {
        if (_disposed || (uint)pageIndex >= (uint)Pages.Count)
            return new PdfTextSelectionResult([], string.Empty);

        try
        {
            var resp = SendSync(new WorkerRequest
            {
                Command = PdfWorkerCommand.TextSelection,
                PageIndex = pageIndex,
                NormX1 = normX1,
                NormY1 = normY1,
                NormX2 = normX2,
                NormY2 = normY2
            });
            return resp.TextSelectionResult ?? new PdfTextSelectionResult([], string.Empty);
        }
        catch
        {
            return new PdfTextSelectionResult([], string.Empty);
        }
    }

    public (PdfNormalizedRect Bounds, string Text, double EstimatedFontSize)? GetTextLineAtPoint(int pageIndex, double normX, double normY)
    {
        if (_disposed || (uint)pageIndex >= (uint)Pages.Count)
            return null;

        try
        {
            var resp = SendSync(new WorkerRequest
            {
                Command = PdfWorkerCommand.TextLineAtPoint,
                PageIndex = pageIndex,
                NormX1 = normX,
                NormY1 = normY
            });
            var r = resp.TextLineResult;
            return r is null ? null : (r.Bounds, r.Text, r.EstimatedFontSize);
        }
        catch
        {
            return null;
        }
    }

    public PdfLinkHit? GetLinkAtPoint(int pageIndex, double normX, double normY)
    {
        if (_disposed || (uint)pageIndex >= (uint)Pages.Count)
            return null;

        try
        {
            var resp = SendSync(new WorkerRequest
            {
                Command = PdfWorkerCommand.LinkAtPoint,
                PageIndex = pageIndex,
                NormX1 = normX,
                NormY1 = normY
            });
            return resp.LinkHitResult;
        }
        catch
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<PdfBookmarkNode>> GetBookmarksAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var resp = await SendAsync(new WorkerRequest { Command = PdfWorkerCommand.Bookmarks }, ct).ConfigureAwait(false);
        return resp.BookmarksResult ?? [];
    }

    public async Task<IReadOnlyList<PdfAnnotationSummary>> GetAnnotationsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var resp = await SendAsync(new WorkerRequest { Command = PdfWorkerCommand.Annotations }, ct).ConfigureAwait(false);
        return resp.AnnotationsResult ?? [];
    }

    public async Task<string> ExtractPageTextAsync(int pageIndex, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var resp = await SendAsync(new WorkerRequest { Command = PdfWorkerCommand.ExtractPageText, PageIndex = pageIndex }, ct).ConfigureAwait(false);
        return resp.PageTextResult ?? string.Empty;
    }

    public async Task<IReadOnlyList<SearchMatch>> SearchAsync(string query, bool matchCase = false, bool matchWholeWord = false, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var resp = await SendAsync(new WorkerRequest
        {
            Command = PdfWorkerCommand.Search,
            Query = query,
            MatchCase = matchCase,
            MatchWholeWord = matchWholeWord
        }, ct).ConfigureAwait(false);
        return resp.SearchResult ?? [];
    }

    private async Task<WorkerResponse> SendAsync(WorkerRequest request, CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            return await SendLockedAsync(request).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// Writes a request and reads its complete response without passing a cancellation token to the pipe I/O.
    /// Aborting mid-frame would leave an unread response in the pipe and desynchronize all subsequent requests.
    /// </summary>
    private async Task<WorkerResponse> SendLockedAsync(WorkerRequest request)
    {
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_pipe.IsConnected)
            {
                RaiseCrashed("PDF worker disconnected.");
                throw new IOException("PDF worker disconnected.");
            }

            await PdfWorkerProtocol.WriteMessageAsync(_pipe, request, PdfWorkerJsonContext.Default.WorkerRequest, CancellationToken.None).ConfigureAwait(false);
            var resp = await PdfWorkerProtocol.ReadMessageAsync(_pipe, PdfWorkerJsonContext.Default.WorkerResponse, CancellationToken.None).ConfigureAwait(false);
            if (resp is null)
            {
                RaiseCrashed("PDF worker closed unexpectedly.");
                throw new EndOfStreamException("PDF worker closed unexpectedly.");
            }

            if (!resp.Ok)
                throw new InvalidOperationException(resp.ErrorMessage ?? "PDF worker error.");

            return resp;
        }
        catch (IOException ex)
        {
            RaiseCrashed(ex.Message);
            throw;
        }
    }

    private WorkerResponse SendSync(WorkerRequest request) =>
        SendAsync(request, CancellationToken.None).GetAwaiter().GetResult();

    private unsafe void CopyFromSharedMemory(byte[] destination, int byteLength)
    {
        var view = _cachedView!;
        byte* basePtr = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
        try
        {
            fixed (byte* dstPtr = destination)
            {
                Buffer.MemoryCopy(basePtr + view.PointerOffset, dstPtr, destination.Length, byteLength);
            }
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private void EnsureSharedMemoryView(string shmName)
    {
        if (_cachedShmName == shmName && _cachedView is not null)
            return;

        _cachedView?.Dispose();
        _cachedShm?.Dispose();
        _cachedShm = MemoryMappedFile.OpenExisting(shmName, MemoryMappedFileRights.Read);
        _cachedView = _cachedShm.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        _cachedShmName = shmName;
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (!_disposed)
            RaiseCrashed($"PDF worker exited unexpectedly (code {TryGetExitCode()}).");
    }

    private int TryGetExitCode()
    {
        try { return _process.ExitCode; } catch { return -1; }
    }

    private void RaiseCrashed(string reason)
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _crashFired, 1) == 0)
            Crashed?.Invoke(reason);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _process.Exited -= OnProcessExited;

        try
        {
            if (_pipe.IsConnected && _ioLock.Wait(250))
            {
                try
                {
                    PdfWorkerProtocol.WriteMessage(_pipe, new WorkerRequest { Command = PdfWorkerCommand.Close }, PdfWorkerJsonContext.Default.WorkerRequest);
                }
                catch
                {
                }
                finally
                {
                    _ioLock.Release();
                }
            }
        }
        catch
        {
        }

        _cachedView?.Dispose();
        _cachedShm?.Dispose();
        _pipe.Dispose();

        try
        {
            if (!_process.HasExited && !_process.WaitForExit(500))
                _process.Kill(entireProcessTree: true);
        }
        catch
        {
        }

        _process.Dispose();
        _ioLock.Dispose();
    }
}
