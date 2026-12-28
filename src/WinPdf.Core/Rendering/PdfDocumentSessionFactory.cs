using WinPdf.Core.Services;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Opens PDF sessions either inside a dedicated <c>WinPdf.Worker.exe</c> process (when
/// <see cref="AppSettings.IsolateTabs"/> is enabled and the worker binary is present)
/// or in-process via <see cref="PdfiumDocumentSession"/>.
/// </summary>
public static class PdfDocumentSessionFactory
{
    public static Task<IPdfDocumentSession> OpenAsync(
        string filePath,
        string? password = null,
        CancellationToken ct = default)
    {
        return OpenAsync(filePath, password, useIsolation: AppSettingsStore.Current.IsolateTabs, ct);
    }

    public static async Task<IPdfDocumentSession> OpenAsync(
        string filePath,
        string? password,
        bool useIsolation,
        CancellationToken ct = default)
    {
        if (useIsolation)
        {
            var workerExe = RemotePdfDocumentSession.ResolveWorkerExecutablePath();
            if (workerExe is not null)
                return await RemotePdfDocumentSession.OpenAsync(filePath, password, workerExe, ct).ConfigureAwait(false);
        }

        return await PdfiumDocumentSession.OpenAsync(filePath, password, ct).ConfigureAwait(false);
    }
}
