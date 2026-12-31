using System.Net;
using System.Security.Cryptography;
using System.Text;
using WinPdf.Core.Services;
using Xunit;

namespace WinPdf.Tests;

public sealed class AppUpdateServiceTests : IDisposable
{
    private readonly string _tempDir;

    public AppUpdateServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"winpdf_update_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public List<Uri?> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            RequestedUris.Add(request.RequestUri);
            return Task.FromResult(responder(request));
        }
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenOffline_SkipsHttpAndReturnsOffline()
    {
        var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("HTTP must not be called while offline."));
        var svc = new AppUpdateService(
            handler: handler,
            isOnlineProbe: () => false,
            updatesDirectory: _tempDir);

        var result = await svc.CheckForUpdatesAsync(currentVersion: new Version(1, 0, 6));

        Assert.Equal(UpdateCheckStatus.Offline, result.Status);
        Assert.Equal(0, handler.RequestCount);
        Assert.Null(result.Update);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenNewerReleaseExists_ParsesMetadataAndReleaseNotes()
    {
        const string json = """
        {
          "tag_name": "v1.0.7",
          "name": "WinPDF v1.0.7",
          "body": "### Added\n- Automatic update checker with in-app installer.\n\n### Fixed\n- Minor rendering polish.\n\n## Installer & Verification\n\n| File | Size | SHA-256 |\n| :--- | ---: | :--- |\n| `WinPdf-Setup-1.0.7-x64.exe` | 17.5 MB | `abcd` |",
          "html_url": "https://github.com/Cedrickylo/winPDF/releases/tag/v1.0.7",
          "published_at": "2026-12-31T01:00:00Z",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "SHA256SUMS.txt",
              "browser_download_url": "https://github.com/Cedrickylo/winPDF/releases/download/v1.0.7/SHA256SUMS.txt",
              "size": 96
            },
            {
              "name": "WinPdf-Setup-1.0.7-x64.exe",
              "browser_download_url": "https://github.com/Cedrickylo/winPDF/releases/download/v1.0.7/WinPdf-Setup-1.0.7-x64.exe",
              "size": 18350080
            }
          ]
        }
        """;

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        var svc = new AppUpdateService(handler: handler, isOnlineProbe: () => true, updatesDirectory: _tempDir);
        var result = await svc.CheckForUpdatesAsync(currentVersion: new Version(1, 0, 6));

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Update);
        Assert.Equal("1.0.7", result.Update!.VersionDisplay);
        Assert.Equal("WinPdf-Setup-1.0.7-x64.exe", result.Update.InstallerFileName);
        Assert.Equal(18350080, result.Update.InstallerSizeBytes);
        Assert.Contains("Automatic update checker", result.Update.ReleaseNotes);
        Assert.DoesNotContain("Installer & Verification", result.Update.ReleaseNotes);
        Assert.NotNull(result.Update.ChecksumDownloadUrl);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenSameOrOlderVersion_ReturnsUpToDate()
    {
        const string json = """
        {
          "tag_name": "v1.0.6",
          "name": "WinPDF v1.0.6",
          "body": "Current version",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "WinPdf-Setup-1.0.6-x64.exe",
              "browser_download_url": "https://github.com/Cedrickylo/winPDF/releases/download/v1.0.6/WinPdf-Setup-1.0.6-x64.exe",
              "size": 1024
            }
          ]
        }
        """;

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        var svc = new AppUpdateService(handler: handler, isOnlineProbe: () => true, updatesDirectory: _tempDir);
        var same = await svc.CheckForUpdatesAsync(currentVersion: new Version(1, 0, 6));
        var newerLocal = await svc.CheckForUpdatesAsync(currentVersion: new Version(1, 0, 8));

        Assert.Equal(UpdateCheckStatus.UpToDate, same.Status);
        Assert.Equal(UpdateCheckStatus.UpToDate, newerLocal.Status);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_RespectsSkippedVersionOnAutoCheckOnly()
    {
        const string json = """
        {
          "tag_name": "v1.0.7",
          "name": "WinPDF v1.0.7",
          "body": "New release",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "WinPdf-Setup-1.0.7-x64.exe",
              "browser_download_url": "https://github.com/Cedrickylo/winPDF/releases/download/v1.0.7/WinPdf-Setup-1.0.7-x64.exe",
              "size": 1024
            }
          ]
        }
        """;

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        var svc = new AppUpdateService(handler: handler, isOnlineProbe: () => true, updatesDirectory: _tempDir);
        var autoResult = await svc.CheckForUpdatesAsync(
            currentVersion: new Version(1, 0, 6),
            skippedVersion: "1.0.7",
            respectSkippedVersion: true);
        var manualResult = await svc.CheckForUpdatesAsync(
            currentVersion: new Version(1, 0, 6),
            skippedVersion: "1.0.7",
            respectSkippedVersion: false);

        Assert.Equal(UpdateCheckStatus.Skipped, autoResult.Status);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, manualResult.Status);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_IgnoresPrereleaseAndDraft()
    {
        const string prereleaseJson = """
        {
          "tag_name": "v2.0.0-beta.1",
          "draft": false,
          "prerelease": true,
          "assets": []
        }
        """;

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(prereleaseJson, Encoding.UTF8, "application/json")
        });

        var svc = new AppUpdateService(handler: handler, isOnlineProbe: () => true, updatesDirectory: _tempDir);
        var result = await svc.CheckForUpdatesAsync(currentVersion: new Version(1, 0, 6));

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenNetworkFails_DoesNotThrow()
    {
        var handler = new StubHttpMessageHandler(_ => throw new HttpRequestException("No route to host"));
        var svc = new AppUpdateService(handler: handler, isOnlineProbe: () => true, updatesDirectory: _tempDir);

        var result = await svc.CheckForUpdatesAsync(currentVersion: new Version(1, 0, 6));

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.NotNull(result.ErrorMessage);
    }

    [Fact]
    public async Task DownloadAndVerifyInstallerAsync_VerifiesSha256AndSavesFile()
    {
        var payload = Encoding.UTF8.GetBytes("MZ-fake-inno-setup-payload-for-winpdf-update-test");
        var expectedHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var sumsText = $"{expectedHash}  WinPdf-Setup-1.0.7-x64.exe\n";

        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sumsText) };

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        });

        var svc = new AppUpdateService(handler: handler, isOnlineProbe: () => true, updatesDirectory: _tempDir);
        var update = new AppUpdateInfo(
            TagName: "v1.0.7",
            Version: new Version(1, 0, 7, 0),
            VersionDisplay: "1.0.7",
            Title: "WinPDF v1.0.7",
            RawReleaseNotes: "Notes",
            ReleaseNotes: "Notes",
            ReleasePageUrl: "https://github.com/Cedrickylo/winPDF/releases/tag/v1.0.7",
            PublishedAt: DateTimeOffset.UtcNow,
            InstallerFileName: "WinPdf-Setup-1.0.7-x64.exe",
            InstallerDownloadUrl: "https://github.com/Cedrickylo/winPDF/releases/download/v1.0.7/WinPdf-Setup-1.0.7-x64.exe",
            InstallerSizeBytes: payload.Length,
            ChecksumDownloadUrl: "https://github.com/Cedrickylo/winPDF/releases/download/v1.0.7/SHA256SUMS.txt");

        var stages = new List<UpdateDownloadStage>();
        var progress = new Progress<UpdateDownloadProgress>(p => stages.Add(p.Stage));

        var savedPath = await svc.DownloadAndVerifyInstallerAsync(update, progress);

        Assert.True(File.Exists(savedPath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(savedPath));
    }

    [Fact]
    public async Task DownloadAndVerifyInstallerAsync_WhenChecksumMismatch_ThrowsAndDeletesFile()
    {
        var payload = Encoding.UTF8.GetBytes("corrupted-installer-bytes");
        var wrongHash = new string('0', 64);
        var sumsText = $"{wrongHash}  WinPdf-Setup-1.0.7-x64.exe\n";

        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sumsText) };

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        });

        var svc = new AppUpdateService(handler: handler, isOnlineProbe: () => true, updatesDirectory: _tempDir);
        var update = new AppUpdateInfo(
            TagName: "v1.0.7",
            Version: new Version(1, 0, 7, 0),
            VersionDisplay: "1.0.7",
            Title: "WinPDF v1.0.7",
            RawReleaseNotes: "Notes",
            ReleaseNotes: "Notes",
            ReleasePageUrl: "https://github.com/Cedrickylo/winPDF/releases/tag/v1.0.7",
            PublishedAt: DateTimeOffset.UtcNow,
            InstallerFileName: "WinPdf-Setup-1.0.7-x64.exe",
            InstallerDownloadUrl: "https://github.com/Cedrickylo/winPDF/releases/download/v1.0.7/WinPdf-Setup-1.0.7-x64.exe",
            InstallerSizeBytes: payload.Length,
            ChecksumDownloadUrl: "https://github.com/Cedrickylo/winPDF/releases/download/v1.0.7/SHA256SUMS.txt");

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.DownloadAndVerifyInstallerAsync(update));
        Assert.Empty(Directory.GetFiles(_tempDir));
    }

    [Theory]
    [InlineData("https://github.com/Cedrickylo/winPDF/releases/download/v1.0.7/WinPdf-Setup-1.0.7-x64.exe", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset-123/installer.exe", true)]
    [InlineData("http://github.com/Cedrickylo/winPDF/releases/download/v1.0.7/WinPdf-Setup-1.0.7-x64.exe", false)]
    [InlineData("https://evil.example.com/WinPdf-Setup-1.0.7-x64.exe", false)]
    [InlineData("file:///C:/temp/installer.exe", false)]
    public void IsTrustedDownloadUri_EnforcesHttpsAndGitHubHosts(string url, bool expected)
    {
        Assert.Equal(expected, AppUpdateService.IsTrustedDownloadUri(url));
    }

    [Theory]
    [InlineData("v1.0.7", 1, 0, 7, 0)]
    [InlineData("1.0.6+abcdef123", 1, 0, 6, 0)]
    [InlineData("V2.3.4-rc.1", 2, 3, 4, 0)]
    [InlineData("1.2", 1, 2, 0, 0)]
    public void TryParseVersion_HandlesTagsAndSuffixes(string raw, int major, int minor, int build, int rev)
    {
        Assert.True(AppUpdateService.TryParseVersion(raw, out var parsed));
        Assert.Equal(new Version(major, minor, build, rev), parsed);
    }

    [Fact]
    public void ParseSha256FromSums_MatchesExpectedFileName()
    {
        var onlineHash = "a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4e5f6a1b2";
        var offlineHash = "f1e2d3c4b5a6f1e2d3c4b5a6f1e2d3c4b5a6f1e2d3c4b5a6f1e2d3c4b5a6f1e2";
        var content =
            $"{onlineHash}  WinPdf-Setup-1.0.7-x64.exe\r\n" +
            $"{offlineHash}  WinPdf-Setup-Offline-1.0.7-x64.exe\r\n";

        Assert.Equal(onlineHash, AppUpdateService.ParseSha256FromSums(content, "WinPdf-Setup-1.0.7-x64.exe"));
        Assert.Equal(offlineHash, AppUpdateService.ParseSha256FromSums(content, "WinPdf-Setup-Offline-1.0.7-x64.exe"));
        Assert.Null(AppUpdateService.ParseSha256FromSums(content, "other.exe"));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenBothOnlineAndOfflineInstallersExist_PrefersOnlineInstallerRegardlessOfOrder()
    {
        // Put the Offline installer FIRST in the GitHub assets list to verify it is still skipped in favor of the standard online installer.
        const string json = """
        {
          "tag_name": "v1.0.8",
          "name": "WinPDF v1.0.8",
          "body": "Includes online and offline installers.",
          "html_url": "https://github.com/Cedrickylo/winPDF/releases/tag/v1.0.8",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "WinPdf-Setup-Offline-1.0.8-x64.exe",
              "browser_download_url": "https://github.com/Cedrickylo/winPDF/releases/download/v1.0.8/WinPdf-Setup-Offline-1.0.8-x64.exe",
              "size": 157286400
            },
            {
              "name": "WinPdf-Setup-1.0.8-x64.exe",
              "browser_download_url": "https://github.com/Cedrickylo/winPDF/releases/download/v1.0.8/WinPdf-Setup-1.0.8-x64.exe",
              "size": 18350080
            },
            {
              "name": "SHA256SUMS.txt",
              "browser_download_url": "https://github.com/Cedrickylo/winPDF/releases/download/v1.0.8/SHA256SUMS.txt",
              "size": 200
            }
          ]
        }
        """;

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        var svc = new AppUpdateService(handler: handler, isOnlineProbe: () => true, updatesDirectory: _tempDir);
        var result = await svc.CheckForUpdatesAsync(currentVersion: new Version(1, 0, 7));

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Update);
        Assert.Equal("WinPdf-Setup-1.0.8-x64.exe", result.Update!.InstallerFileName);
        Assert.Equal(18350080, result.Update.InstallerSizeBytes);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenOnlyOfflineInstallerExists_FallsBackToOfflineInstaller()
    {
        const string json = """
        {
          "tag_name": "v1.0.8",
          "name": "WinPDF v1.0.8",
          "body": "Offline only release.",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "WinPdf-Setup-Offline-1.0.8-x64.exe",
              "browser_download_url": "https://github.com/Cedrickylo/winPDF/releases/download/v1.0.8/WinPdf-Setup-Offline-1.0.8-x64.exe",
              "size": 157286400
            }
          ]
        }
        """;

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        var svc = new AppUpdateService(handler: handler, isOnlineProbe: () => true, updatesDirectory: _tempDir);
        var result = await svc.CheckForUpdatesAsync(currentVersion: new Version(1, 0, 7));

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Update);
        Assert.Equal("WinPdf-Setup-Offline-1.0.8-x64.exe", result.Update!.InstallerFileName);
    }

    [Fact]
    public void ShouldRunAutomaticCheck_RespectsDisabledTriggerAndIntervalDays()
    {
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

        // Disabled -> never runs automatically
        var disabled = new AppSettings
        {
            CheckForUpdatesOnLaunch = false,
            UpdateCheckTrigger = UpdateCheckTrigger.EveryLaunch
        };
        Assert.False(AppUpdateService.ShouldRunAutomaticCheck(disabled, now));

        // Every launch -> always runs even if recently checked
        var everyLaunch = new AppSettings
        {
            CheckForUpdatesOnLaunch = true,
            UpdateCheckTrigger = UpdateCheckTrigger.EveryLaunch,
            LastUpdateCheckUtc = now.AddMinutes(-1)
        };
        Assert.True(AppUpdateService.ShouldRunAutomaticCheck(everyLaunch, now));

        // Interval days -> runs when never checked before
        var intervalFirstRun = new AppSettings
        {
            CheckForUpdatesOnLaunch = true,
            UpdateCheckTrigger = UpdateCheckTrigger.IntervalDays,
            UpdateCheckIntervalDays = 7,
            LastUpdateCheckUtc = null
        };
        Assert.True(AppUpdateService.ShouldRunAutomaticCheck(intervalFirstRun, now));

        // Interval days -> skips before interval elapses
        var intervalNotDue = new AppSettings
        {
            CheckForUpdatesOnLaunch = true,
            UpdateCheckTrigger = UpdateCheckTrigger.IntervalDays,
            UpdateCheckIntervalDays = 7,
            LastUpdateCheckUtc = now.AddDays(-3)
        };
        Assert.False(AppUpdateService.ShouldRunAutomaticCheck(intervalNotDue, now));

        // Interval days -> runs once interval has elapsed
        var intervalDue = new AppSettings
        {
            CheckForUpdatesOnLaunch = true,
            UpdateCheckTrigger = UpdateCheckTrigger.IntervalDays,
            UpdateCheckIntervalDays = 7,
            LastUpdateCheckUtc = now.AddDays(-7)
        };
        Assert.True(AppUpdateService.ShouldRunAutomaticCheck(intervalDue, now));

        // Invalid non-positive days clamps to 1 day
        var clamped = new AppSettings
        {
            CheckForUpdatesOnLaunch = true,
            UpdateCheckTrigger = UpdateCheckTrigger.IntervalDays,
            UpdateCheckIntervalDays = 0,
            LastUpdateCheckUtc = now.AddHours(-12)
        };
        Assert.False(AppUpdateService.ShouldRunAutomaticCheck(clamped, now));
        Assert.True(AppUpdateService.ShouldRunAutomaticCheck(clamped, now.AddHours(13)));
    }

    [Fact]
    public void FormatNextCheckHint_ReflectsCurrentSchedule()
    {
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

        var off = new AppSettings { CheckForUpdatesOnLaunch = false };
        Assert.Contains("turned off", AppUpdateService.FormatNextCheckHint(off, now));

        var everyLaunch = new AppSettings
        {
            CheckForUpdatesOnLaunch = true,
            UpdateCheckTrigger = UpdateCheckTrigger.EveryLaunch
        };
        Assert.Contains("every app launch", AppUpdateService.FormatNextCheckHint(everyLaunch, now));

        var interval = new AppSettings
        {
            CheckForUpdatesOnLaunch = true,
            UpdateCheckTrigger = UpdateCheckTrigger.IntervalDays,
            UpdateCheckIntervalDays = 14,
            LastUpdateCheckUtc = now.AddDays(-4)
        };
        var hint = AppUpdateService.FormatNextCheckHint(interval, now);
        Assert.Contains("14 days", hint);
        Assert.Contains("10 days", hint);
    }
}
