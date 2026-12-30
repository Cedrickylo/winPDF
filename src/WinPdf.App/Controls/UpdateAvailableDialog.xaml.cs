using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using WinPdf.App.Services;
using WinPdf.Core.Services;

namespace WinPdf.App.Controls;

public sealed partial class UpdateAvailableDialog : ContentDialog
{
    private readonly AppUpdateInfo _update;
    private readonly Version _currentVersion;
    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;

    public bool UserSkippedVersion { get; private set; }
    public string? DownloadedInstallerPath { get; private set; }

    public UpdateAvailableDialog(AppUpdateInfo update, Version currentVersion)
    {
        _update = update;
        _currentVersion = currentVersion;
        InitializeComponent();

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "winpdf-256.png");
        if (File.Exists(iconPath))
            AppIconImage.Source = new BitmapImage(new Uri(iconPath));

        Title = $"Update available — v{update.VersionDisplay}";
        ReleaseTitleText.Text = update.Title;
        VersionTransitionText.Text = $"v{AppUpdateService.FormatVersion(currentVersion)} → v{update.VersionDisplay}";

        var metaParts = new List<string>();
        if (update.PublishedAt.HasValue)
            metaParts.Add(update.PublishedAt.Value.LocalDateTime.ToString("MMM d, yyyy"));
        if (update.InstallerSizeBytes > 0)
            metaParts.Add(AppUpdateService.FormatBytes(update.InstallerSizeBytes));
        ReleaseMetaText.Text = string.Join(" · ", metaParts);

        if (Uri.TryCreate(update.ReleasePageUrl, UriKind.Absolute, out var uri))
            GitHubReleaseLink.NavigateUri = uri;
        else
            GitHubReleaseLink.Visibility = Visibility.Collapsed;

        ReleaseNotesHost.Content = ReleaseNotesRenderer.BuildReleaseNotesContent(update.ReleaseNotes, compact: false);

        VerificationHintText.Text = string.IsNullOrWhiteSpace(update.ChecksumDownloadUrl)
            ? "Downloads directly in WinPDF and runs the silent updater automatically."
            : "Downloads directly in WinPDF, verifies the SHA-256 checksum, and installs automatically.";
    }

    private async void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_isDownloading)
            return;

        await StartDownloadAsync();
    }

    private void ContentDialog_SecondaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_isDownloading)
        {
            args.Cancel = true;
            return;
        }

        UserSkippedVersion = true;
    }

    private void ContentDialog_CloseButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_isDownloading)
        {
            args.Cancel = true;
            _downloadCts?.Cancel();
        }
    }

    private async Task StartDownloadAsync()
    {
        _isDownloading = true;
        StatusInfoBar.IsOpen = false;
        AutoUpdateHintPanel.Visibility = Visibility.Collapsed;
        DownloadProgressPanel.Visibility = Visibility.Visible;
        DownloadProgressBar.IsIndeterminate = true;
        DownloadProgressBar.Value = 0;
        DownloadStageText.Text = $"Downloading {_update.InstallerFileName}...";
        DownloadPercentText.Text = string.Empty;
        DownloadBytesText.Text = "Connecting to GitHub Releases...";

        IsPrimaryButtonEnabled = false;
        IsSecondaryButtonEnabled = false;
        SecondaryButtonText = string.Empty;
        CloseButtonText = "Cancel download";

        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (p.Stage == UpdateDownloadStage.Verifying)
                {
                    DownloadStageText.Text = "Verifying SHA-256 checksum...";
                    DownloadProgressBar.IsIndeterminate = true;
                    DownloadPercentText.Text = "100%";
                    DownloadBytesText.Text = "Checking installer integrity before launching Setup...";
                }
                else if (p.Stage == UpdateDownloadStage.Ready)
                {
                    DownloadStageText.Text = "Update ready — launching installer...";
                    DownloadProgressBar.IsIndeterminate = false;
                    DownloadProgressBar.Value = 100;
                    DownloadPercentText.Text = "100%";
                }
                else
                {
                    DownloadStageText.Text = $"Downloading {_update.InstallerFileName}...";
                    if (p.Percentage is double pct)
                    {
                        DownloadProgressBar.IsIndeterminate = false;
                        DownloadProgressBar.Value = pct;
                        DownloadPercentText.Text = $"{pct:F0}%";
                        DownloadBytesText.Text = $"{AppUpdateService.FormatBytes(p.BytesReceived)} of {AppUpdateService.FormatBytes(p.TotalBytes!.Value)}";
                    }
                    else
                    {
                        DownloadProgressBar.IsIndeterminate = true;
                        DownloadPercentText.Text = string.Empty;
                        DownloadBytesText.Text = $"{AppUpdateService.FormatBytes(p.BytesReceived)} downloaded";
                    }
                }
            });
        });

        try
        {
            var path = await AppUpdateService.Shared
                .DownloadAndVerifyInstallerAsync(_update, progress, ct);

            DownloadedInstallerPath = path;
            _isDownloading = false;
            Hide();
        }
        catch (OperationCanceledException)
        {
            ResetToIdleState("Download cancelled.", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            ResetToIdleState(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _isDownloading = false;
            _downloadCts?.Dispose();
            _downloadCts = null;
        }
    }

    private void ResetToIdleState(string message, InfoBarSeverity severity)
    {
        DownloadProgressPanel.Visibility = Visibility.Collapsed;
        AutoUpdateHintPanel.Visibility = Visibility.Visible;
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = severity == InfoBarSeverity.Error ? "Download failed" : "Download cancelled";
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;

        PrimaryButtonText = severity == InfoBarSeverity.Error ? "Retry download" : "Download & update";
        SecondaryButtonText = "Skip this version";
        CloseButtonText = "Later";
        IsPrimaryButtonEnabled = true;
        IsSecondaryButtonEnabled = true;
    }
}
