using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinPdf.App.Controls;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.Core.Services;

namespace WinPdf.App;

public sealed partial class MainWindow
{
    private AppUpdateInfo? _notifiedUpdate;
    private string? _readyInstallerPath;
    private CancellationTokenSource? _updateCheckCts;
    private CancellationTokenSource? _updateDownloadCts;
    private bool _isUpdateNotificationActive;
    private bool _isUpdateDownloading;

    private async Task CheckForUpdatesOnLaunchAsync()
    {
        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = new CancellationTokenSource();
        var ct = _updateCheckCts.Token;

        try
        {
            // Defer slightly so window chrome, Mica backdrop, and any startup PDF render with zero contention.
            await Task.Delay(TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);

            var skippedVersion = AppSettingsStore.Current.SkippedUpdateVersion;
            var currentVersion = AppUpdateService.GetCurrentVersion(typeof(MainWindow).Assembly);

            var result = await Task.Run(
                () => AppUpdateService.Shared.CheckForUpdatesAsync(
                    currentVersion: currentVersion,
                    skippedVersion: skippedVersion,
                    respectSkippedVersion: true,
                    cancellationToken: ct),
                ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
                return;

            // Record last check timestamp only when GitHub was actually reached (never when offline/failed).
            if (result.Status is UpdateCheckStatus.UpToDate or UpdateCheckStatus.UpdateAvailable or UpdateCheckStatus.Skipped)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    AppSettingsStore.Current.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
                    AppSettingsStore.Save();
                });
            }

            // Silent when offline, up-to-date, skipped, or transiently unreachable.
            if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Update is not null)
            {
                var update = result.Update;
                DispatcherQueue.TryEnqueue(() =>
                {
                    App.SetAvailableUpdate(update);
                    ShowUpdateNotification(update);
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Never surface errors during silent background launch checks.
        }
    }

    private void CancelActiveUpdateOperations()
    {
        try { _updateCheckCts?.Cancel(); } catch { }
        try { _updateDownloadCts?.Cancel(); } catch { }
        _updateCheckCts?.Dispose();
        _updateCheckCts = null;
        _updateDownloadCts?.Dispose();
        _updateDownloadCts = null;
    }

    public void ShowUpdateNotification(AppUpdateInfo update)
    {
        _notifiedUpdate = update;
        _readyInstallerPath = null;
        _isUpdateNotificationActive = true;

        var currentDisplay = AppUpdateService.FormatVersion(AppUpdateService.GetCurrentVersion(typeof(MainWindow).Assembly));
        UpdateNotifTitleText.Text = $"Update available · v{update.VersionDisplay}";

        var meta = update.InstallerSizeBytes > 0
            ? $"Current: v{currentDisplay} · {AppUpdateService.FormatBytes(update.InstallerSizeBytes)}"
            : $"Current: v{currentDisplay}";
        UpdateNotifSubtitleText.Text = meta;

        UpdateNotifNotesHost.Content = ReleaseNotesRenderer.BuildReleaseNotesContent(update.ReleaseNotes, compact: true);
        UpdateNotifNotesBorder.Visibility = Visibility.Visible;
        UpdateNotifProgressPanel.Visibility = Visibility.Collapsed;
        UpdateNotifErrorText.Visibility = Visibility.Collapsed;
        UpdateNotifDownloadBtn.Visibility = Visibility.Visible;
        UpdateNotifDownloadBtn.IsEnabled = true;
        UpdateNotifDownloadBtnText.Text = "Download & update";
        UpdateNotifDetailsBtn.Visibility = Visibility.Visible;
        UpdateNotifCancelBtn.Visibility = Visibility.Collapsed;
        UpdateNotifDismissBtn.IsEnabled = true;

        if (UpdateNotificationShadow.Receivers.Count == 0)
        {
            UpdateNotificationShadow.Receivers.Add(MainTabView);
        }

        UpdateNotificationVisibilityForOverlayState();
    }

    private void HideUpdateNotification()
    {
        _isUpdateNotificationActive = false;
        UpdateNotificationCard.IsHitTestVisible = false;
        UpdateNotificationCard.Opacity = 0.0;
        UpdateNotificationCard.Translation = new Vector3(0, 16, 32);

        if (!SystemEffectsService.EffectiveAnimationsEnabled)
        {
            UpdateNotificationCard.Visibility = Visibility.Collapsed;
            return;
        }

        var hideTimer = DispatcherQueue.CreateTimer();
        hideTimer.Interval = TimeSpan.FromMilliseconds(230);
        hideTimer.IsRepeating = false;
        hideTimer.Tick += (_, _) =>
        {
            if (!_isUpdateNotificationActive)
                UpdateNotificationCard.Visibility = Visibility.Collapsed;
        };
        hideTimer.Start();
    }

    private void UpdateNotificationVisibilityForOverlayState()
    {
        if (!_isUpdateNotificationActive)
            return;

        var blockedByFullscreen = IsFullScreen || _isSlideshowActive;
        if (blockedByFullscreen)
        {
            UpdateNotificationCard.IsHitTestVisible = false;
            UpdateNotificationCard.Opacity = 0.0;
            UpdateNotificationCard.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateNotificationCard.Visibility = Visibility.Visible;
        UpdateNotificationCard.IsHitTestVisible = true;
        UpdateNotificationCard.Opacity = 1.0;
        UpdateNotificationCard.Translation = new Vector3(0, 0, 32);
    }

    private void UpdateNotifDismiss_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdateDownloading)
        {
            _updateDownloadCts?.Cancel();
            return;
        }
        HideUpdateNotification();
    }

    private async void UpdateNotifDetails_Click(object sender, RoutedEventArgs e)
    {
        if (_notifiedUpdate is null || _isUpdateDownloading)
            return;

        await ShowUpdateDialogAsync(_notifiedUpdate);
    }

    private void UpdateNotifCancel_Click(object sender, RoutedEventArgs e)
    {
        _updateDownloadCts?.Cancel();
    }

    private async void UpdateNotifDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_notifiedUpdate is null || _isUpdateDownloading)
            return;

        // If already downloaded & verified (e.g. after saving unsaved edits), launch immediately.
        if (!string.IsNullOrWhiteSpace(_readyInstallerPath) && File.Exists(_readyInstallerPath))
        {
            await ApplyDownloadedUpdateAsync(_readyInstallerPath);
            return;
        }

        await DownloadUpdateFromNotificationAsync(_notifiedUpdate);
    }

    private async Task DownloadUpdateFromNotificationAsync(AppUpdateInfo update)
    {
        _isUpdateDownloading = true;
        UpdateNotifErrorText.Visibility = Visibility.Collapsed;
        UpdateNotifNotesBorder.Visibility = Visibility.Collapsed;
        UpdateNotifProgressPanel.Visibility = Visibility.Visible;
        UpdateNotifProgressBar.IsIndeterminate = true;
        UpdateNotifProgressBar.Value = 0;
        UpdateNotifProgressLabel.Text = $"Downloading v{update.VersionDisplay}...";
        UpdateNotifProgressPercent.Text = string.Empty;
        UpdateNotifProgressDetail.Text = "Connecting to GitHub Releases...";

        UpdateNotifDownloadBtn.Visibility = Visibility.Collapsed;
        UpdateNotifDetailsBtn.Visibility = Visibility.Collapsed;
        UpdateNotifCancelBtn.Visibility = Visibility.Visible;
        UpdateNotifDismissBtn.IsEnabled = false;

        _updateDownloadCts?.Dispose();
        _updateDownloadCts = new CancellationTokenSource();
        var ct = _updateDownloadCts.Token;

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (p.Stage == UpdateDownloadStage.Verifying)
                {
                    UpdateNotifProgressLabel.Text = "Verifying SHA-256 checksum...";
                    UpdateNotifProgressBar.IsIndeterminate = true;
                    UpdateNotifProgressPercent.Text = "100%";
                    UpdateNotifProgressDetail.Text = "Checking installer integrity...";
                }
                else if (p.Stage == UpdateDownloadStage.Ready)
                {
                    UpdateNotifProgressLabel.Text = "Update verified — installing...";
                    UpdateNotifProgressBar.IsIndeterminate = false;
                    UpdateNotifProgressBar.Value = 100;
                    UpdateNotifProgressPercent.Text = "100%";
                    UpdateNotifProgressDetail.Text = "WinPDF will restart automatically.";
                }
                else
                {
                    UpdateNotifProgressLabel.Text = $"Downloading v{update.VersionDisplay}...";
                    if (p.Percentage is double pct)
                    {
                        UpdateNotifProgressBar.IsIndeterminate = false;
                        UpdateNotifProgressBar.Value = pct;
                        UpdateNotifProgressPercent.Text = $"{pct:F0}%";
                        UpdateNotifProgressDetail.Text =
                            $"{AppUpdateService.FormatBytes(p.BytesReceived)} of {AppUpdateService.FormatBytes(p.TotalBytes!.Value)}";
                    }
                    else
                    {
                        UpdateNotifProgressBar.IsIndeterminate = true;
                        UpdateNotifProgressPercent.Text = string.Empty;
                        UpdateNotifProgressDetail.Text = $"{AppUpdateService.FormatBytes(p.BytesReceived)} downloaded";
                    }
                }
            });
        });

        try
        {
            var installerPath = await AppUpdateService.Shared
                .DownloadAndVerifyInstallerAsync(update, progress, ct);

            _readyInstallerPath = installerPath;
            _isUpdateDownloading = false;
            UpdateNotifCancelBtn.Visibility = Visibility.Collapsed;
            UpdateNotifDismissBtn.IsEnabled = true;

            var launched = await ApplyDownloadedUpdateAsync(installerPath);
            if (!launched)
            {
                // User cancelled saving an unsaved file — keep verified installer ready to install anytime.
                UpdateNotifProgressPanel.Visibility = Visibility.Collapsed;
                UpdateNotifNotesBorder.Visibility = Visibility.Visible;
                UpdateNotifDownloadBtn.Visibility = Visibility.Visible;
                UpdateNotifDownloadBtn.IsEnabled = true;
                UpdateNotifDownloadBtnText.Text = "Install & restart";
                UpdateNotifDetailsBtn.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException)
        {
            _isUpdateDownloading = false;
            UpdateNotifProgressPanel.Visibility = Visibility.Collapsed;
            UpdateNotifNotesBorder.Visibility = Visibility.Visible;
            UpdateNotifDownloadBtn.Visibility = Visibility.Visible;
            UpdateNotifDownloadBtn.IsEnabled = true;
            UpdateNotifDownloadBtnText.Text = "Download & update";
            UpdateNotifDetailsBtn.Visibility = Visibility.Visible;
            UpdateNotifCancelBtn.Visibility = Visibility.Collapsed;
            UpdateNotifDismissBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            _isUpdateDownloading = false;
            UpdateNotifProgressPanel.Visibility = Visibility.Collapsed;
            UpdateNotifNotesBorder.Visibility = Visibility.Visible;
            UpdateNotifErrorText.Text = ex.Message;
            UpdateNotifErrorText.Visibility = Visibility.Visible;
            UpdateNotifDownloadBtn.Visibility = Visibility.Visible;
            UpdateNotifDownloadBtn.IsEnabled = true;
            UpdateNotifDownloadBtnText.Text = "Retry download";
            UpdateNotifDetailsBtn.Visibility = Visibility.Visible;
            UpdateNotifCancelBtn.Visibility = Visibility.Collapsed;
            UpdateNotifDismissBtn.IsEnabled = true;
        }
        finally
        {
            _updateDownloadCts?.Dispose();
            _updateDownloadCts = null;
        }
    }

    public async Task ShowUpdateDialogAsync(AppUpdateInfo update)
    {
        if (RootLayout.XamlRoot is null)
            return;

        string? downloadedPath = null;
        var skipped = false;

        await _dialogSemaphore.WaitAsync();
        try
        {
            var currentVersion = AppUpdateService.GetCurrentVersion(typeof(MainWindow).Assembly);
            var dialog = new UpdateAvailableDialog(update, currentVersion)
            {
                XamlRoot = RootLayout.XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };

            await DialogAccessibilityHelper.ShowWithFocusManagementAsync(dialog);
            downloadedPath = dialog.DownloadedInstallerPath;
            skipped = dialog.UserSkippedVersion;
        }
        finally
        {
            _dialogSemaphore.Release();
        }

        if (skipped)
        {
            AppSettingsStore.Current.SkippedUpdateVersion = update.VersionDisplay;
            AppSettingsStore.Save();
            HideUpdateNotification();
            return;
        }

        if (!string.IsNullOrWhiteSpace(downloadedPath) && File.Exists(downloadedPath))
        {
            _readyInstallerPath = downloadedPath;
            var launched = await ApplyDownloadedUpdateAsync(downloadedPath);
            if (!launched)
            {
                ShowUpdateNotification(update);
                _readyInstallerPath = downloadedPath;
                UpdateNotifDownloadBtnText.Text = "Install & restart";
            }
        }
    }

    private async Task<bool> ApplyDownloadedUpdateAsync(string installerPath)
    {
        var canClose = await App.ConfirmAllWindowsCanCloseForUpdateAsync();
        if (!canClose)
            return false;

        if (!AppUpdateService.LaunchInstallerForAutoUpdate(installerPath, out var error))
        {
            await ShowErrorDialogAsync(
                "Could not launch updater",
                error ?? "Failed to start the WinPDF update installer.");
            return false;
        }

        App.ExitForUpdate();
        return true;
    }

    internal async Task<bool> ConfirmUnsavedTabsForUpdateAsync()
    {
        var unsavedTabs = MainTabView.TabItems
            .OfType<TabViewItem>()
            .Where(t => t.Tag is DocumentTabViewModel vm && vm.HasUnsavedChanges)
            .ToList();

        if (unsavedTabs.Count == 0)
            return true;

        BringToForeground();
        if (_isSlideshowActive)
            ExitSlideshow();

        foreach (var tab in unsavedTabs)
        {
            MainTabView.SelectedItem = tab;
            SelectDocumentTabVisual();
            var canClose = await ConfirmCloseTabIfDirtyAsync(tab);
            if (!canClose)
                return false;
        }

        return true;
    }

    internal void ForceCloseForUpdate()
    {
        foreach (var tab in MainTabView.TabItems.OfType<TabViewItem>())
        {
            if (tab.Tag is DocumentTabViewModel vm)
                vm.DiscardRecoveryOnDispose = true;
        }
        _allowClose = true;
        Close();
    }
}
