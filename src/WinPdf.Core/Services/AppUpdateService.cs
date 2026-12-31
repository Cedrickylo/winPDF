using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Windows.Networking.Connectivity;

namespace WinPdf.Core.Services;

public enum UpdateCheckStatus
{
    UpToDate = 0,
    UpdateAvailable = 1,
    Offline = 2,
    Skipped = 3,
    Failed = 4
}

public enum UpdateDownloadStage
{
    Downloading = 0,
    Verifying = 1,
    Ready = 2
}

public sealed record AppUpdateInfo(
    string TagName,
    Version Version,
    string VersionDisplay,
    string Title,
    string RawReleaseNotes,
    string ReleaseNotes,
    string ReleasePageUrl,
    DateTimeOffset? PublishedAt,
    string InstallerFileName,
    string InstallerDownloadUrl,
    long InstallerSizeBytes,
    string? ChecksumDownloadUrl);

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    Version CurrentVersion,
    AppUpdateInfo? Update = null,
    string? ErrorMessage = null);

public readonly record struct UpdateDownloadProgress(
    long BytesReceived,
    long? TotalBytes,
    UpdateDownloadStage Stage)
{
    public double? Percentage =>
        TotalBytes is > 0
            ? Math.Clamp(BytesReceived * 100.0 / TotalBytes.Value, 0.0, 100.0)
            : null;
}

internal sealed class GitHubReleaseDto
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubAssetDto>? Assets { get; set; }
}

internal sealed class GitHubAssetDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string? BrowserDownloadUrl { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

[JsonSerializable(typeof(GitHubReleaseDto))]
internal partial class AppUpdateJsonContext : JsonSerializerContext;

public sealed class AppUpdateService
{
    public const string DefaultRepositoryOwner = "Cedrickylo";
    public const string DefaultRepositoryName = "winPDF";
    public const string DefaultReleasesPageUrl = $"https://github.com/{DefaultRepositoryOwner}/{DefaultRepositoryName}/releases";

    private static readonly string[] TrustedHosts =
    [
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    ];

    private static readonly TimeSpan DefaultCheckTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultDownloadTimeout = TimeSpan.FromMinutes(15);

    private readonly string _latestReleaseApiUrl;
    private readonly Func<bool> _isOnlineProbe;
    private readonly HttpClient _checkClient;
    private readonly HttpClient _downloadClient;
    private readonly string _updatesDirectory;

    public static AppUpdateService Shared { get; } = new();

    public AppUpdateService(
        string owner = DefaultRepositoryOwner,
        string repo = DefaultRepositoryName,
        HttpMessageHandler? handler = null,
        Func<bool>? isOnlineProbe = null,
        string? updatesDirectory = null)
    {
        _latestReleaseApiUrl = $"https://api.github.com/repos/{owner}/{repo}/releases/latest";
        _isOnlineProbe = isOnlineProbe ?? IsInternetAvailable;
        _updatesDirectory = string.IsNullOrWhiteSpace(updatesDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPdf", "Updates")
            : updatesDirectory;

        var disposeHandler = handler is null;
        var checkHandler = handler ?? CreateDefaultHandler();
        var downloadHandler = handler ?? CreateDefaultHandler();

        _checkClient = new HttpClient(checkHandler, disposeHandler)
        {
            Timeout = DefaultCheckTimeout
        };
        ConfigureHeaders(_checkClient);

        _downloadClient = new HttpClient(downloadHandler, disposeHandler)
        {
            Timeout = DefaultDownloadTimeout
        };
        ConfigureHeaders(_downloadClient);
    }

    private static SocketsHttpHandler CreateDefaultHandler() => new()
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 6,
        ConnectTimeout = TimeSpan.FromSeconds(8)
    };

    private static void ConfigureHeaders(HttpClient client)
    {
        var ver = GetCurrentVersion();
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("WinPDF", FormatVersion(ver)));
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
    }

    public static Version GetCurrentVersion(Assembly? assembly = null)
    {
        var targetAssembly = assembly ?? Assembly.GetEntryAssembly() ?? typeof(AppUpdateService).Assembly;
        var info = targetAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (TryParseVersion(info, out var parsed))
            return parsed;

        var asmVer = targetAssembly.GetName().Version;
        if (asmVer is not null)
            return NormalizeVersion(asmVer);

        return new Version(1, 0, 0, 0);
    }

    public static string FormatVersion(Version version)
    {
        var n = NormalizeVersion(version);
        return n.Revision > 0
            ? $"{n.Major}.{n.Minor}.{n.Build}.{n.Revision}"
            : $"{n.Major}.{n.Minor}.{n.Build}";
    }

    public static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];

        var plus = s.IndexOf('+');
        if (plus >= 0)
            s = s[..plus];

        var dash = s.IndexOf('-');
        if (dash >= 0)
            s = s[..dash];

        if (!Version.TryParse(s, out var parsed))
            return false;

        version = NormalizeVersion(parsed);
        return true;
    }

    public static Version NormalizeVersion(Version v) =>
        new(
            Math.Max(0, v.Major),
            Math.Max(0, v.Minor),
            Math.Max(0, v.Build),
            Math.Max(0, v.Revision));

    public static bool IsInternetAvailable()
    {
        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
                return false;
        }
        catch
        {
            // Fall through to WinRT check.
        }

        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile is null)
                return false;

            return profile.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.InternetAccess;
        }
        catch
        {
            try
            {
                return NetworkInterface.GetIsNetworkAvailable();
            }
            catch
            {
                return false;
            }
        }
    }

    public static bool IsTrustedDownloadUri(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        var host = uri.Host;
        foreach (var allowed in TrustedHosts)
        {
            if (string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(
        Version? currentVersion = null,
        string? skippedVersion = null,
        bool respectSkippedVersion = true,
        CancellationToken cancellationToken = default)
    {
        var current = NormalizeVersion(currentVersion ?? GetCurrentVersion());

        if (!_isOnlineProbe())
            return new UpdateCheckResult(UpdateCheckStatus.Offline, current);

        try
        {
            using var response = await _checkClient
                .GetAsync(_latestReleaseApiUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    current,
                    ErrorMessage: $"GitHub returned HTTP {(int)response.StatusCode}.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var release = await JsonSerializer
                .DeserializeAsync(stream, AppUpdateJsonContext.Default.GitHubReleaseDto, cancellationToken)
                .ConfigureAwait(false);

            if (release is null || release.Draft || release.Prerelease)
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, current);

            if (!TryParseVersion(release.TagName, out var latestVersion))
                return new UpdateCheckResult(UpdateCheckStatus.Failed, current, ErrorMessage: "Invalid release version tag.");

            if (latestVersion <= current)
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, current);

            var installer = SelectInstallerAsset(release.Assets);
            if (installer is null ||
                string.IsNullOrWhiteSpace(installer.Name) ||
                !IsTrustedDownloadUri(installer.BrowserDownloadUrl))
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    current,
                    ErrorMessage: "Release does not contain a compatible standard online Windows installer.");
            }

            var checksumAsset = release.Assets?
                .FirstOrDefault(a =>
                    string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) &&
                    IsTrustedDownloadUri(a.BrowserDownloadUrl));

            var versionDisplay = FormatVersion(latestVersion);
            var rawNotes = release.Body?.Trim() ?? string.Empty;
            var cleanNotes = ExtractUserReleaseNotes(rawNotes);
            var releaseUrl = IsTrustedDownloadUri(release.HtmlUrl)
                ? release.HtmlUrl!
                : DefaultReleasesPageUrl;

            var updateInfo = new AppUpdateInfo(
                TagName: release.TagName ?? $"v{versionDisplay}",
                Version: latestVersion,
                VersionDisplay: versionDisplay,
                Title: string.IsNullOrWhiteSpace(release.Name) ? $"WinPDF v{versionDisplay}" : release.Name.Trim(),
                RawReleaseNotes: rawNotes,
                ReleaseNotes: cleanNotes,
                ReleasePageUrl: releaseUrl,
                PublishedAt: release.PublishedAt,
                InstallerFileName: Path.GetFileName(installer.Name),
                InstallerDownloadUrl: installer.BrowserDownloadUrl!,
                InstallerSizeBytes: Math.Max(0, installer.Size),
                ChecksumDownloadUrl: checksumAsset?.BrowserDownloadUrl);

            if (respectSkippedVersion &&
                !string.IsNullOrWhiteSpace(skippedVersion) &&
                TryParseVersion(skippedVersion, out var skippedParsed) &&
                skippedParsed == latestVersion)
            {
                return new UpdateCheckResult(UpdateCheckStatus.Skipped, current, updateInfo);
            }

            return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, current, updateInfo);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            if (!_isOnlineProbe())
                return new UpdateCheckResult(UpdateCheckStatus.Offline, current);

            return new UpdateCheckResult(UpdateCheckStatus.Failed, current, ErrorMessage: ex.Message);
        }
    }

    public async Task<string> DownloadAndVerifyInstallerAsync(
        AppUpdateInfo update,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        if (!_isOnlineProbe())
            throw new InvalidOperationException("You appear to be offline. Connect to the internet to download this update.");

        if (!IsTrustedDownloadUri(update.InstallerDownloadUrl))
            throw new InvalidOperationException("Installer download URL is not from a trusted GitHub host.");

        var safeFileName = SanitizeFileName(update.InstallerFileName);
        if (!safeFileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Release installer asset must be a Windows executable (.exe).");

        Directory.CreateDirectory(_updatesDirectory);
        CleanupOldInstallers(safeFileName);

        var finalPath = Path.Combine(_updatesDirectory, safeFileName);
        var partPath = finalPath + ".part";

        string? expectedSha256 = null;
        if (!string.IsNullOrWhiteSpace(update.ChecksumDownloadUrl) && IsTrustedDownloadUri(update.ChecksumDownloadUrl))
        {
            expectedSha256 = await FetchExpectedSha256Async(
                update.ChecksumDownloadUrl,
                safeFileName,
                cancellationToken).ConfigureAwait(false);
        }

        // Reuse an already downloaded and verified installer if present (e.g. user saved files and clicked Install again).
        if (File.Exists(finalPath))
        {
            var existingSize = new FileInfo(finalPath).Length;
            var sizeMatches = update.InstallerSizeBytes <= 0 || existingSize == update.InstallerSizeBytes;
            if (sizeMatches)
            {
                if (expectedSha256 is not null)
                {
                    progress?.Report(new UpdateDownloadProgress(existingSize, existingSize, UpdateDownloadStage.Verifying));
                    var existingHash = await ComputeSha256HexAsync(finalPath, cancellationToken).ConfigureAwait(false);
                    if (string.Equals(existingHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        progress?.Report(new UpdateDownloadProgress(existingSize, existingSize, UpdateDownloadStage.Ready));
                        return finalPath;
                    }
                }
                else if (update.InstallerSizeBytes > 0)
                {
                    progress?.Report(new UpdateDownloadProgress(existingSize, existingSize, UpdateDownloadStage.Ready));
                    return finalPath;
                }
            }

            TryDeleteFile(finalPath);
        }

        TryDeleteFile(partPath);

        try
        {
            using var response = await _downloadClient
                .GetAsync(update.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength
                ?? (update.InstallerSizeBytes > 0 ? update.InstallerSizeBytes : (long?)null);

            progress?.Report(new UpdateDownloadProgress(0, totalBytes, UpdateDownloadStage.Downloading));

            await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                var lastReportTick = Environment.TickCount64;

                while (true)
                {
                    var read = await remoteStream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    received += read;

                    var now = Environment.TickCount64;
                    if (now - lastReportTick >= 80 || (totalBytes.HasValue && received >= totalBytes.Value))
                    {
                        lastReportTick = now;
                        progress?.Report(new UpdateDownloadProgress(received, totalBytes, UpdateDownloadStage.Downloading));
                    }
                }

                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                progress?.Report(new UpdateDownloadProgress(received, totalBytes ?? received, UpdateDownloadStage.Verifying));
            }

            if (expectedSha256 is not null)
            {
                var actualHash = await ComputeSha256HexAsync(partPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(partPath);
                    throw new InvalidOperationException("Downloaded installer failed SHA-256 integrity verification.");
                }
            }

            File.Move(partPath, finalPath, overwrite: true);
            var finalSize = new FileInfo(finalPath).Length;
            progress?.Report(new UpdateDownloadProgress(finalSize, finalSize, UpdateDownloadStage.Ready));
            return finalPath;
        }
        catch
        {
            TryDeleteFile(partPath);
            throw;
        }
    }

    public static bool LaunchInstallerForAutoUpdate(string installerPath, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
        {
            errorMessage = "Downloaded installer file was not found.";
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = installerPath,
                // /SILENT displays a clean native install progress bar without wizard prompts.
                // /AUTOUPDATE=1 signals WinPdf.iss to automatically relaunch WinPDF once installation completes.
                Arguments = "/SILENT /SP- /CLOSEAPPLICATIONS /NORESTART /AUTOUPDATE=1",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? string.Empty
            };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    public static string ExtractUserReleaseNotes(string? rawMarkdown)
    {
        if (string.IsNullOrWhiteSpace(rawMarkdown))
            return "Bug fixes and performance improvements.";

        // Strip the auto-generated "## Installer & Verification" section (shown natively in the UI instead).
        var stripped = Regex.Replace(
            rawMarkdown,
            @"(?ms)\r?\n*##\s+Installer\s*&\s*Verification\b.*$",
            string.Empty).Trim();

        return string.IsNullOrWhiteSpace(stripped) ? rawMarkdown.Trim() : stripped;
    }

    public static string? ParseSha256FromSums(string? sumsContent, string targetFileName)
    {
        if (string.IsNullOrWhiteSpace(sumsContent) || string.IsNullOrWhiteSpace(targetFileName))
            return null;

        var lines = sumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length < 65)
                continue;

            var parts = Regex.Split(line, @"\s+", RegexOptions.None);
            if (parts.Length < 2)
                continue;

            var hash = parts[0].Trim();
            var name = parts[1].Trim().TrimStart('*');
            if (hash.Length == 64 &&
                IsHexString(hash) &&
                string.Equals(Path.GetFileName(name), targetFileName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToLowerInvariant();
            }
        }

        return null;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }

    public static int ClampIntervalDays(int days) => Math.Clamp(days, 1, 365);

    public static bool ShouldRunAutomaticCheck(AppSettings settings, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.CheckForUpdatesOnLaunch)
            return false;

        if (settings.UpdateCheckTrigger == UpdateCheckTrigger.EveryLaunch)
            return true;

        if (settings.LastUpdateCheckUtc is null)
            return true;

        var intervalDays = ClampIntervalDays(settings.UpdateCheckIntervalDays);
        return (nowUtc - settings.LastUpdateCheckUtc.Value) >= TimeSpan.FromDays(intervalDays);
    }

    public static string FormatNextCheckHint(AppSettings settings, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.CheckForUpdatesOnLaunch)
            return "Automatic update checks are turned off";

        if (settings.UpdateCheckTrigger == UpdateCheckTrigger.EveryLaunch)
            return "Checks in the background on every app launch (skipped when offline)";

        var intervalDays = ClampIntervalDays(settings.UpdateCheckIntervalDays);
        var unit = intervalDays == 1 ? "day" : "days";
        if (settings.LastUpdateCheckUtc is null)
            return $"Checks every {intervalDays} {unit} · First check runs on next launch";

        var elapsed = nowUtc - settings.LastUpdateCheckUtc.Value;
        var remaining = TimeSpan.FromDays(intervalDays) - elapsed;
        if (remaining <= TimeSpan.Zero)
            return $"Checks every {intervalDays} {unit} · Next check due on next launch";

        var remainingDays = (int)Math.Ceiling(remaining.TotalDays);
        var remUnit = remainingDays == 1 ? "day" : "days";
        return $"Checks every {intervalDays} {unit} · Next check in {remainingDays} {remUnit}";
    }

    private async Task<string?> FetchExpectedSha256Async(string checksumUrl, string installerFileName, CancellationToken cancellationToken)
    {
        try
        {
            using var resp = await _checkClient.GetAsync(checksumUrl, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var text = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseSha256FromSums(text, installerFileName);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static GitHubAssetDto? SelectInstallerAsset(List<GitHubAssetDto>? assets)
    {
        if (assets is null || assets.Count == 0)
            return null;

        var archToken = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";

        var exeAssets = assets
            .Where(a => !string.IsNullOrWhiteSpace(a.Name) &&
                        a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(a.BrowserDownloadUrl))
            .ToList();

        if (exeAssets.Count == 0)
            return null;

        // In-app updates only run on a machine where WinPDF (and its shared runtimes) already runs,
        // so strictly use the lightweight online installer and never download the bundled offline installer.
        var onlineAssets = exeAssets
            .Where(a => !IsOfflineBundledInstaller(a.Name!))
            .ToList();

        if (onlineAssets.Count == 0)
            return null;

        return onlineAssets.FirstOrDefault(a =>
                   a.Name!.Contains("setup", StringComparison.OrdinalIgnoreCase) &&
                   a.Name.Contains(archToken, StringComparison.OrdinalIgnoreCase))
               ?? onlineAssets.FirstOrDefault(a => a.Name!.Contains(archToken, StringComparison.OrdinalIgnoreCase))
               ?? onlineAssets.FirstOrDefault(a => a.Name!.Contains("setup", StringComparison.OrdinalIgnoreCase))
               ?? onlineAssets[0];
    }

    private static bool IsOfflineBundledInstaller(string fileName) =>
        fileName.Contains("offline", StringComparison.OrdinalIgnoreCase);

    private static string SanitizeFileName(string fileName)
    {
        var leaf = Path.GetFileName(fileName);
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(leaf.Where(c => !invalid.Contains(c)).ToArray());
        return string.IsNullOrWhiteSpace(clean) ? "WinPdf-Setup-Update.exe" : clean;
    }

    private void CleanupOldInstallers(string keepFileName)
    {
        try
        {
            if (!Directory.Exists(_updatesDirectory))
                return;

            foreach (var file in Directory.EnumerateFiles(_updatesDirectory))
            {
                var name = Path.GetFileName(file);
                if (string.Equals(name, keepFileName, StringComparison.OrdinalIgnoreCase))
                    continue;

                TryDeleteFile(file);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private static bool IsHexString(string value)
    {
        foreach (var ch in value)
        {
            var isHex = (ch is >= '0' and <= '9') ||
                        (ch is >= 'a' and <= 'f') ||
                        (ch is >= 'A' and <= 'F');
            if (!isHex)
                return false;
        }
        return true;
    }
}
