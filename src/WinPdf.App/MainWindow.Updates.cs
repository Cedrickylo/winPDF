using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
    private bool _isUpdateDownloading;
    private bool _pendingAutoShowUpdateNotification;
    private bool _isReanchoringUpdateFlyout;
    private long _updateFlyoutClosedTickMs;
    private string _updateProgressShortStatus = string.Empty;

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

    private void OnAppAvailableUpdateChanged(AppUpdateInfo? update)
    {
        DispatcherQueue.TryEnqueue(() => SyncAvailableUpdateState(update, autoShowFlyout: false));
    }

    private void ApplyUpdateFlyoutBackdrop(bool forceStyleUpdate = false)
    {
        if (UpdateNotificationFlyout is null)
            return;

        if (!forceStyleUpdate && UpdateNotificationFlyout.IsOpen)
        {
            SystemEffectsService.ApplyToOpenMenuPopups(RootLayout.XamlRoot);
            return;
        }

        SystemEffectsService.ApplyToFlyout(UpdateNotificationFlyout);
        if (!SystemEffectsService.IsHighContrast &&
            UpdateNotificationFlyout.FlyoutPresenterStyle is Style baseStyle)
        {
            var presenterStyle = new Style(typeof(FlyoutPresenter)) { BasedOn = baseStyle };
            presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16, 14, 16, 14)));
            presenterStyle.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 420.0));
            presenterStyle.Setters.Add(new Setter(ScrollViewer.HorizontalScrollModeProperty, ScrollMode.Disabled));
            presenterStyle.Setters.Add(new Setter(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
            presenterStyle.Setters.Add(new Setter(ScrollViewer.VerticalScrollModeProperty, ScrollMode.Auto));
            presenterStyle.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto));
            UpdateNotificationFlyout.FlyoutPresenterStyle = presenterStyle;
        }
    }

    private void SyncAvailableUpdateState(AppUpdateInfo? update, bool autoShowFlyout)
    {
        if (update is null)
        {
            _notifiedUpdate = null;
            _readyInstallerPath = null;
            _pendingAutoShowUpdateNotification = false;
            _updateProgressShortStatus = string.Empty;
            HideUpdateNotification();
            UpdateTitleBarUpdateControls(reanchorFlyoutIfOpen: false);
            return;
        }

        var isNewUpdate = _notifiedUpdate is null ||
            !string.Equals(_notifiedUpdate.VersionDisplay, update.VersionDisplay, StringComparison.OrdinalIgnoreCase);

        _notifiedUpdate = update;

        if (isNewUpdate && !_isUpdateDownloading)
        {
            _readyInstallerPath = null;
            _updateProgressShortStatus = string.Empty;
            PopulateUpdateNotificationContent(update);
        }

        var visibilityChanged = UpdateTitleBarUpdateControls(reanchorFlyoutIfOpen: false);
        if (autoShowFlyout)
        {
            ShowUpdateFlyout(userInitiated: false, deferForLayout: visibilityChanged);
        }
    }

    private void PopulateUpdateNotificationContent(AppUpdateInfo update)
    {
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
        UpdateNotifDownloadBtnText.Text = !string.IsNullOrWhiteSpace(_readyInstallerPath) && File.Exists(_readyInstallerPath)
            ? "Install & restart"
            : "Download & update";
        UpdateNotifDetailsBtn.Visibility = Visibility.Visible;
        UpdateNotifCancelBtn.Visibility = Visibility.Collapsed;
        UpdateNotifDismissBtn.IsEnabled = true;
    }

    public void ShowUpdateNotification(AppUpdateInfo update)
    {
        SyncAvailableUpdateState(update, autoShowFlyout: true);
    }

    private bool UpdateTitleBarUpdateControls(bool reanchorFlyoutIfOpen)
    {
        if (TitleBarUpdateButton is null || TitleBarSettingsButton is null || TitleBarMoreButton is null)
            return false;

        var hasUpdate = _notifiedUpdate is not null;
        var useCompactOverflow = hasUpdate && _isCompactWindow;
        var targetUpdateVis = hasUpdate && !_isCompactWindow ? Visibility.Visible : Visibility.Collapsed;
        var targetSettingsVis = useCompactOverflow ? Visibility.Collapsed : Visibility.Visible;
        var targetMoreVis = useCompactOverflow ? Visibility.Visible : Visibility.Collapsed;

        var visibilityChanged =
            TitleBarUpdateButton.Visibility != targetUpdateVis ||
            TitleBarSettingsButton.Visibility != targetSettingsVis ||
            TitleBarMoreButton.Visibility != targetMoreVis;

        TitleBarUpdateButton.Visibility = targetUpdateVis;
        TitleBarSettingsButton.Visibility = targetSettingsVis;
        TitleBarMoreButton.Visibility = targetMoreVis;

        if (!useCompactOverflow && TitleBarMoreFlyout.IsOpen)
            TitleBarMoreFlyout.Hide();

        // Sync icon, progress ring, badge dot, tooltip, and compact overflow menu text
        var isReady = !_isUpdateDownloading && !string.IsNullOrWhiteSpace(_readyInstallerPath) && File.Exists(_readyInstallerPath);
        TitleBarUpdateIcon.Visibility = _isUpdateDownloading ? Visibility.Collapsed : Visibility.Visible;
        TitleBarUpdateProgressRing.Visibility = _isUpdateDownloading ? Visibility.Visible : Visibility.Collapsed;
        TitleBarUpdateProgressRing.IsActive = _isUpdateDownloading;
        TitleBarUpdateBadge.Visibility = hasUpdate && !_isUpdateDownloading ? Visibility.Visible : Visibility.Collapsed;

        TitleBarMoreIcon.Visibility = _isUpdateDownloading ? Visibility.Collapsed : Visibility.Visible;
        TitleBarMoreProgressRing.Visibility = _isUpdateDownloading ? Visibility.Visible : Visibility.Collapsed;
        TitleBarMoreProgressRing.IsActive = _isUpdateDownloading;
        TitleBarMoreUpdateBadge.Visibility = hasUpdate && !_isUpdateDownloading ? Visibility.Visible : Visibility.Collapsed;

        if (hasUpdate && _notifiedUpdate is not null)
        {
            var ver = _notifiedUpdate.VersionDisplay;
            string statusText;
            if (_isUpdateDownloading)
            {
                statusText = string.IsNullOrWhiteSpace(_updateProgressShortStatus)
                    ? $"Downloading update v{ver}..."
                    : $"Downloading update v{ver} ({_updateProgressShortStatus})";
            }
            else if (isReady)
            {
                statusText = $"Install update v{ver}";
            }
            else
            {
                statusText = $"Update available (v{ver})";
            }

            ToolTipService.SetToolTip(TitleBarUpdateButton, statusText);
            AutomationProperties.SetName(TitleBarUpdateButton, statusText);

            var compactTip = $"{statusText} · Settings";
            ToolTipService.SetToolTip(TitleBarMoreButton, compactTip);
            AutomationProperties.SetName(TitleBarMoreButton, compactTip);

            TitleBarMoreUpdateItem.Text = statusText;
        }

        ScheduleTitleBarPassthroughUpdate();

        if (reanchorFlyoutIfOpen && visibilityChanged && UpdateNotificationFlyout.IsOpen)
        {
            _isReanchoringUpdateFlyout = true;
            UpdateNotificationFlyout.Hide();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                _isReanchoringUpdateFlyout = false;
                ShowUpdateFlyout(userInitiated: true, deferForLayout: false);
            });
        }

        return visibilityChanged;
    }

    private FrameworkElement? GetUpdateFlyoutAnchor()
    {
        if (TitleBarUpdateButton.Visibility == Visibility.Visible)
            return TitleBarUpdateButton;
        if (TitleBarMoreButton.Visibility == Visibility.Visible)
            return TitleBarMoreButton;
        return TitleBarSettingsButton.Visibility == Visibility.Visible
            ? TitleBarSettingsButton
            : TitleBarActionsPanel;
    }

    private void ShowUpdateFlyout(bool userInitiated, bool deferForLayout = false)
    {
        if (_notifiedUpdate is null || RootLayout.XamlRoot is null)
            return;

        if (_isSlideshowActive)
        {
            if (!userInitiated)
                _pendingAutoShowUpdateNotification = true;
            return;
        }

        if (!userInitiated && (IsFullScreen || IsWindowMinimized))
        {
            _pendingAutoShowUpdateNotification = true;
            return;
        }

        _pendingAutoShowUpdateNotification = false;
        ApplyUpdateFlyoutBackdrop(forceStyleUpdate: true);

        void OpenAnchored()
        {
            if (_notifiedUpdate is null || RootLayout.XamlRoot is null || _isSlideshowActive)
                return;
            if (!userInitiated && (IsFullScreen || IsWindowMinimized))
            {
                _pendingAutoShowUpdateNotification = true;
                return;
            }

            var anchor = GetUpdateFlyoutAnchor();
            if (anchor is null || anchor.Visibility != Visibility.Visible)
                return;

            var options = new FlyoutShowOptions
            {
                Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
                ShowMode = userInitiated ? FlyoutShowMode.Standard : FlyoutShowMode.Transient
            };

            try
            {
                UpdateNotificationFlyout.ShowAt(anchor, options);
            }
            catch
            {
            }
        }

        var currentAnchor = GetUpdateFlyoutAnchor();
        if (deferForLayout ||
            TitleBarMoreFlyout.IsOpen ||
            currentAnchor is null ||
            currentAnchor.ActualWidth <= 0 ||
            currentAnchor.ActualHeight <= 0)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, OpenAnchored);
        }
        else
        {
            OpenAnchored();
        }
    }

    private void HideUpdateNotification()
    {
        _pendingAutoShowUpdateNotification = false;
        if (UpdateNotificationFlyout is not null && UpdateNotificationFlyout.IsOpen)
        {
            UpdateNotificationFlyout.Hide();
        }
        if (TitleBarUpdateButton is not null)
        {
            TitleBarUpdateButton.IsChecked = false;
        }
    }

    private void TryShowPendingUpdateNotification()
    {
        if (!_pendingAutoShowUpdateNotification || _notifiedUpdate is null)
            return;

        if (IsFullScreen || _isSlideshowActive || IsWindowMinimized)
            return;

        ShowUpdateFlyout(userInitiated: false, deferForLayout: false);
    }

    private void UpdateNotificationVisibilityForOverlayState()
    {
        var blockedByOverlay = IsFullScreen || _isSlideshowActive;
        if (blockedByOverlay)
        {
            if (UpdateNotificationFlyout.IsOpen)
                UpdateNotificationFlyout.Hide();
            if (TitleBarMoreFlyout.IsOpen)
                TitleBarMoreFlyout.Hide();
            return;
        }

        TryShowPendingUpdateNotification();
    }

    private void TitleBarUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSuppressedTitleBarClick(TitleBarUpdateButton))
        {
            TitleBarUpdateButton.IsChecked = UpdateNotificationFlyout.IsOpen;
            return;
        }

        if (_notifiedUpdate is null)
        {
            TitleBarUpdateButton.IsChecked = false;
            return;
        }

        if (UpdateNotificationFlyout.IsOpen)
        {
            HideUpdateNotification();
            return;
        }

        // Clicking the toggle button while the flyout is open triggers light-dismiss before Click fires.
        if (Environment.TickCount64 - _updateFlyoutClosedTickMs < 250)
        {
            TitleBarUpdateButton.IsChecked = false;
            return;
        }

        ShowUpdateFlyout(userInitiated: true, deferForLayout: false);
    }

    private void TitleBarMoreFlyout_Opening(object sender, object e)
    {
        if (ConsumeSuppressedTitleBarClick(TitleBarMoreButton))
        {
            TitleBarMoreFlyout.Hide();
            return;
        }

        UpdateTitleBarUpdateControls(reanchorFlyoutIfOpen: false);
        TitleBarMoreSettingsItem.Text = _isSettingsOpen ? "Close settings (Ctrl+,)" : "Settings (Ctrl+,)";
        SystemEffectsService.ApplyToFlyout(TitleBarMoreFlyout);
    }

    private void TitleBarMoreUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_notifiedUpdate is null)
            return;

        // Allow the 3-dot MenuFlyout to finish closing before opening the anchored Update Flyout.
        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal,
            () => ShowUpdateFlyout(userInitiated: true, deferForLayout: false));
    }

    private void TitleBarMoreSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_isSettingsOpen) CloseSettingsView();
        else ShowSettingsView();
    }

    private void UpdateNotificationFlyout_Opening(object sender, object e)
    {
        ApplyUpdateFlyoutBackdrop(forceStyleUpdate: true);
    }

    private void UpdateNotificationFlyout_Opened(object sender, object e)
    {
        if (TitleBarUpdateButton is not null)
            TitleBarUpdateButton.IsChecked = true;
        SystemEffectsService.ApplyToOpenMenuPopups(RootLayout.XamlRoot);
    }

    private void UpdateNotificationFlyout_Closed(object sender, object e)
    {
        if (TitleBarUpdateButton is not null)
            TitleBarUpdateButton.IsChecked = false;
        if (!_isReanchoringUpdateFlyout)
            _updateFlyoutClosedTickMs = Environment.TickCount64;
    }

    private void UpdateNotifDismiss_Click(object sender, RoutedEventArgs e)
    {
        HideUpdateNotification();
    }

    private async void UpdateNotifDetails_Click(object sender, RoutedEventArgs e)
    {
        if (_notifiedUpdate is null || _isUpdateDownloading)
            return;

        HideUpdateNotification();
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
        _updateProgressShortStatus = "Connecting...";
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
        UpdateNotifDismissBtn.IsEnabled = true;
        UpdateTitleBarUpdateControls(reanchorFlyoutIfOpen: false);

        _updateDownloadCts?.Dispose();
        _updateDownloadCts = new CancellationTokenSource();
        var ct = _updateDownloadCts.Token;

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (p.Stage == UpdateDownloadStage.Verifying)
                {
                    _updateProgressShortStatus = "Verifying...";
                    UpdateNotifProgressLabel.Text = "Verifying SHA-256 checksum...";
                    UpdateNotifProgressBar.IsIndeterminate = true;
                    UpdateNotifProgressPercent.Text = "100%";
                    UpdateNotifProgressDetail.Text = "Checking installer integrity...";
                }
                else if (p.Stage == UpdateDownloadStage.Ready)
                {
                    _updateProgressShortStatus = "Installing...";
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
                        _updateProgressShortStatus = $"{pct:F0}%";
                        UpdateNotifProgressBar.IsIndeterminate = false;
                        UpdateNotifProgressBar.Value = pct;
                        UpdateNotifProgressPercent.Text = $"{pct:F0}%";
                        UpdateNotifProgressDetail.Text =
                            $"{AppUpdateService.FormatBytes(p.BytesReceived)} of {AppUpdateService.FormatBytes(p.TotalBytes!.Value)}";
                    }
                    else
                    {
                        _updateProgressShortStatus = AppUpdateService.FormatBytes(p.BytesReceived);
                        UpdateNotifProgressBar.IsIndeterminate = true;
                        UpdateNotifProgressPercent.Text = string.Empty;
                        UpdateNotifProgressDetail.Text = $"{AppUpdateService.FormatBytes(p.BytesReceived)} downloaded";
                    }
                }

                UpdateTitleBarUpdateControls(reanchorFlyoutIfOpen: false);
            });
        });

        try
        {
            var installerPath = await AppUpdateService.Shared
                .DownloadAndVerifyInstallerAsync(update, progress, ct);

            _readyInstallerPath = installerPath;
            _isUpdateDownloading = false;
            _updateProgressShortStatus = string.Empty;
            UpdateNotifCancelBtn.Visibility = Visibility.Collapsed;
            UpdateNotifDismissBtn.IsEnabled = true;
            UpdateTitleBarUpdateControls(reanchorFlyoutIfOpen: false);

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
                UpdateTitleBarUpdateControls(reanchorFlyoutIfOpen: false);
                ShowUpdateFlyout(userInitiated: false, deferForLayout: false);
            }
        }
        catch (OperationCanceledException)
        {
            _isUpdateDownloading = false;
            _updateProgressShortStatus = string.Empty;
            UpdateNotifProgressPanel.Visibility = Visibility.Collapsed;
            UpdateNotifNotesBorder.Visibility = Visibility.Visible;
            UpdateNotifDownloadBtn.Visibility = Visibility.Visible;
            UpdateNotifDownloadBtn.IsEnabled = true;
            UpdateNotifDownloadBtnText.Text = "Download & update";
            UpdateNotifDetailsBtn.Visibility = Visibility.Visible;
            UpdateNotifCancelBtn.Visibility = Visibility.Collapsed;
            UpdateNotifDismissBtn.IsEnabled = true;
            UpdateTitleBarUpdateControls(reanchorFlyoutIfOpen: false);
        }
        catch (Exception ex)
        {
            _isUpdateDownloading = false;
            _updateProgressShortStatus = string.Empty;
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
            UpdateTitleBarUpdateControls(reanchorFlyoutIfOpen: false);
            if (!UpdateNotificationFlyout.IsOpen)
                ShowUpdateFlyout(userInitiated: false, deferForLayout: false);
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

        HideUpdateNotification();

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
            App.SetAvailableUpdate(null);
            HideUpdateNotification();
            return;
        }

        if (!string.IsNullOrWhiteSpace(downloadedPath) && File.Exists(downloadedPath))
        {
            _readyInstallerPath = downloadedPath;
            var launched = await ApplyDownloadedUpdateAsync(downloadedPath);
            if (!launched)
            {
                SyncAvailableUpdateState(update, autoShowFlyout: false);
                _readyInstallerPath = downloadedPath;
                UpdateNotifDownloadBtnText.Text = "Install & restart";
                UpdateTitleBarUpdateControls(reanchorFlyoutIfOpen: false);
                ShowUpdateFlyout(userInitiated: true, deferForLayout: false);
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
