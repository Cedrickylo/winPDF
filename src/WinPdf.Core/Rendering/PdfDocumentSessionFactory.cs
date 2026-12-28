using WinPdf.Core.Services;

namespace WinPdf.Core.Rendering;

/// <summary>
/// Opens PDF sessions either inside <c>WinPdf.Worker.exe</c> (via <see cref="SharedPdfWorkerHost"/>
/// by default, or a dedicated process when <c>isolateDedicated</c> is true) or in-process via
/// <see cref="PdfiumDocumentSession"/>.
/// </summary>
public static class PdfDocumentSessionFactory
{
    public static Task<IPdfDocumentSession> OpenAsync(
        string filePath,
        string? password = null,
        CancellationToken ct = default)
    {
        return OpenAsync(filePath, password, useIsolation: AppSettingsStore.Current.IsolateTabs, isolateDedicated: false, ct);
    }

    public static Task<IPdfDocumentSession> OpenAsync(
        string filePath,
        string? password,
        bool useIsolation,
        CancellationToken ct = default)
    {
        return OpenAsync(filePath, password, useIsolation, isolateDedicated: false, ct);
    }

    public static async Task<IPdfDocumentSession> OpenAsync(
        string filePath,
        string? password,
        bool useIsolation,
        bool isolateDedicated,
        CancellationToken ct = default)
    {
        if (useIsolation)
        {
            var workerExe = RemotePdfDocumentSession.ResolveWorkerExecutablePath();
            if (workerExe is not null)
            {
                return isolateDedicated
                    ? await RemotePdfDocumentSession.OpenAsync(filePath, password, workerExe, ct).ConfigureAwait(false)
                    : await SharedPdfWorkerHost.Default.OpenAsync(filePath, password, workerExe, ct).ConfigureAwait(false);
            }
        }

        return await PdfiumDocumentSession.OpenAsync(filePath, password, ct).ConfigureAwait(false);
    }
}
