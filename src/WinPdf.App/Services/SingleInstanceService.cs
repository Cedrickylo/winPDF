using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinPdf.Core.Services;

namespace WinPdf.App.Services;

internal sealed class ExternalOpenRequest
{
    public ExternalPdfOpenBehavior Behavior { get; set; }
    public string[] FilePaths { get; set; } = [];
}

internal sealed class ExternalOpenResponse
{
    public bool Accepted { get; set; }
}

[JsonSerializable(typeof(ExternalOpenRequest))]
[JsonSerializable(typeof(ExternalOpenResponse))]
internal partial class SingleInstanceJsonContext : JsonSerializerContext;

internal static partial class SingleInstanceService
{
    private const int ASFW_ANY = -1;
    private const int ConnectTimeoutMs = 300;
    private const int ResponseTimeoutMs = 5000;

    private static readonly string UserKey = GetCurrentUserKey();
    private static readonly string PipeName = $"WinPdf.SingleInstance.{UserKey}";
    private static readonly string MutexName = $@"Local\WinPdf.SingleInstance.Owner.{UserKey}";

    private static Mutex? _ownerMutex;
    private static CancellationTokenSource? _serverCts;
    private static int _started;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(IntPtr pipe, out uint serverProcessId);

    private static string GetCurrentUserKey()
    {
        try
        {
            var sid = WindowsIdentity.GetCurrent().User?.Value;
            if (!string.IsNullOrWhiteSpace(sid))
                return sid;
        }
        catch
        {
        }

        var raw = Environment.UserName;
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        return sb.Length > 0 ? sb.ToString() : "default";
    }

    public static bool TryForwardToRunningInstance(
        IReadOnlyList<string> filePaths,
        ExternalPdfOpenBehavior behavior)
    {
        if (behavior == ExternalPdfOpenBehavior.AlwaysNewWindow || filePaths.Count == 0)
            return false;

        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                PipeName,
                PipeDirection.InOut,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);

            client.Connect(ConnectTimeoutMs);

            try
            {
                if (GetNamedPipeServerProcessId(client.SafePipeHandle.DangerousGetHandle(), out var pid) && pid > 0)
                    AllowSetForegroundWindow((int)pid);
                else
                    AllowSetForegroundWindow(ASFW_ANY);
            }
            catch
            {
                AllowSetForegroundWindow(ASFW_ANY);
            }

            var request = new ExternalOpenRequest
            {
                Behavior = behavior,
                FilePaths = filePaths.ToArray()
            };

            var payload = JsonSerializer.Serialize(request, SingleInstanceJsonContext.Default.ExternalOpenRequest);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true)
            {
                AutoFlush = true
            };
            writer.WriteLine(payload);

            using var readCts = new CancellationTokenSource(ResponseTimeoutMs);
            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 256, leaveOpen: true);
            var responseLine = reader.ReadLineAsync(readCts.Token).AsTask().GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(responseLine))
                return false;

            var response = JsonSerializer.Deserialize(responseLine, SingleInstanceJsonContext.Default.ExternalOpenResponse);
            return response?.Accepted == true;
        }
        catch
        {
            return false;
        }
    }

    public static void StartServer(Func<ExternalOpenRequest, Task<bool>> onRequest)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;

        if (!TryAcquireOwnerMutex())
        {
            Interlocked.Exchange(ref _started, 0);
            return;
        }

        var cts = new CancellationTokenSource();
        _serverCts = cts;
        _ = Task.Run(() => RunServerLoopAsync(onRequest, cts.Token));
    }

    public static void StopServer()
    {
        var cts = Interlocked.Exchange(ref _serverCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        var mutex = Interlocked.Exchange(ref _ownerMutex, null);
        if (mutex is not null)
        {
            try { mutex.ReleaseMutex(); } catch { }
            try { mutex.Dispose(); } catch { }
        }

        Interlocked.Exchange(ref _started, 0);
    }

    private static bool TryAcquireOwnerMutex()
    {
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(false, MutexName);
            bool acquired;
            try
            {
                acquired = mutex.WaitOne(0, false);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                return false;
            }

            _ownerMutex = mutex;
            return true;
        }
        catch
        {
            try { mutex?.Dispose(); } catch { }
            return false;
        }
    }

    private static async Task RunServerLoopAsync(
        Func<ExternalOpenRequest, Task<bool>> onRequest,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                await HandleClientAsync(server, onRequest, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested)
                    break;
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch { break; }
            }
            finally
            {
                try { server?.Dispose(); } catch { }
            }
        }
    }

    private static async Task HandleClientAsync(
        NamedPipeServerStream server,
        Func<ExternalOpenRequest, Task<bool>> onRequest,
        CancellationToken ct)
    {
        using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ResponseTimeoutMs);

        var line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
        var accepted = false;
        if (!string.IsNullOrWhiteSpace(line))
        {
            ExternalOpenRequest? request = null;
            try
            {
                request = JsonSerializer.Deserialize(line, SingleInstanceJsonContext.Default.ExternalOpenRequest);
            }
            catch
            {
            }

            if (request is not null && request.FilePaths.Length > 0)
            {
                accepted = await onRequest(request).ConfigureAwait(false);
            }
        }

        if (server.IsConnected)
        {
            var responseJson = JsonSerializer.Serialize(
                new ExternalOpenResponse { Accepted = accepted },
                SingleInstanceJsonContext.Default.ExternalOpenResponse);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), bufferSize: 256, leaveOpen: true)
            {
                AutoFlush = true
            };
            await writer.WriteLineAsync(responseJson.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
        }
    }
}
