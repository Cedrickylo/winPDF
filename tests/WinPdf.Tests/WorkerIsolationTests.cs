using System.Diagnostics;
using PdfSharp.Pdf;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using Xunit;

namespace WinPdf.Tests;

public sealed class WorkerIsolationTests
{
    private static string? FindWorkerExe()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "WinPdf.Worker.exe"),
            Path.Combine(repoRoot, "publish", "win-x64", "WinPdf.Worker.exe"),
            Path.Combine(repoRoot, "src", "WinPdf.Worker", "bin", "x64", "Release", "net11.0-windows10.0.26100.0", "win-x64", "WinPdf.Worker.exe"),
            Path.Combine(repoRoot, "src", "WinPdf.Worker", "bin", "x64", "Debug", "net11.0-windows10.0.26100.0", "WinPdf.Worker.exe"),
            Path.Combine(repoRoot, "src", "WinPdf.Worker", "bin", "x64", "Release", "net11.0-windows10.0.26100.0", "WinPdf.Worker.exe")
        ];
        return candidates
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    [Fact]
    public async Task RemoteSession_OpensRendersAndDetectsWorkerCrash()
    {
        var workerExe = FindWorkerExe();
        Assert.NotNull(workerExe);

        var pdfPath = Path.Combine(Path.GetTempPath(), $"winpdf_worker_test_{Guid.NewGuid():N}.pdf");
        try
        {
            using (var doc = new PdfDocument())
            {
                doc.AddPage();
                doc.AddPage();
                doc.AddPage();
                doc.Save(pdfPath);
            }

            using var session = await RemotePdfDocumentSession.OpenAsync(pdfPath, password: null, workerExePath: workerExe);
            Assert.True(session.IsIsolated);
            Assert.NotNull(session.WorkerProcessId);
            Assert.Equal(3, session.PageCount);

            // Render multiple pages concurrently at different sizes (forces shared-memory resize) to verify no race condition.
            var renders = await Task.WhenAll(
                session.RenderPageAsync(0, 400, ReadingTheme.Light),
                session.RenderPageAsync(1, 1400, ReadingTheme.Light),
                session.RenderPageAsync(2, 600, ReadingTheme.Light));

            foreach (var bmp in renders)
            {
                using (bmp)
                {
                    Assert.True(bmp.PixelWidth >= 300);
                    Assert.True(bmp.PixelHeight >= 300);
                    Assert.Equal(bmp.PixelWidth * bmp.PixelHeight * 4, bmp.ByteLength);
                    Assert.NotNull(bmp.LuminanceGrid);
                    // Blank light-theme PDF page must be opaque white (BGRA = 255,255,255,255), not zeroed/blank.
                    Assert.Equal((byte)255, bmp.Pixels[3]);
                }
            }

            // Simulate ViewportPageCache canceling an in-flight render and issuing a replacement immediately.
            using var cache = new ViewportPageCache(session);
            var t1 = cache.GetOrRenderAsync(0, 500, ReadingTheme.Light);
            var t2 = cache.GetOrRenderAsync(0, 900, ReadingTheme.Light);
            await Task.WhenAll(t1, t2);
            using var afterCancel = await session.RenderPageAsync(1, 500, ReadingTheme.Light);
            Assert.Equal((byte)255, afterCancel.Pixels[3]);

            // Verify clipped region rendering keeps bitmap bounded to the sub-rectangle at high zoom (4000px virtual width).
            using var region = await session.RenderPageRegionAsync(
                0,
                fullPageWidthPx: 4000,
                region: new PdfNormalizedRect(0.25, 0.25, 0.25, 0.25),
                theme: ReadingTheme.Light);
            Assert.InRange(region.PixelWidth, 990, 1010);
            Assert.True(region.PixelHeight < 2000);
            Assert.Equal((byte)255, region.Pixels[3]);

            session.SetBackgroundPriority(true);
            session.SetBackgroundPriority(false);

            var crashedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Crashed += reason => crashedTcs.TrySetResult(reason);

            using var proc = Process.GetProcessById(session.WorkerProcessId!.Value);
            proc.Kill(entireProcessTree: true);

            var completed = await Task.WhenAny(crashedTcs.Task, Task.Delay(5000));
            Assert.Same(crashedTcs.Task, completed);
        }
        finally
        {
            if (File.Exists(pdfPath))
                File.Delete(pdfPath);
        }
    }

    [Fact]
    public async Task SharedHost_MultiplexesMultipleDocumentsAndRecoversFromCrash()
    {
        var workerExe = FindWorkerExe();
        Assert.NotNull(workerExe);

        var pdf1 = Path.Combine(Path.GetTempPath(), $"winpdf_shared_test_1_{Guid.NewGuid():N}.pdf");
        var pdf2 = Path.Combine(Path.GetTempPath(), $"winpdf_shared_test_2_{Guid.NewGuid():N}.pdf");
        try
        {
            using (var doc1 = new PdfDocument())
            {
                doc1.AddPage();
                doc1.AddPage();
                doc1.Save(pdf1);
            }
            using (var doc2 = new PdfDocument())
            {
                doc2.AddPage();
                doc2.AddPage();
                doc2.AddPage();
                doc2.Save(pdf2);
            }

            using var host = new SharedPdfWorkerHost();
            var sessions = await Task.WhenAll(
                host.OpenAsync(pdf1, password: null, workerExePath: workerExe),
                host.OpenAsync(pdf2, password: null, workerExePath: workerExe));

            var s1 = sessions[0];
            var s2 = sessions[1];
            try
            {
                Assert.True(s1.IsIsolated);
                Assert.True(s2.IsIsolated);
                Assert.NotNull(s1.WorkerProcessId);
                Assert.Equal(s1.WorkerProcessId, s2.WorkerProcessId);
                Assert.Equal(2, s1.PageCount);
                Assert.Equal(3, s2.PageCount);

                var initialPid = s1.WorkerProcessId!.Value;

                // Render both documents concurrently over the single shared pipe + shm.
                var renders = await Task.WhenAll(
                    s1.RenderPageAsync(0, 500, ReadingTheme.Light),
                    s2.RenderPageAsync(2, 900, ReadingTheme.Light),
                    s1.RenderPageAsync(1, 700, ReadingTheme.Dark));

                foreach (var bmp in renders)
                {
                    using (bmp)
                    {
                        Assert.True(bmp.PixelWidth >= 400);
                        Assert.True(bmp.PixelHeight >= 400);
                        Assert.Equal(bmp.PixelWidth * bmp.PixelHeight * 4, bmp.ByteLength);
                        Assert.Equal((byte)255, bmp.Pixels[3]);
                    }
                }

                // Closing one document must leave the shared worker and the other document usable.
                s1.Dispose();
                using (var stillAlive = await s2.RenderPageAsync(0, 600, ReadingTheme.Light))
                {
                    Assert.Equal((byte)255, stillAlive.Pixels[3]);
                }
                Assert.Equal(initialPid, s2.WorkerProcessId);

                // Killing the shared worker fires Crashed on active leases and resets the host.
                var crashedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                s2.Crashed += reason => crashedTcs.TrySetResult(reason);

                using (var proc = Process.GetProcessById(initialPid))
                {
                    proc.Kill(entireProcessTree: true);
                }

                var completed = await Task.WhenAny(crashedTcs.Task, Task.Delay(5000));
                Assert.Same(crashedTcs.Task, completed);

                // Subsequent Open spawns a fresh worker process.
                using var reopened = await host.OpenAsync(pdf2, password: null, workerExePath: workerExe);
                Assert.NotNull(reopened.WorkerProcessId);
                Assert.NotEqual(initialPid, reopened.WorkerProcessId);
                using var afterRestart = await reopened.RenderPageAsync(1, 500, ReadingTheme.Light);
                Assert.Equal((byte)255, afterRestart.Pixels[3]);
            }
            finally
            {
                s1.Dispose();
                s2.Dispose();
            }
        }
        finally
        {
            if (File.Exists(pdf1)) File.Delete(pdf1);
            if (File.Exists(pdf2)) File.Delete(pdf2);
        }
    }

    private static string? FindJobWorkerExe()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "WinPdf.JobWorker.exe"),
            Path.Combine(repoRoot, "publish", "win-x64", "WinPdf.JobWorker.exe"),
            Path.Combine(repoRoot, "src", "WinPdf.JobWorker", "bin", "x64", "Release", "net11.0-windows10.0.26100.0", "win-x64", "WinPdf.JobWorker.exe"),
            Path.Combine(repoRoot, "src", "WinPdf.JobWorker", "bin", "x64", "Debug", "net11.0-windows10.0.26100.0", "WinPdf.JobWorker.exe"),
            Path.Combine(repoRoot, "src", "WinPdf.JobWorker", "bin", "x64", "Release", "net11.0-windows10.0.26100.0", "WinPdf.JobWorker.exe")
        ];
        return candidates
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    [Fact]
    public async Task JobWorker_ExportsTextFileOutOfProcess()
    {
        var workerExe = FindJobWorkerExe();
        Assert.NotNull(workerExe);

        var pdfPath = Path.Combine(Path.GetTempPath(), $"winpdf_job_test_{Guid.NewGuid():N}.pdf");
        var txtPath = Path.Combine(Path.GetTempPath(), $"winpdf_job_out_{Guid.NewGuid():N}.txt");
        try
        {
            using (var doc = new PdfDocument())
            {
                doc.AddPage();
                doc.Save(pdfPath);
            }

            var result = await RemotePdfJobRunner.RunJobAsync(
                workerExe!,
                new WorkerJobRequest
                {
                    Command = PdfWorkerCommand.JobExportText,
                    SourcePath = pdfPath,
                    DestinationPath = txtPath,
                    TextFormat = (int)WinPdf.Core.Services.PdfTextExportFormat.PlainText,
                    UseOcrFallback = false
                });

            Assert.True(result.Ok);
            Assert.True(File.Exists(txtPath));
        }
        finally
        {
            if (File.Exists(pdfPath)) File.Delete(pdfPath);
            if (File.Exists(txtPath)) File.Delete(txtPath);
        }
    }
}
