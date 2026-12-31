using System.Reflection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinPdf.App.Services;
using WinPdf.Core.Models;
using WinPdf.Core.Services;

namespace WinPdf.App.Views;

public sealed partial class SettingsTabView : UserControl
{
    private bool _loading;
    private bool _checkingUpdates;
    private AppUpdateInfo? _detectedUpdate;

    public SettingsTabView()
    {
        InitializeComponent();
        SystemEffectsService.AttachComboBox(AppThemeCombo);
        SystemEffectsService.AttachComboBox(BackdropCombo);
        SystemEffectsService.AttachComboBox(AnimationsCombo);
        SystemEffectsService.AttachComboBox(DefaultReadingThemeCombo);
        SystemEffectsService.AttachComboBox(DefaultLayoutCombo);
        SystemEffectsService.AttachComboBox(DefaultZoomCombo);
        SystemEffectsService.AttachComboBox(WheelZoomStepCombo);
        SystemEffectsService.AttachComboBox(DefaultEraserModeCombo);
        SystemEffectsService.AttachComboBox(DefaultFontSizeCombo);
        SystemEffectsService.AttachComboBox(TabSleepTimeoutCombo);
        SystemEffectsService.AttachComboBox(MemoryThresholdCombo);
        SystemEffectsService.AttachComboBox(EfficiencyModeCombo);
        SystemEffectsService.AttachComboBox(ExternalPdfOpenBehaviorCombo);
        SystemEffectsService.AttachComboBox(UpdateCheckTriggerCombo);
        Loaded += (_, _) =>
        {
            var iconFile = Path.Combine(AppContext.BaseDirectory, "Assets", "winpdf-256.png");
            if (AppAboutIcon is not null && File.Exists(iconFile))
                AppAboutIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(iconFile));
            if (AppVersionText is not null)
                AppVersionText.Text = GetAppVersionDisplay();
            Refresh();
            UpdateLibrariesColumns(SettingsContainerGrid.ActualWidth > 0 ? SettingsContainerGrid.ActualWidth : 760.0);
        };
        SystemEffectsService.PreferencesChanged += OnSystemPreferencesChanged;
        App.AvailableUpdateChanged += OnAvailableUpdateChanged;
        Unloaded += (_, _) =>
        {
            SystemEffectsService.PreferencesChanged -= OnSystemPreferencesChanged;
            App.AvailableUpdateChanged -= OnAvailableUpdateChanged;
        };
        RightTapped += SettingsTabView_RightTapped;
    }

    private void SettingsTabView_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        if (e.Handled) return;
        var mf = ContextMenuBuilder.BuildSettingsMenu(
            openSettingsFolder: () =>
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPDF");
                Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
            },
            resetDefaults: () =>
            {
                AppSettingsStore.Save(new AppSettings());
                Refresh();
            });
        mf.ShowAt(this, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(this) });
        e.Handled = true;
    }

    public event Action? HistoryCleared;

    private void OnSystemPreferencesChanged()
    {
        DispatcherQueue.TryEnqueue(UpdateSystemStatusHints);
    }

    private void SettingsScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var padX = e.NewSize.Width < 560 ? 16.0 : 28.0;
        SettingsContainerGrid.Margin = new Thickness(padX, 24, padX, 44);
        var containerW = Math.Clamp(e.NewSize.Width - padX * 2, 280.0, 760.0);
        SettingsContainerGrid.Width = containerW;
        UpdateLibrariesColumns(containerW);
    }

    private void SettingsExpander_Expanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        void ScrollIntoView()
        {
            if (SettingsScroll is null) return;
            sender.UpdateLayout();
            var transform = sender.TransformToVisual(SettingsScroll);
            var topLeft = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
            var cardBottom = topLeft.Y + sender.ActualHeight;
            var viewportH = SettingsScroll.ViewportHeight;
            if (viewportH <= 0) return;

            var bottomPadding = 24.0;
            var targetOffset = SettingsScroll.VerticalOffset;
            if (cardBottom > viewportH - bottomPadding)
            {
                var overflow = cardBottom - (viewportH - bottomPadding);
                // Keep the header visible at the top if the expanded card is taller than the viewport
                var maxShiftToKeepHeader = Math.Max(0.0, topLeft.Y - 16.0);
                targetOffset += Math.Min(overflow, maxShiftToKeepHeader);
            }
            else if (topLeft.Y < 0)
            {
                targetOffset += topLeft.Y - 16.0;
            }
            else
            {
                return;
            }

            var clamped = Math.Clamp(targetOffset, 0.0, SettingsScroll.ScrollableHeight);
            SettingsScroll.ChangeView(null, clamped, null, disableAnimation: !SystemEffectsService.EffectiveAnimationsEnabled);
        }

        // Wait for the Expander content layout pass to finish before measuring its height.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ScrollIntoView);
    }

    private static string GetAppVersionDisplay() =>
        PdfMetadataHelper.GetAppVersionDisplay(typeof(SettingsTabView).Assembly);

    private void UpdateLibrariesColumns(double width)
    {
        if (LibrariesGrid is null) return;
        var cols = width >= 660 ? 3 : width >= 430 ? 2 : 1;
        LibCol1.Width = cols >= 2 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        LibCol2.Width = cols >= 3 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

        FrameworkElement[] items =
        [
            LibItem0, LibItem1, LibItem2, LibItem3, LibItem4,
            LibItem5, LibItem6, LibItem7, LibItem8, LibItem9
        ];

        for (var i = 0; i < items.Length; i++)
        {
            Grid.SetRow(items[i], i / cols);
            Grid.SetColumn(items[i], i % cols);
        }
    }

    public void Refresh()
    {
        _loading = true;
        try
        {
            var s = AppSettingsStore.Current;
            AppThemeCombo.SelectedIndex = (int)s.AppTheme;
            BackdropCombo.SelectedIndex = (int)s.Backdrop;
            AnimationsCombo.SelectedIndex = (int)s.Animations;
            DefaultReadingThemeCombo.SelectedIndex = Math.Clamp((int)s.DefaultReadingTheme, 0, 2);
            DefaultLayoutCombo.SelectedIndex = (int)s.DefaultLayoutMode;
            DefaultZoomCombo.SelectedIndex = (int)s.DefaultZoom;
            DefaultVerticalSwitch.IsOn = s.DefaultVerticalScrolling;
            DefaultNavPaneOpenSwitch.IsOn = s.DefaultNavPaneOpen;
            NavPaneWidthText.Text = $"{Math.Round(s.NavigationPaneWidth)} px (updated when tabs or windows close)";
            DefaultHideAnnotationsSwitch.IsOn = s.DefaultHideAnnotations;
            DefaultHighlightFormsSwitch.IsOn = s.DefaultHighlightFormFields;
            WheelZoomStepCombo.SelectedIndex = s.WheelZoomStep <= 0.11f ? 0 : s.WheelZoomStep >= 0.19f ? 2 : 1;
            DefaultEraserModeCombo.SelectedIndex = Math.Clamp(s.DefaultEraserMode, 0, 1);
            DefaultEraserBrushSlider.Value = Math.Clamp(s.DefaultEraserBrushSize, 6, 48);
            DefaultEraserBrushLabel.Text = $"{Math.Round(DefaultEraserBrushSlider.Value)} px";
            DefaultAuthorBox.Text = s.DefaultAnnotationAuthor ?? Environment.UserName;
            DefaultPdfAuthorBox.Text = s.DefaultPdfAuthor ?? Environment.UserName;
            DefaultFontSizeCombo.SelectedIndex = Math.Round(s.DefaultFontSize) switch
            {
                <= 10 => 0,
                <= 12 => 1,
                <= 13 => 2,
                <= 14 => 3,
                <= 16 => 4,
                <= 18 => 5,
                _ => 6
            };
            TabSleepTimeoutCombo.SelectedIndex = s.BackgroundTabSleepSeconds switch
            {
                <= 30 => 0,
                <= 60 => 1,
                <= 120 => 2,
                _ => 3
            };
            MemoryThresholdCombo.SelectedIndex = s.MemoryPressureThresholdMb switch
            {
                <= 256 => 0,
                <= 512 => 1,
                <= 768 => 2,
                <= 1024 => 3,
                _ => 4
            };
            OpenFolderAfterBatchSwitch.IsOn = s.OpenFolderAfterBatch;
            EfficiencyModeCombo.SelectedIndex = (int)s.EfficiencyMode;
            AutoSleepTabsSwitch.IsOn = s.AutoSleepBackgroundTabs;
            SuspendMinimizedSwitch.IsOn = s.SuspendWhenMinimized;
            IsolateTabsSwitch.IsOn = s.IsolateTabs;
            ExternalPdfOpenBehaviorCombo.SelectedIndex = Math.Clamp((int)s.ExternalPdfOpenBehavior, 0, 2);
            if (CheckUpdatesOnLaunchSwitch is not null)
                CheckUpdatesOnLaunchSwitch.IsOn = s.CheckForUpdatesOnLaunch;
            if (UpdateCheckTriggerCombo is not null)
                UpdateCheckTriggerCombo.SelectedIndex = Math.Clamp((int)s.UpdateCheckTrigger, 0, 1);
            if (UpdateIntervalDaysBox is not null)
                UpdateIntervalDaysBox.Value = AppUpdateService.ClampIntervalDays(s.UpdateCheckIntervalDays);

            UpdateSystemStatusHints();
            UpdateStorageStats();
            UpdateDefaultAppUi();
            UpdateUpdatesUi();
            UpdatePerformanceStats(App.ActiveWindows.Sum(w => w.SleepingTabCount));
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateSystemStatusHints()
    {
        if (SystemEffectsService.IsEnergySaverActive)
        {
            BackdropSubtitleText.Text = "Windows Battery Saver is On — Mica and transparency effects are paused";
        }
        else
        {
            BackdropSubtitleText.Text = SystemEffectsService.SystemTransparencyEnabled
                ? "Mica and Acrylic follow Windows Transparency effects (currently On)"
                : "Windows Transparency effects are Off in Windows Settings — solid background active";
        }

        if (SystemEffectsService.IsEnergySaverActive && AppSettingsStore.Current.Animations == AnimationPreference.System)
        {
            AnimationsSubtitleText.Text = "Paused while Windows Battery Saver is On";
        }
        else
        {
            AnimationsSubtitleText.Text = SystemEffectsService.SystemAnimationsEnabled
                ? "Windows Animation effects are currently On"
                : "Windows Animation effects are currently Off in Windows Settings";
        }
    }

    private void UpdateStorageStats()
    {
        var recentCount = RecentFilesStore.Load().Count;
        HistoryCountText.Text = recentCount == 1 ? "1 recent file recorded" : $"{recentCount} recent files recorded";

        var bytes = PdfCreatorService.GetDraftCacheSizeBytes();
        CacheSizeText.Text = bytes >= 1024 * 1024
            ? $"{bytes / (1024.0 * 1024.0):F2} MB used in temporary cache"
            : $"{Math.Max(0, bytes / 1024.0):F1} KB used in temporary cache";
    }

    private void AppThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || AppThemeCombo.SelectedIndex < 0) return;
        AppSettingsStore.Current.AppTheme = (AppThemePreference)AppThemeCombo.SelectedIndex;
        AppSettingsStore.Save();
    }

    private void BackdropCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || BackdropCombo.SelectedIndex < 0) return;
        AppSettingsStore.Current.Backdrop = (WindowBackdropPreference)BackdropCombo.SelectedIndex;
        AppSettingsStore.Save();
    }

    private void AnimationsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || AnimationsCombo.SelectedIndex < 0) return;
        AppSettingsStore.Current.Animations = (AnimationPreference)AnimationsCombo.SelectedIndex;
        AppSettingsStore.Save();
    }

    private void DefaultReadingThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DefaultReadingThemeCombo.SelectedIndex < 0) return;
        AppSettingsStore.Current.DefaultReadingTheme = (ReadingTheme)DefaultReadingThemeCombo.SelectedIndex;
        AppSettingsStore.Save();
    }

    private void DefaultLayoutCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DefaultLayoutCombo.SelectedIndex < 0) return;
        AppSettingsStore.Current.DefaultLayoutMode = (PageLayoutMode)DefaultLayoutCombo.SelectedIndex;
        AppSettingsStore.Save();
    }

    private void DefaultZoomCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DefaultZoomCombo.SelectedIndex < 0) return;
        AppSettingsStore.Current.DefaultZoom = (DefaultZoomPreference)DefaultZoomCombo.SelectedIndex;
        AppSettingsStore.Save();
    }

    private void DefaultVerticalSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettingsStore.Current.DefaultVerticalScrolling = DefaultVerticalSwitch.IsOn;
        AppSettingsStore.Save();
    }

    private void DefaultNavPaneOpenSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettingsStore.Current.DefaultNavPaneOpen = DefaultNavPaneOpenSwitch.IsOn;
        AppSettingsStore.Save();
    }

    private void ResetNavPaneWidth_Click(object sender, RoutedEventArgs e)
    {
        AppSettingsStore.Current.NavigationPaneWidth = 244.0;
        AppSettingsStore.Save();
        NavPaneWidthText.Text = "244 px (updated when tabs or windows close)";
    }

    private void DefaultHideAnnotationsSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettingsStore.Current.DefaultHideAnnotations = DefaultHideAnnotationsSwitch.IsOn;
        AppSettingsStore.Save();
    }

    private void DefaultHighlightFormsSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettingsStore.Current.DefaultHighlightFormFields = DefaultHighlightFormsSwitch.IsOn;
        AppSettingsStore.Save();
    }

    private void WheelZoomStepCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || WheelZoomStepCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (float.TryParse(tag, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var val))
        {
            AppSettingsStore.Current.WheelZoomStep = val;
            AppSettingsStore.Save();
        }
    }

    private void DefaultEraserModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DefaultEraserModeCombo.SelectedIndex < 0) return;
        AppSettingsStore.Current.DefaultEraserMode = DefaultEraserModeCombo.SelectedIndex;
        AppSettingsStore.Save();
    }

    private void DefaultEraserBrushSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (DefaultEraserBrushLabel is not null)
            DefaultEraserBrushLabel.Text = $"{Math.Round(e.NewValue)} px";
        if (_loading) return;
        AppSettingsStore.Current.DefaultEraserBrushSize = e.NewValue;
        AppSettingsStore.Save();
    }

    private void DefaultAuthorBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var val = DefaultAuthorBox.Text.Trim();
        AppSettingsStore.Current.DefaultAnnotationAuthor = string.IsNullOrEmpty(val) ? Environment.UserName : val;
        AppSettingsStore.Save();
    }

    private void SaveDefaultPdfAuthor()
    {
        if (_loading) return;
        AppSettingsStore.Current.DefaultPdfAuthor = DefaultPdfAuthorBox.Text.Trim();
        AppSettingsStore.Save();
    }

    private void DefaultPdfAuthorBox_LostFocus(object sender, RoutedEventArgs e) => SaveDefaultPdfAuthor();

    private void DefaultPdfAuthorBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            SaveDefaultPdfAuthor();
        }
    }

    private void DefaultFontSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DefaultFontSizeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (double.TryParse(tag, out var val))
        {
            AppSettingsStore.Current.DefaultFontSize = val;
            AppSettingsStore.Save();
        }
    }

    private void TabSleepTimeoutCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TabSleepTimeoutCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (int.TryParse(tag, out var val))
        {
            AppSettingsStore.Current.BackgroundTabSleepSeconds = val;
            AppSettingsStore.Save();
        }
    }

    private void MemoryThresholdCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || MemoryThresholdCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (int.TryParse(tag, out var val))
        {
            AppSettingsStore.Current.MemoryPressureThresholdMb = val;
            AppSettingsStore.Save();
        }
    }

    private void OpenFolderAfterBatchSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettingsStore.Current.OpenFolderAfterBatch = OpenFolderAfterBatchSwitch.IsOn;
        AppSettingsStore.Save();
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        RecentFilesStore.Clear();
        UpdateStorageStats();
        HistoryCleared?.Invoke();
    }

    private void UpdateDefaultAppUi()
    {
        if (DefaultPdfStatusText is null) return;
        var isDefault = DefaultAppService.IsDefaultPdfViewer();
        DefaultPdfStatusText.Text = isDefault
            ? "WinPDF is currently your default PDF viewer"
            : "WinPDF is not set as your default PDF viewer";
        SetDefaultPdfButton.Content = isDefault ? "Change" : "Set as default";

        if (ExplorerThumbnailsSwitch is not null)
        {
            var prevLoading = _loading;
            _loading = true;
            try
            {
                ExplorerThumbnailsSwitch.IsEnabled = DefaultAppService.IsExplorerThumbnailAvailable;
                ExplorerThumbnailsSwitch.IsOn = DefaultAppService.IsExplorerThumbnailEnabled();
                if (!DefaultAppService.IsExplorerThumbnailAvailable)
                {
                    ExplorerThumbnailsStatusText.Text = "Shell extension DLL (WinPdf.ShellExt.comhost.dll) is not present in the install folder";
                }
                else
                {
                    ExplorerThumbnailsStatusText.Text = ExplorerThumbnailsSwitch.IsOn
                        ? "Enabled — File Explorer displays page 1 previews with a small WinPDF badge"
                        : "Show page 1 preview with a small WinPDF icon in the bottom-right corner";
                }
            }
            finally
            {
                _loading = prevLoading;
            }
        }
    }

    private void SetDefaultPdf_Click(object sender, RoutedEventArgs e)
    {
        DefaultAppService.ShowDefaultPdfDialog();
        UpdateDefaultAppUi();
    }

    private void ExplorerThumbnailsSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var enable = ExplorerThumbnailsSwitch.IsOn;
        if (!DefaultAppService.SetExplorerThumbnailEnabled(enable, out var err))
        {
            ExplorerThumbnailsStatusText.Text = $"Could not update thumbnail preview: {err}";
            var prevLoading = _loading;
            _loading = true;
            ExplorerThumbnailsSwitch.IsOn = !enable;
            _loading = prevLoading;
            return;
        }
        UpdateDefaultAppUi();
    }

    public void UpdatePerformanceStats(int sleepingTabs)
    {
        if (LivePerformanceStatsText is null) return;
        var mode = PowerEfficiencyService.CurrentMode;
        var reason = string.IsNullOrWhiteSpace(PowerEfficiencyService.CurrentReason)
            ? string.Empty
            : $" ({PowerEfficiencyService.CurrentReason})";
        var ramMb = PowerEfficiencyService.LastWorkingSetBytes / (1024.0 * 1024.0);
        LivePerformanceStatsText.Text = $"Mode: {mode}{reason} · RAM: {ramMb:F0} MB · Sleeping tabs: {sleepingTabs}";
    }

    private void EfficiencyModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || EfficiencyModeCombo.SelectedIndex < 0) return;
        AppSettingsStore.Current.EfficiencyMode = (EfficiencyModePreference)EfficiencyModeCombo.SelectedIndex;
        AppSettingsStore.Save();
        PowerEfficiencyService.EvaluateNow("Settings changed");
        UpdatePerformanceStats(App.ActiveWindows.Sum(w => w.SleepingTabCount));
    }

    private void AutoSleepTabsSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettingsStore.Current.AutoSleepBackgroundTabs = AutoSleepTabsSwitch.IsOn;
        AppSettingsStore.Save();
    }

    private void SuspendMinimizedSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettingsStore.Current.SuspendWhenMinimized = SuspendMinimizedSwitch.IsOn;
        AppSettingsStore.Save();
    }

    private void IsolateTabsSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettingsStore.Current.IsolateTabs = IsolateTabsSwitch.IsOn;
        AppSettingsStore.Save();
    }

    private void ExternalPdfOpenBehaviorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ExternalPdfOpenBehaviorCombo.SelectedIndex < 0) return;
        AppSettingsStore.Current.ExternalPdfOpenBehavior = (ExternalPdfOpenBehavior)ExternalPdfOpenBehaviorCombo.SelectedIndex;
        AppSettingsStore.Save();
    }

    private void TrimRam_Click(object sender, RoutedEventArgs e)
    {
        PowerEfficiencyService.TrimProcessWorkingSet();
        PowerEfficiencyService.EvaluateNow("Manual trim");
        UpdatePerformanceStats(App.ActiveWindows.Sum(w => w.SleepingTabCount));
    }

    private void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        PdfCreatorService.ClearUnusedDraftCache();
        UpdateStorageStats();
    }

    private void OnAvailableUpdateChanged(AppUpdateInfo? update)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _detectedUpdate = update;
            UpdateUpdatesUi();
        });
    }

    private void UpdateUpdatesUi()
    {
        var s = AppSettingsStore.Current;
        if (AutoUpdateScheduleHintText is not null)
            AutoUpdateScheduleHintText.Text = AppUpdateService.FormatNextCheckHint(s, DateTimeOffset.UtcNow);
        if (UpdateTriggerCard is not null)
            UpdateTriggerCard.Visibility = s.CheckForUpdatesOnLaunch ? Visibility.Visible : Visibility.Collapsed;
        if (UpdateIntervalCard is not null)
        {
            UpdateIntervalCard.Visibility =
                s.CheckForUpdatesOnLaunch && s.UpdateCheckTrigger == UpdateCheckTrigger.IntervalDays
                    ? Visibility.Visible
                    : Visibility.Collapsed;
        }

        if (UpdateStatusText is null) return;
        var update = _detectedUpdate ?? App.AvailableUpdate;
        if (update is not null)
        {
            _detectedUpdate = update;
            UpdateStatusText.Text = $"WinPDF v{update.VersionDisplay} is available (installed: {GetAppVersionDisplay()})";
            SettingsDownloadUpdateButton.Visibility = Visibility.Visible;
        }
        else if (!_checkingUpdates)
        {
            UpdateStatusText.Text = $"Installed version: {GetAppVersionDisplay()}";
            SettingsDownloadUpdateButton.Visibility = Visibility.Collapsed;
        }
    }

    private void CheckUpdatesOnLaunchSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettingsStore.Current.CheckForUpdatesOnLaunch = CheckUpdatesOnLaunchSwitch.IsOn;
        AppSettingsStore.Save();
        UpdateUpdatesUi();
    }

    private void UpdateCheckTriggerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || UpdateCheckTriggerCombo.SelectedIndex < 0) return;
        AppSettingsStore.Current.UpdateCheckTrigger = (UpdateCheckTrigger)UpdateCheckTriggerCombo.SelectedIndex;
        AppSettingsStore.Save();
        UpdateUpdatesUi();
    }

    private void UpdateIntervalDaysBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading) return;
        var raw = double.IsNaN(args.NewValue) ? 7 : (int)Math.Round(args.NewValue);
        var clamped = AppUpdateService.ClampIntervalDays(raw);
        if (Math.Abs(sender.Value - clamped) > 0.001)
            sender.Value = clamped;

        AppSettingsStore.Current.UpdateCheckIntervalDays = clamped;
        AppSettingsStore.Save();
        UpdateUpdatesUi();
    }

    private async void CheckForUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_checkingUpdates) return;
        _checkingUpdates = true;
        CheckForUpdatesButton.IsEnabled = false;
        UpdateCheckProgressRing.Visibility = Visibility.Visible;
        UpdateCheckProgressRing.IsActive = true;
        UpdateStatusText.Text = "Checking GitHub Releases...";

        try
        {
            var currentVersion = AppUpdateService.GetCurrentVersion(typeof(SettingsTabView).Assembly);
            var result = await Task.Run(() => AppUpdateService.Shared.CheckForUpdatesAsync(
                currentVersion: currentVersion,
                skippedVersion: null,
                respectSkippedVersion: false));

            switch (result.Status)
            {
                case UpdateCheckStatus.Offline:
                    UpdateStatusText.Text = "Offline — connect to the internet to check for updates.";
                    break;

                case UpdateCheckStatus.UpToDate:
                    AppSettingsStore.Current.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
                    AppSettingsStore.Save();
                    _detectedUpdate = null;
                    App.SetAvailableUpdate(null);
                    SettingsDownloadUpdateButton.Visibility = Visibility.Collapsed;
                    UpdateStatusText.Text = $"You're up to date ({GetAppVersionDisplay()}).";
                    UpdateUpdatesUi();
                    break;

                case UpdateCheckStatus.UpdateAvailable when result.Update is not null:
                    AppSettingsStore.Current.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
                    AppSettingsStore.Save();
                    _detectedUpdate = result.Update;
                    App.SetAvailableUpdate(result.Update);
                    SettingsDownloadUpdateButton.Visibility = Visibility.Visible;
                    UpdateStatusText.Text = $"WinPDF v{result.Update.VersionDisplay} is available (installed: {GetAppVersionDisplay()}).";
                    UpdateUpdatesUi();
                    var win = App.FindWindowForContent(this);
                    if (win is not null)
                        await win.ShowUpdateDialogAsync(result.Update);
                    break;

                default:
                    UpdateStatusText.Text = string.IsNullOrWhiteSpace(result.ErrorMessage)
                        ? "Could not check for updates right now."
                        : $"Could not check for updates: {result.ErrorMessage}";
                    break;
            }
        }
        catch
        {
            UpdateStatusText.Text = "Could not check for updates right now.";
        }
        finally
        {
            _checkingUpdates = false;
            UpdateCheckProgressRing.IsActive = false;
            UpdateCheckProgressRing.Visibility = Visibility.Collapsed;
            CheckForUpdatesButton.IsEnabled = true;
        }
    }

    private async void SettingsDownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        var update = _detectedUpdate ?? App.AvailableUpdate;
        if (update is null) return;

        var win = App.FindWindowForContent(this);
        if (win is not null)
            await win.ShowUpdateDialogAsync(update);
    }
}
