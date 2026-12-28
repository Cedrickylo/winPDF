using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinPdf.App.Services;
using WinPdf.Core.Models;
using WinPdf.Core.Services;

namespace WinPdf.App.Views;

public sealed partial class SettingsTabView : UserControl
{
    private bool _loading;

    public SettingsTabView()
    {
        InitializeComponent();
        SystemEffectsService.AttachComboBox(AppThemeCombo);
        SystemEffectsService.AttachComboBox(BackdropCombo);
        SystemEffectsService.AttachComboBox(AnimationsCombo);
        SystemEffectsService.AttachComboBox(DefaultReadingThemeCombo);
        SystemEffectsService.AttachComboBox(DefaultLayoutCombo);
        SystemEffectsService.AttachComboBox(DefaultZoomCombo);
        SystemEffectsService.AttachComboBox(EfficiencyModeCombo);
        Loaded += (_, _) => Refresh();
        SystemEffectsService.PreferencesChanged += OnSystemPreferencesChanged;
        Unloaded += (_, _) => SystemEffectsService.PreferencesChanged -= OnSystemPreferencesChanged;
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
        SettingsScroll.Padding = new Thickness(padX, 24, padX, 44);
        SettingsContainerGrid.Width = Math.Clamp(e.NewSize.Width - padX * 2, 280.0, 760.0);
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
            EfficiencyModeCombo.SelectedIndex = (int)s.EfficiencyMode;
            AutoSleepTabsSwitch.IsOn = s.AutoSleepBackgroundTabs;
            SuspendMinimizedSwitch.IsOn = s.SuspendWhenMinimized;

            UpdateSystemStatusHints();
            UpdateStorageStats();
            UpdateDefaultAppUi();
            UpdatePerformanceStats(App.ActiveWindows.Sum(w => w.SleepingTabCount));
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateSystemStatusHints()
    {
        BackdropSubtitleText.Text = SystemEffectsService.SystemTransparencyEnabled
            ? "Mica and Acrylic follow Windows Transparency effects (currently On)"
            : "Windows Transparency effects are Off in Windows Settings — solid background active";

        AnimationsSubtitleText.Text = SystemEffectsService.SystemAnimationsEnabled
            ? "Windows Animation effects are currently On"
            : "Windows Animation effects are currently Off in Windows Settings";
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
}
