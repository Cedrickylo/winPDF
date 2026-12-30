using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using WinPdf.Core.Models;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Lazily hosts a single shared <c>WinPdf.Worker.exe</c> process that multiplexes multiple open PDF
/// documents over one named pipe and shared-memory section. Serializes all pipe + shm access with
/// a single <see cref="SemaphoreSlim"/> so concurrent tabs never race, and resets automatically if
/// the worker exits unexpectedly.
/// </summary>
public sealed class SharedPdfWorkerHost : IDisposable
{
    public static SharedPdfWorkerHost Default { get; } = new();

    private readonly SemaphoreSlim _startLock = new(1, 1);
    private WorkerChannel? _channel;
    private volatile bool _backgroundPriority;
    private bool _disposed;

    public int? WorkerProcessId => _channel is { IsAlive: true } ch ? ch.WorkerProcessId : null;

    public void SetBackgroundPriority(bool background)
    {
        _backgroundPriority = background;
        var ch = _channel;
        if (ch is { IsAlive: true })
            ch.SetBackgroundPriority(background);
    }

    public void TrimWorkingSet()
    {
        var ch = _channel;
        if (ch is { IsAlive: true })
            ch.TrimWorkingSet();
    }

    public async Task<RemotePdfDocumentSession> OpenAsync(
        string filePath,
        string? password = null,
        string? workerExePath = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException("PDF file not found.", filePath);

        var channel = await GetOrStartChannelAsync(workerExePath, ct).ConfigureAwait(false);
        var openResult = await channel.OpenDocumentAsync(filePath, password, ct).ConfigureAwait(false);
        var session = new RemotePdfDocumentSession(channel, openResult, ownsChannel: false);
        channel.RegisterLease(session);
        return session;
    }

    public void Shutdown()
    {
        var channel = Interlocked.Exchange(ref _channel, null);
        channel?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Shutdown();
        _startLock.Dispose();
    }

    private async Task<WorkerChannel> GetOrStartChannelAsync(string? workerExePath, CancellationToken ct)
    {
        await _startLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_channel is { IsAlive: true })
                return _channel;

            var stale = _channel;
            _channel = null;
            stale?.Dispose();

            var created = await WorkerChannel.StartAsync(workerExePath, OnChannelReset, ct).ConfigureAwait(false);
            if (_backgroundPriority)
                created.SetBackgroundPriority(true);
            _channel = created;
            return created;
        }
        finally
        {
            _startLock.Release();
        }
    }

    private void OnChannelReset(WorkerChannel deadChannel)
    {
        Interlocked.CompareExchange(ref _channel, null, deadChannel);
    }

    internal sealed class WorkerChannel : IDisposable
    {
        private readonly Process _process;
        private readonly NamedPipeServerStream _pipe;
        private readonly SemaphoreSlim _ioLock = new(1, 1);
        private readonly object _leaseLock = new();
        private readonly HashSet<RemotePdfDocumentSession> _leases = [];
        private readonly Action<WorkerChannel>? _onReset;

        private MemoryMappedFile? _cachedShm;
        private MemoryMappedViewAccessor? _cachedView;
        private string? _cachedShmName;
        private int _crashFired;
        private bool _disposed;

        private WorkerChannel(Process process, NamedPipeServerStream pipe, Action<WorkerChannel>? onReset)
        {
            _process = process;
            _pipe = pipe;
            _onReset = onReset;
            _process.EnableRaisingEvents = true;
            _process.Exited += OnProcessExited;
        }

        public int WorkerProcessId => _process.Id;
        public bool IsAlive => !_disposed && Volatile.Read(ref _crashFired) == 0 && _pipe.IsConnected && !SafeHasExited();

        public static async Task<WorkerChannel> StartAsync(
            string? workerExePath,
            Action<WorkerChannel>? onReset,
            CancellationToken ct)
        {
            var exe = workerExePath ?? RemotePdfDocumentSession.ResolveWorkerExecutablePath()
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

                return new WorkerChannel(proc, pipe, onReset);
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

        public void RegisterLease(RemotePdfDocumentSession lease)
        {
            var alreadyCrashed = false;
            lock (_leaseLock)
            {
                if (Volatile.Read(ref _crashFired) != 0)
                    alreadyCrashed = true;
                else if (!_disposed)
                    _leases.Add(lease);
            }

            if (alreadyCrashed)
                lease.NotifyHostCrashed("PDF worker exited unexpectedly.");
        }

        public void CloseDocument(RemotePdfDocumentSession lease, int documentId)
        {
            lock (_leaseLock)
            {
                _leases.Remove(lease);
            }

            if (_disposed || Volatile.Read(ref _crashFired) != 0)
                return;

            try
            {
                if (_ioLock.Wait(0))
                {
                    try
                    {
                        if (_disposed || Volatile.Read(ref _crashFired) != 0 || !_pipe.IsConnected)
                            return;
                        PdfWorkerProtocol.WriteMessage(_pipe, new WorkerRequest
                        {
                            Command = PdfWorkerCommand.CloseDocument,
                            DocumentId = documentId
                        }, PdfWorkerJsonContext.Default.WorkerRequest);
                        _ = PdfWorkerProtocol.ReadMessage(_pipe, PdfWorkerJsonContext.Default.WorkerResponse);
                    }
                    finally
                    {
                        _ioLock.Release();
                    }
                    return;
                }
            }
            catch
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await _ioLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (_disposed || Volatile.Read(ref _crashFired) != 0 || !_pipe.IsConnected)
                            return;
                        await PdfWorkerProtocol.WriteMessageAsync(_pipe, new WorkerRequest
                        {
                            Command = PdfWorkerCommand.CloseDocument,
                            DocumentId = documentId
                        }, PdfWorkerJsonContext.Default.WorkerRequest).ConfigureAwait(false);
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

        public async Task<WorkerOpenResult> OpenDocumentAsync(string filePath, string? password, CancellationToken ct)
        {
            var req = new WorkerRequest
            {
                Command = PdfWorkerCommand.Open,
                FilePath = filePath,
                Password = password
            };

            await _ioLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var resp = await SendRawLockedAsync(req).ConfigureAwait(false);
                if (!resp.Ok || resp.OpenResult is null)
                {
                    if (resp.ErrorType == "PdfPasswordRequiredException")
                        throw new PdfPasswordRequiredException(filePath);
                    if (resp.ErrorType == "FileNotFoundException")
                        throw new FileNotFoundException(resp.ErrorMessage ?? "PDF file not found.", filePath);
                    if (resp.ErrorType == "InvalidDataException")
                        throw new InvalidDataException(resp.ErrorMessage ?? "Invalid or corrupted PDF file.");
                    throw new InvalidOperationException(resp.ErrorMessage ?? "Worker failed to open PDF.");
                }

                return resp.OpenResult;
            }
            finally
            {
                _ioLock.Release();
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

        public async Task<WorkerResponse> SendAsync(WorkerRequest request, CancellationToken ct)
        {
            await _ioLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                return await SendCheckedLockedAsync(request).ConfigureAwait(false);
            }
            finally
            {
                _ioLock.Release();
            }
        }

        public WorkerResponse SendSync(WorkerRequest request) =>
            SendAsync(request, CancellationToken.None).GetAwaiter().GetResult();

        public async Task<(WorkerRenderResult Result, byte[] Buffer, bool IsPooled)> SendRenderAndCopyAsync(
            WorkerRequest request,
            CancellationToken ct)
        {
            // Hold _ioLock across the pipe round-trip AND the shared-memory copy so no concurrent
            // Render request can overwrite or recreate the worker's shared memory section before we read it.
            await _ioLock.WaitAsync(ct).ConfigureAwait(false);
            byte[]? buffer = null;
            var isPooled = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                var resp = await SendCheckedLockedAsync(request).ConfigureAwait(false);
                var rr = resp.RenderResult ?? throw new InvalidOperationException("Worker returned empty render result.");

                buffer = BitmapBufferPool.Rent(rr.ByteLength, out isPooled);
                EnsureSharedMemoryView(rr.SharedMemoryName);
                CopyFromSharedMemory(buffer, rr.ByteLength);

                var transferred = buffer;
                buffer = null; // Ownership transferred to caller
                return (rr, transferred, isPooled);
            }
            finally
            {
                if (buffer is not null)
                    BitmapBufferPool.Return(buffer, isPooled);
                _ioLock.Release();
            }
        }

        private async Task<WorkerResponse> SendCheckedLockedAsync(WorkerRequest request)
        {
            var resp = await SendRawLockedAsync(request).ConfigureAwait(false);
            if (!resp.Ok)
                throw new InvalidOperationException(resp.ErrorMessage ?? "PDF worker error.");
            return resp;
        }

        /// <summary>
        /// Writes a request and reads its complete response without passing a cancellation token to the pipe I/O.
        /// Aborting mid-frame would leave an unread response in the pipe and desynchronize all subsequent requests.
        /// </summary>
        private async Task<WorkerResponse> SendRawLockedAsync(WorkerRequest request)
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

                return resp;
            }
            catch (IOException ex)
            {
                RaiseCrashed(ex.Message);
                throw;
            }
        }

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

        private bool SafeHasExited()
        {
            try { return _process.HasExited; } catch { return true; }
        }

        private void RaiseCrashed(string reason)
        {
            if (_disposed) return;
            if (Interlocked.Exchange(ref _crashFired, 1) != 0)
                return;

            _onReset?.Invoke(this);

            List<RemotePdfDocumentSession> activeLeases;
            lock (_leaseLock)
            {
                activeLeases = [.. _leases];
                _leases.Clear();
            }

            foreach (var lease in activeLeases)
            {
                lease.NotifyHostCrashed(reason);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _process.Exited -= OnProcessExited;
            _onReset?.Invoke(this);

            lock (_leaseLock)
            {
                _leases.Clear();
            }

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
}
