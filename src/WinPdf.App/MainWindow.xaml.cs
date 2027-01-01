using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinPdf.App.Controls;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.App.Views;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;
using WinRT.Interop;

namespace WinPdf.App;

public sealed partial class MainWindow : Window
{
    private const int SW_MINIMIZE = 6;
    private const int SW_RESTORE = 9;
    private const double DefaultWindowWidthDip = 1360.0;
    private const double DefaultWindowHeightDip = 880.0;
    private const double DefaultMinWindowWidthDip = 560.0;
    private const double DefaultMinWindowHeightDip = 440.0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsZoomed(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT lpPoint);

    private readonly HomeTabViewModel _homeVm;
    private readonly HomeTabView _homeView;
    private readonly SettingsTabView _settingsView;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _fsHideTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _savePlacementTimer;
    private readonly HashSet<DocumentTabViewModel> _savingDocuments = [];
    private readonly SemaphoreSlim _dialogSemaphore = new(1, 1);

    private RectInt32? _lastRestoredBounds;
    private bool _lastNonMinimizedMaximized;
    private bool _isWindowPlacementInitialized;
    private bool _pendingInitialMaximize;

    private bool _isHomeSelected = true;
    private bool _isSettingsOpen;
    private int _pageTransitionVersion;
    private bool _suppressTabSelectionChanged;
    private TabViewItem? _lastSelectedDocTab;
    private bool _isCompactWindow;
    private bool _isSlideshowActive;
    private bool _wasFullScreenBeforeSlideshow;
    private bool _allowClose;
    private bool _closingPromptActive;
    private XamlRoot? _subscribedXamlRoot;
    private double _lastDpiScale = 1.0;
    private ScrollViewer? _tabListScrollViewer;
    private FrameworkElement? _tabScrollDecreaseButton;
    private FrameworkElement? _tabScrollIncreaseButton;
    private RectInt32[] _lastPassthroughRects = [];
    private bool _titleBarPassthroughUpdatePending;
    private uint? _titleBarDragPointerId;
    private FrameworkElement? _titleBarDragSource;
    private Windows.Foundation.Point _titleBarDragStartDip;
    private Windows.Foundation.Point _titleBarDragAnchorDip;
    private PointInt32 _titleBarDragStartWinPos;
    private POINT _titleBarDragStartCursorPos;
    private PointerDeviceType _titleBarDragDeviceType;
    private long _titleBarPressTickMs;
    private bool _titleBarDragActive;
    private FrameworkElement? _suppressedClickSource;
    private long _suppressedClickTickMs;

    public bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    public MainWindow(TabViewItem? initialTransferredTab = null, bool restoreMaximizedState = true)
    {
        InitializeComponent();
        App.RegisterWindow(this);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "winpdf.ico");
        if (File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragLayer);
        AttachTitleBarDragHandle(HomeTabButton);
        AttachTitleBarDragHandle(AddTabMenuButton);
        AttachTitleBarDragHandle(TitleBarUpdateButton);
        AttachTitleBarDragHandle(TitleBarSettingsButton);
        AttachTitleBarDragHandle(TitleBarMoreButton);
        RootLayout.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(TitleBarDragHandle_PointerMoved), handledEventsToo: true);
        RootLayout.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(TitleBarDragHandle_PointerReleased), handledEventsToo: true);
        RootLayout.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(TitleBarDragHandle_PointerCanceled), handledEventsToo: true);
        RootLayout.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(TitleBarDragHandle_PointerCaptureLost), handledEventsToo: true);
        HomeTabButton.SizeChanged += TitleBarControl_SizeChanged;
        AddTabMenuButton.SizeChanged += TitleBarControl_SizeChanged;
        TitleBarUpdateButton.SizeChanged += TitleBarControl_SizeChanged;
        TitleBarSettingsButton.SizeChanged += TitleBarControl_SizeChanged;
        TitleBarMoreButton.SizeChanged += TitleBarControl_SizeChanged;
        TitleBarActionsPanel.SizeChanged += TitleBarControl_SizeChanged;
        TitleBarDragRegion.SizeChanged += TitleBarControl_SizeChanged;
        ApplySystemThemeAndEffects();
        SystemEffectsService.PreferencesChanged += OnSystemPreferencesChanged;
        App.AvailableUpdateChanged += OnAppAvailableUpdateChanged;
        Activated += MainWindow_Activated;
        PowerEfficiencyService.ModeChanged += OnPowerModeChanged;
        PowerEfficiencyService.MonitorTick += OnPowerMonitorTick;

        _savePlacementTimer = DispatcherQueue.CreateTimer();
        _savePlacementTimer.Interval = TimeSpan.FromMilliseconds(500);
        _savePlacementTimer.IsRepeating = false;
        _savePlacementTimer.Tick += (_, _) => SaveWindowPlacement();

        _lastDpiScale = DisplayScaleHelper.GetScaleForWindow(this);
        ApplyInitialWindowPlacement(
            restoreSavedPlacement: initialTransferredTab is null,
            restoreMaximizedState: restoreMaximizedState,
            centerOnDisplay: initialTransferredTab is null);
        UpdateMinimumWindowSize();
        AppWindow.Changed += AppWindow_Changed;
        AppWindow.Closing += AppWindow_Closing;
        Closed += MainWindow_Closed;

        _fsHideTimer = DispatcherQueue.CreateTimer();
        _fsHideTimer.Interval = TimeSpan.FromMilliseconds(380);
        _fsHideTimer.IsRepeating = false;
        _fsHideTimer.Tick += (_, _) =>
        {
            if (IsFullScreen)
                SetFullScreenCaptionVisible(false);
        };

        _homeVm = new HomeTabViewModel();
        _homeView = new HomeTabView();
        _homeView.Attach(_homeVm);
        _homeView.OpenFileRequested += () => _ = PickAndOpenFilesAsync();
        _homeView.CreatePdfRequested += () => _ = ShowCreatePdfDialogAsync();
        _homeView.BatchToolRequested += ShowHomeBatchTools;
        _homeView.FillFormRequested += () => _ = PickAndFillFormAsync();
        _homeView.OrganizePagesRequested += () => _ = ShowHomeOrganizeLauncherAsync();
        _homeView.ConvertOcrRequested += () => ShowHomeBatchTools(BatchToolKind.PdfToWord);
        _homeView.OpenPathRequested += path => _ = OpenFileAsync(path);
        _homeView.OpenSettingsRequested += ShowSettingsView;
        _homeView.RecoverEntryRequested += id => _ = RecoverEntryByIdAsync(id);
        _homeView.RecoverAllRequested += () => _ = RecoverAllEntriesAsync();
        _homeView.DiscardRecoveryEntryRequested += id => _ = DiscardRecoveryEntryAsync(id);
        _homeView.DiscardAllRecoveryRequested += () => _ = DiscardAllRecoveryEntriesAsync();
        HomeViewHost.Children.Add(_homeView);

        _settingsView = new SettingsTabView();
        _settingsView.HistoryCleared += () => _homeVm.RefreshRecent();
        SettingsViewHost.Children.Add(_settingsView);

        if (initialTransferredTab is not null)
        {
            AttachTransferredTab(initialTransferredTab);
        }
        else
        {
            SelectHomeTab(animate: false);
        }

        RootLayout.Loaded += RootLayout_Loaded;

        _isWindowPlacementInitialized = true;
        if (_pendingInitialMaximize && AppWindow.Presenter is OverlappedPresenter initialOverlapped)
        {
            initialOverlapped.Maximize();
        }
    }

    private void RootLayout_Loaded(object sender, RoutedEventArgs e)
    {
        RootLayout.Loaded -= RootLayout_Loaded;
        if (RootLayout.XamlRoot is not null)
        {
            _subscribedXamlRoot = RootLayout.XamlRoot;
            _subscribedXamlRoot.Changed += XamlRoot_Changed;
            _lastDpiScale = DisplayScaleMath.NormalizeScale(_subscribedXamlRoot.RasterizationScale);
        }

        HookTabStripScrollVisuals();
        UpdateTitleBarLayout();
        UpdateMinimumWindowSize();

        RefreshHomeRecoveryList();
        if (!App.HasCheckedStartupRecovery)
        {
            App.HasCheckedStartupRecovery = true;
            _ = CheckStartupRecoveryAsync();
        }

        if (!App.HasCheckedForUpdates)
        {
            App.HasCheckedForUpdates = true;
            if (AppUpdateService.ShouldRunAutomaticCheck(AppSettingsStore.Current, DateTimeOffset.UtcNow))
            {
                _ = CheckForUpdatesOnLaunchAsync();
            }
        }
        else if (App.AvailableUpdate is not null)
        {
            SyncAvailableUpdateState(App.AvailableUpdate, autoShowFlyout: false);
        }
    }

    private void ApplyInitialWindowPlacement(bool restoreSavedPlacement, bool restoreMaximizedState, bool centerOnDisplay)
    {
        var settings = AppSettingsStore.Current;
        var hasSavedBounds = restoreSavedPlacement &&
            settings.WindowX.HasValue &&
            settings.WindowY.HasValue &&
            settings.WindowWidth is int savedW && savedW > 0 &&
            settings.WindowHeight is int savedH && savedH > 0;

        if (hasSavedBounds)
        {
            var savedRect = new RectInt32(
                settings.WindowX!.Value,
                settings.WindowY!.Value,
                settings.WindowWidth!.Value,
                settings.WindowHeight!.Value);

            var targetWorkArea = DisplayScaleHelper.GetWorkAreaForRect(savedRect);
            if (targetWorkArea.Width <= 0 || targetWorkArea.Height <= 0)
                targetWorkArea = DisplayScaleHelper.GetWorkAreaForWindow(this);

            var targetScale = targetWorkArea.Width > 0 && targetWorkArea.Height > 0
                ? DisplayScaleHelper.GetScaleForScreenPoint(
                    targetWorkArea.X + (targetWorkArea.Width / 2),
                    targetWorkArea.Y + (targetWorkArea.Height / 2))
                : DisplayScaleHelper.GetScaleForWindow(this);

            var (rx, ry, rw, rh) = DisplayScaleMath.ComputeRestoredWindowBounds(
                savedRect.X,
                savedRect.Y,
                savedRect.Width,
                savedRect.Height,
                DefaultMinWindowWidthDip,
                DefaultMinWindowHeightDip,
                targetWorkArea.X,
                targetWorkArea.Y,
                targetWorkArea.Width,
                targetWorkArea.Height,
                targetScale);

            var restoredRect = new RectInt32(rx, ry, rw, rh);
            AppWindow.MoveAndResize(restoredRect);
            _lastRestoredBounds = restoredRect;
            _lastNonMinimizedMaximized = restoreMaximizedState && settings.WindowMaximized;
            _pendingInitialMaximize = _lastNonMinimizedMaximized;
            _lastDpiScale = DisplayScaleHelper.GetScaleForWindow(this);
            return;
        }

        var scale = DisplayScaleHelper.GetScaleForWindow(this);
        var workArea = DisplayScaleHelper.GetWorkAreaForWindow(this);
        var (x, y, widthPx, heightPx) = DisplayScaleMath.ComputeInitialWindowBounds(
            DefaultWindowWidthDip,
            DefaultWindowHeightDip,
            DefaultMinWindowWidthDip,
            DefaultMinWindowHeightDip,
            workArea.X,
            workArea.Y,
            workArea.Width,
            workArea.Height,
            scale);

        if (centerOnDisplay && workArea.Width > 0 && workArea.Height > 0)
            AppWindow.MoveAndResize(new RectInt32(x, y, widthPx, heightPx));
        else
            AppWindow.Resize(new SizeInt32(widthPx, heightPx));

        var pos = AppWindow.Position;
        var sz = AppWindow.Size;
        if (sz.Width > 0 && sz.Height > 0)
            _lastRestoredBounds = new RectInt32(pos.X, pos.Y, sz.Width, sz.Height);

        _lastNonMinimizedMaximized = restoreSavedPlacement && restoreMaximizedState && settings.WindowMaximized;
        _pendingInitialMaximize = _lastNonMinimizedMaximized;
    }

    private void CaptureCurrentWindowPlacement()
    {
        if (!_isWindowPlacementInitialized || IsFullScreen || _isSlideshowActive)
            return;

        try
        {
            if (AppWindow.Presenter is not OverlappedPresenter op)
                return;

            var hWnd = WindowNative.GetWindowHandle(this);
            if (op.State == OverlappedPresenterState.Minimized || (hWnd != IntPtr.Zero && IsIconic(hWnd)))
                return;

            if (op.State == OverlappedPresenterState.Maximized || (hWnd != IntPtr.Zero && IsZoomed(hWnd)))
            {
                _lastNonMinimizedMaximized = true;

                if (_lastRestoredBounds is RectInt32 prev)
                {
                    var workArea = DisplayScaleHelper.GetWorkAreaForWindow(this);
                    if (workArea.Width > 0 && workArea.Height > 0)
                    {
                        var scale = DisplayScaleHelper.GetScaleForWindow(this);
                        var (ax, ay, aw, ah) = DisplayScaleMath.AlignRestoredBoundsToWorkArea(
                            prev.X,
                            prev.Y,
                            prev.Width,
                            prev.Height,
                            DefaultMinWindowWidthDip,
                            DefaultMinWindowHeightDip,
                            workArea.X,
                            workArea.Y,
                            workArea.Width,
                            workArea.Height,
                            scale);
                        _lastRestoredBounds = new RectInt32(ax, ay, aw, ah);
                    }
                }

                return;
            }

            if (op.State == OverlappedPresenterState.Restored)
            {
                var pos = AppWindow.Position;
                var sz = AppWindow.Size;
                if (sz.Width > 0 && sz.Height > 0 && pos.X > -30000 && pos.Y > -30000)
                {
                    _lastRestoredBounds = new RectInt32(pos.X, pos.Y, sz.Width, sz.Height);
                    _lastNonMinimizedMaximized = false;
                }
            }
        }
        catch
        {
        }
    }

    private void ScheduleSaveWindowPlacement()
    {
        if (!_isWindowPlacementInitialized)
            return;

        _savePlacementTimer.Stop();
        _savePlacementTimer.Start();
    }

    private void SaveWindowPlacement()
    {
        if (!_isWindowPlacementInitialized)
            return;

        CaptureCurrentWindowPlacement();

        if (_lastRestoredBounds is not RectInt32 bounds || bounds.Width <= 0 || bounds.Height <= 0)
            return;

        var s = AppSettingsStore.Current;
        if (s.WindowX == bounds.X &&
            s.WindowY == bounds.Y &&
            s.WindowWidth == bounds.Width &&
            s.WindowHeight == bounds.Height &&
            s.WindowMaximized == _lastNonMinimizedMaximized)
        {
            return;
        }

        s.WindowX = bounds.X;
        s.WindowY = bounds.Y;
        s.WindowWidth = bounds.Width;
        s.WindowHeight = bounds.Height;
        s.WindowMaximized = _lastNonMinimizedMaximized;
        AppSettingsStore.Save();
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        var newScale = DisplayScaleMath.NormalizeScale(sender.RasterizationScale);
        if (Math.Abs(newScale - _lastDpiScale) > 0.005)
        {
            _lastDpiScale = newScale;
            UpdateMinimumWindowSize();
            UpdateTitleBarLayout();
        }
    }

    private bool _isWindowActivated = true;

    public bool IsWindowActivated => _isWindowActivated;
    public DateTimeOffset LastActivatedUtc { get; private set; } = DateTimeOffset.UtcNow;
    public bool IsWindowMinimized => AppWindow.Presenter is OverlappedPresenter op && op.State == OverlappedPresenterState.Minimized;
    public bool HasOpenDocuments => MainTabView.TabItems
        .OfType<TabViewItem>()
        .Any(t => t.Tag is DocumentTabViewModel);

    public int SleepingTabCount => MainTabView.TabItems
        .OfType<TabViewItem>()
        .Count(t => t.Tag is DocumentTabViewModel vm && vm.IsSleeping);

    public void BringToForeground()
    {
        var hWnd = WindowNative.GetWindowHandle(this);
        if (hWnd != IntPtr.Zero)
        {
            if (IsWindowMinimized || IsIconic(hWnd))
                ShowWindow(hWnd, SW_RESTORE);
            SetForegroundWindow(hWnd);
        }
        Activate();
    }

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        _isWindowActivated = args.WindowActivationState != WindowActivationState.Deactivated;
        NotifyGlobalWindowActivity();
        if (_isWindowActivated)
        {
            LastActivatedUtc = DateTimeOffset.UtcNow;
            _homeView.UpdateDefaultPdfBanner();
            if (_isSettingsOpen)
                _settingsView.Refresh();
            if (!IsWindowMinimized)
                TryShowPendingUpdateNotification();
        }
    }

    private static void NotifyGlobalWindowActivity()
    {
        var wins = App.ActiveWindows;
        var anyActive = wins.Any(w => w.IsWindowActivated && !w.IsWindowMinimized);
        var allMinimized = wins.Count > 0 && wins.All(w => w.IsWindowMinimized);
        PowerEfficiencyService.UpdateWindowActivity(anyActive, allMinimized);
    }

    private void OnPowerModeChanged(AppPowerMode mode, string reason)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var throttleWorkers = mode != AppPowerMode.Normal || PowerEfficiencyService.IsEnergySaverActive;
            var activeTab = MainTabView.SelectedItem as TabViewItem;

            foreach (var tab in MainTabView.TabItems.OfType<TabViewItem>())
            {
                if (tab.Content is DocumentTabView docView)
                    docView.ApplyPowerMode();

                if (tab.Tag is DocumentTabViewModel vm && !vm.IsSleeping)
                {
                    var isBackgroundTab = tab != activeTab;
                    vm.Session.SetBackgroundPriority(throttleWorkers || isBackgroundTab);
                    if (throttleWorkers)
                        vm.Session.TrimWorkingSet();
                }
            }

            if (mode == AppPowerMode.Suspended)
            {
                SleepEligibleBackgroundTabs(forceAllInactive: true);
            }
            else if (mode == AppPowerMode.Efficiency || PowerEfficiencyService.IsEnergySaverActive)
            {
                SleepEligibleBackgroundTabs(forceAllInactive: false);
            }
        });
    }

    private void OnPowerMonitorTick()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            SleepEligibleBackgroundTabs(forceAllInactive: false);
            if (_isSettingsOpen)
                _settingsView.UpdatePerformanceStats(SleepingTabCount);
        });
    }

    private void SleepEligibleBackgroundTabs(bool forceAllInactive)
    {
        if (!AppSettingsStore.Current.AutoSleepBackgroundTabs && !forceAllInactive)
            return;

        var now = DateTimeOffset.UtcNow;
        var timeoutSec = PowerEfficiencyService.EffectiveTabSleepSeconds;
        var activeTab = MainTabView.SelectedItem as TabViewItem;
        var memThresholdBytes = Math.Clamp(AppSettingsStore.Current.MemoryPressureThresholdMb, 128, 8192) * 1024L * 1024L;
        var overMemoryBudget = PowerEfficiencyService.LastWorkingSetBytes >= memThresholdBytes;

        var candidates = MainTabView.TabItems
            .OfType<TabViewItem>()
            .Where(t => t != activeTab && t.Tag is DocumentTabViewModel vm && !vm.IsSleeping)
            .Select(t => (Tab: t, Vm: (DocumentTabViewModel)t.Tag!))
            .OrderBy(x => x.Vm.LastActiveUtc)
            .ToList();

        foreach (var (tab, vm) in candidates)
        {
            var idleSec = (now - vm.LastActiveUtc).TotalSeconds;
            if (!forceAllInactive && !overMemoryBudget && idleSec < timeoutSec)
                continue;

            var isBusy = _savingDocuments.Contains(vm);
            if (vm.Sleep(isSavingOrBusy: isBusy))
            {
                tab.Opacity = 0.72;
                ToolTipService.SetToolTip(tab, $"{vm.DisplayTitle} (Sleeping to save memory — click to wake)");
            }
        }
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange || args.DidPositionChange || args.DidSizeChange)
        {
            CaptureCurrentWindowPlacement();
            ScheduleSaveWindowPlacement();
            NotifyGlobalWindowActivity();
            var currentScale = DisplayScaleHelper.GetScaleForWindow(this);
            if (args.DidPresenterChange || Math.Abs(currentScale - _lastDpiScale) > 0.005)
            {
                _lastDpiScale = currentScale;
                UpdateMinimumWindowSize();
                UpdateTitleBarLayout();
            }
        }
    }

    private void UpdateTitleBarLayout()
    {
        if (TitleBarActionsPanel is null) return;

        var hideDragLayer = IsFullScreen || _isSlideshowActive;
        if (TitleBarDragLayer is not null)
            TitleBarDragLayer.Visibility = hideDragLayer ? Visibility.Collapsed : Visibility.Visible;

        if (IsFullScreen)
        {
            TitleBarActionsPanel.Margin = new Thickness(4, 4, 6, 4);
            ScheduleTitleBarPassthroughUpdate();
            return;
        }

        var scale = DisplayScaleHelper.GetScaleForWindow(this);
        var titleBar = AppWindow.TitleBar;
        var captionInsetPx = RootLayout.FlowDirection == FlowDirection.RightToLeft
            ? (titleBar?.LeftInset ?? 0)
            : (titleBar?.RightInset ?? 0);

        var captionInsetDip = captionInsetPx > 0
            ? DisplayScaleMath.PhysicalPixelsToDip(captionInsetPx, scale)
            : 138.0;

        TitleBarActionsPanel.Margin = new Thickness(4, 4, Math.Ceiling(captionInsetDip) + 4.0, 4);
        ScheduleTitleBarPassthroughUpdate();
    }

    private void HookTabStripScrollVisuals()
    {
        if (_tabListScrollViewer is null)
        {
            var tabListView = FindDescendantByName(MainTabView, "TabListView");
            if (tabListView is not null)
            {
                _tabListScrollViewer = FindDescendantByName(tabListView, "ScrollViewer") as ScrollViewer;
                if (_tabListScrollViewer is not null)
                {
                    _tabListScrollViewer.ViewChanged += TabListScrollViewer_ViewChanged;
                    _tabListScrollViewer.SizeChanged += TitleBarControl_SizeChanged;
                }
            }
        }

        _tabScrollDecreaseButton ??= FindDescendantByName(MainTabView, "ScrollDecreaseButton");
        _tabScrollIncreaseButton ??= FindDescendantByName(MainTabView, "ScrollIncreaseButton");
    }

    private void TabListScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
        => ScheduleTitleBarPassthroughUpdate();

    private void TitleBarControl_SizeChanged(object sender, SizeChangedEventArgs e)
        => ScheduleTitleBarPassthroughUpdate();

    private void MainTabView_TabItemsChanged(TabView sender, Windows.Foundation.Collections.IVectorChangedEventArgs args)
        => ScheduleTitleBarPassthroughUpdate();

    private void ScheduleTitleBarPassthroughUpdate()
    {
        if (_titleBarPassthroughUpdatePending) return;
        _titleBarPassthroughUpdatePending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _titleBarPassthroughUpdatePending = false;
            UpdateTitleBarPassthroughRegions();
        });
    }

    private void UpdateTitleBarPassthroughRegions()
    {
        if (RootLayout is null || RootLayout.XamlRoot is null) return;

        InputNonClientPointerSource nonClientInputSrc;
        try
        {
            nonClientInputSrc = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        }
        catch
        {
            return;
        }

        if (IsFullScreen || _isSlideshowActive)
        {
            if (_lastPassthroughRects.Length > 0)
            {
                nonClientInputSrc.ClearRegionRects(NonClientRegionKind.Passthrough);
                _lastPassthroughRects = [];
            }
            return;
        }

        HookTabStripScrollVisuals();

        var titleBarWidth = RootLayout.ActualWidth;
        var titleBarHeight = TitleBarDragLayer.ActualHeight > 0 ? TitleBarDragLayer.ActualHeight : 40.0;
        if (titleBarWidth <= 0 || titleBarHeight <= 0) return;

        var scale = DisplayScaleHelper.GetScaleForWindow(this);
        var rects = new List<RectInt32>(MainTabView.TabItems.Count + 5);

        void TryAddElement(FrameworkElement? element, double? clipLeft = null, double? clipRight = null)
        {
            if (element is null ||
                element.Visibility != Visibility.Visible ||
                element.ActualWidth <= 0 ||
                element.ActualHeight <= 0 ||
                element.Opacity <= 0)
            {
                return;
            }

            try
            {
                var bounds = element
                    .TransformToVisual(RootLayout)
                    .TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
                var px = DisplayScaleMath.ComputeTitleBarPassthroughRectPx(
                    bounds.X,
                    bounds.Y,
                    bounds.Width,
                    bounds.Height,
                    titleBarWidth,
                    titleBarHeight,
                    scale,
                    clipLeft,
                    clipRight);
                if (px is { } r)
                    rects.Add(new RectInt32(r.X, r.Y, r.Width, r.Height));
            }
            catch
            {
            }
        }

        // Interactive header/footer controls — margins and top strip above them remain draggable
        TryAddElement(HomeTabButton);
        TryAddElement(_tabScrollDecreaseButton);
        TryAddElement(_tabScrollIncreaseButton);
        TryAddElement(AddTabMenuButton);
        TryAddElement(TitleBarUpdateButton);
        TryAddElement(TitleBarSettingsButton);
        TryAddElement(TitleBarMoreButton);

        // Clip tab headers to the visible tab ScrollViewer viewport so scrolled-out tabs never block dragging
        double? tabClipLeft = null;
        double? tabClipRight = null;
        if (_tabListScrollViewer is not null &&
            _tabListScrollViewer.Visibility == Visibility.Visible &&
            _tabListScrollViewer.ActualWidth > 0)
        {
            try
            {
                var svBounds = _tabListScrollViewer
                    .TransformToVisual(RootLayout)
                    .TransformBounds(new Windows.Foundation.Rect(0, 0, _tabListScrollViewer.ActualWidth, _tabListScrollViewer.ActualHeight));
                tabClipLeft = svBounds.X;
                tabClipRight = svBounds.X + svBounds.Width;
            }
            catch
            {
            }
        }

        foreach (var tab in MainTabView.TabItems.OfType<TabViewItem>())
        {
            // Target the inner TabContainer when present so the strip above each tab remains draggable
            var target = FindDescendantByName(tab, "TabContainer") ?? tab;
            TryAddElement(target, tabClipLeft, tabClipRight);
        }

        var nextRects = rects.ToArray();
        if (nextRects.AsSpan().SequenceEqual(_lastPassthroughRects))
            return;

        _lastPassthroughRects = nextRects;
        nonClientInputSrc.SetRegionRects(NonClientRegionKind.Passthrough, nextRects);
    }

    private void AttachTitleBarDragHandle(FrameworkElement element)
    {
        element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(TitleBarDragHandle_PointerPressed), handledEventsToo: true);
    }

    private void TitleBarDragHandle_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsFullScreen || _isSlideshowActive || sender is not FrameworkElement element)
            return;

        var pt = e.GetCurrentPoint(RootLayout);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
            return;

        _suppressedClickSource = null;
        _titleBarDragPointerId = e.Pointer.PointerId;
        _titleBarDragSource = element;
        _titleBarDragStartDip = pt.Position;
        _titleBarDragAnchorDip = pt.Position;
        _titleBarDragDeviceType = e.Pointer.PointerDeviceType;
        _titleBarPressTickMs = Environment.TickCount64;
        _titleBarDragActive = false;
    }

    private void TitleBarDragHandle_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_titleBarDragPointerId != e.Pointer.PointerId || _titleBarDragSource is null)
            return;

        if (IsFullScreen || _isSlideshowActive)
        {
            EndTitleBarButtonDrag(e.Pointer);
            return;
        }

        var pt = e.GetCurrentPoint(RootLayout);
        var isContactHeld = _titleBarDragDeviceType == PointerDeviceType.Mouse
            ? pt.Properties.IsLeftButtonPressed
            : pt.IsInContact;
        if (!isContactHeld)
        {
            EndTitleBarButtonDrag(e.Pointer);
            return;
        }

        if (!_titleBarDragActive)
        {
            var dx = pt.Position.X - _titleBarDragStartDip.X;
            var dy = pt.Position.Y - _titleBarDragStartDip.Y;
            var isTouch = _titleBarDragDeviceType == PointerDeviceType.Touch;
            if (!DisplayScaleMath.HasExceededWindowDragThreshold(dx, dy, isTouch))
                return;

            _titleBarDragActive = true;
            _suppressedClickSource = _titleBarDragSource;
            _suppressedClickTickMs = Environment.TickCount64;
            if (AddTabFlyout.IsOpen)
                AddTabFlyout.Hide();
            if (TitleBarMoreFlyout.IsOpen)
                TitleBarMoreFlyout.Hide();
            if (UpdateNotificationFlyout.IsOpen)
                UpdateNotificationFlyout.Hide();

            // Capture on RootLayout so ButtonBase immediately loses capture and cancels its Click
            RootLayout.CapturePointer(e.Pointer);

            if (AppWindow.Presenter is OverlappedPresenter op && op.State == OverlappedPresenterState.Maximized)
            {
                var scale = DisplayScaleHelper.GetScaleForWindow(this);
                var ratio = RootLayout.ActualWidth > 1.0 ? pt.Position.X / RootLayout.ActualWidth : 0.5;
                var winPos = AppWindow.Position;
                int screenX;
                int screenY;
                if (_titleBarDragDeviceType == PointerDeviceType.Mouse && GetCursorPos(out var curPt))
                {
                    screenX = curPt.X;
                    screenY = curPt.Y;
                }
                else
                {
                    screenX = winPos.X + DisplayScaleMath.DipToPhysicalPixels(pt.Position.X, scale);
                    screenY = winPos.Y + DisplayScaleMath.DipToPhysicalPixels(pt.Position.Y, scale);
                }

                var dragOffsetYPx = DisplayScaleMath.DipToPhysicalPixels(Math.Clamp(pt.Position.Y, 6.0, 34.0), scale);
                op.Restore();

                var restoredSize = AppWindow.Size;
                var workArea = DisplayScaleHelper.GetWorkAreaForScreenPoint(screenX, screenY);
                var (rx, ry) = DisplayScaleMath.ComputeRestoredWindowPositionForDrag(
                    screenX,
                    screenY,
                    ratio,
                    restoredSize.Width,
                    dragOffsetYPx,
                    workArea.X,
                    workArea.Y,
                    workArea.Width,
                    workArea.Height);
                AppWindow.Move(new PointInt32(rx, ry));
                _titleBarDragStartWinPos = new PointInt32(rx, ry);
                _titleBarDragStartCursorPos = new POINT { X = screenX, Y = screenY };
                _titleBarDragAnchorDip = new Windows.Foundation.Point(
                    DisplayScaleMath.PhysicalPixelsToDip(screenX - rx, scale),
                    DisplayScaleMath.PhysicalPixelsToDip(screenY - ry, scale));
            }
            else
            {
                _titleBarDragStartWinPos = AppWindow.Position;
                if (_titleBarDragDeviceType == PointerDeviceType.Mouse)
                    GetCursorPos(out _titleBarDragStartCursorPos);
                _titleBarDragAnchorDip = _titleBarDragStartDip;
            }
        }

        if (_titleBarDragDeviceType == PointerDeviceType.Mouse && GetCursorPos(out var currentCursor))
        {
            var nextX = _titleBarDragStartWinPos.X + (currentCursor.X - _titleBarDragStartCursorPos.X);
            var nextY = _titleBarDragStartWinPos.Y + (currentCursor.Y - _titleBarDragStartCursorPos.Y);
            var pos = AppWindow.Position;
            if (nextX != pos.X || nextY != pos.Y)
                AppWindow.Move(new PointInt32(nextX, nextY));
        }
        else
        {
            var currentScale = DisplayScaleHelper.GetScaleForWindow(this);
            var deltaXPx = DisplayScaleMath.DipToPhysicalPixels(pt.Position.X - _titleBarDragAnchorDip.X, currentScale);
            var deltaYPx = DisplayScaleMath.DipToPhysicalPixels(pt.Position.Y - _titleBarDragAnchorDip.Y, currentScale);
            if (deltaXPx != 0 || deltaYPx != 0)
            {
                var pos = AppWindow.Position;
                AppWindow.Move(new PointInt32(pos.X + deltaXPx, pos.Y + deltaYPx));
            }
        }

        e.Handled = true;
    }

    private void TitleBarDragHandle_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_titleBarDragPointerId != e.Pointer.PointerId)
            return;

        var wasDragging = _titleBarDragActive;
        var isTouchLongHold = !wasDragging &&
            _titleBarDragDeviceType == PointerDeviceType.Touch &&
            DisplayScaleMath.IsTouchLongPress(Environment.TickCount64 - _titleBarPressTickMs) &&
            (ReferenceEquals(_titleBarDragSource, HomeTabButton) ||
             ReferenceEquals(_titleBarDragSource, TitleBarUpdateButton) ||
             ReferenceEquals(_titleBarDragSource, TitleBarSettingsButton));

        if (wasDragging || isTouchLongHold)
        {
            _suppressedClickSource = _titleBarDragSource;
            _suppressedClickTickMs = Environment.TickCount64;
        }

        if (wasDragging)
            e.Handled = true;

        EndTitleBarButtonDrag(e.Pointer);
    }

    private void TitleBarDragHandle_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_titleBarDragPointerId != e.Pointer.PointerId)
            return;

        if (_titleBarDragActive)
        {
            _suppressedClickSource = _titleBarDragSource;
            _suppressedClickTickMs = Environment.TickCount64;
        }

        EndTitleBarButtonDrag(e.Pointer);
    }

    private void TitleBarDragHandle_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_titleBarDragPointerId != e.Pointer.PointerId)
            return;

        // Ignore the button's own PointerCaptureLost when RootLayout steals capture to start the drag
        if (_titleBarDragActive && ReferenceEquals(e.OriginalSource, RootLayout))
        {
            _suppressedClickSource = _titleBarDragSource;
            _suppressedClickTickMs = Environment.TickCount64;
            EndTitleBarButtonDrag(e.Pointer);
        }
    }

    private void EndTitleBarButtonDrag(Pointer? pointer = null)
    {
        if (_titleBarDragActive && pointer is not null)
        {
            try
            {
                RootLayout.ReleasePointerCapture(pointer);
            }
            catch
            {
            }
        }

        _titleBarDragPointerId = null;
        _titleBarDragSource = null;
        _titleBarDragActive = false;
    }

    private bool ConsumeSuppressedTitleBarClick(FrameworkElement source)
    {
        if (ReferenceEquals(_suppressedClickSource, source) &&
            (Environment.TickCount64 - _suppressedClickTickMs) < 500)
        {
            _suppressedClickSource = null;
            return true;
        }

        if (ReferenceEquals(_titleBarDragSource, source) &&
            (_titleBarDragActive ||
             (_titleBarDragDeviceType == PointerDeviceType.Touch &&
              DisplayScaleMath.IsTouchLongPress(Environment.TickCount64 - _titleBarPressTickMs) &&
              (ReferenceEquals(source, HomeTabButton) ||
               ReferenceEquals(source, TitleBarUpdateButton) ||
               ReferenceEquals(source, TitleBarSettingsButton)))))
        {
            _suppressedClickSource = null;
            return true;
        }

        return false;
    }

    internal IEnumerable<string> GetActiveRecoveryIds()
    {
        foreach (var tab in MainTabView.TabItems.OfType<TabViewItem>())
        {
            if (tab.Tag is DocumentTabViewModel vm)
                yield return vm.RecoveryId;
        }
    }

    internal void FlushAllRecoverySnapshots()
    {
        foreach (var tab in MainTabView.TabItems.OfType<TabViewItem>())
        {
            if (tab.Tag is DocumentTabViewModel vm)
                vm.FlushRecoverySnapshotSync();
        }
    }

    private void RefreshHomeRecoveryList()
    {
        _homeVm.RefreshRecoveryEntries(App.GetAllActiveRecoveryIds());
    }

    private void OnSystemPreferencesChanged()
    {
        DispatcherQueue.TryEnqueue(ApplySystemThemeAndEffects);
    }

    private void ApplySystemThemeAndEffects()
    {
        SystemEffectsService.ApplyToWindow(this, RootLayout, BackdropFallbackLayer);
        SystemEffectsService.ApplyToFlyout(AddTabFlyout);
        SystemEffectsService.ApplyToFlyout(TitleBarMoreFlyout);
        ApplyUpdateFlyoutBackdrop();
        SystemEffectsService.ApplyToFloatingSurface(FullScreenCaptionOverlay);

        FsOverlayOpacityTrans.Duration = SystemEffectsService.TransitionDuration(180);
        FsOverlaySlideTrans.Duration = SystemEffectsService.TransitionDuration(200);
        SlideshowOverlay.RefreshAnimationSettings();
    }

    private void RootLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 740.0;
        if (compact != _isCompactWindow)
        {
            _isCompactWindow = compact;
            HomeTabText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            HomeTabButton.Padding = compact ? new Thickness(10, 0, 10, 0) : new Thickness(12, 0, 12, 0);

            // Narrow document tabs cleanly on small screens so tab strip doesn't collapse to tiny arrows
            foreach (var tab in MainTabView.TabItems.OfType<TabViewItem>())
            {
                tab.MinWidth = compact ? 104 : 176;
                tab.MaxWidth = compact ? 168 : 240;
            }

            UpdateTitleBarUpdateControls(reanchorFlyoutIfOpen: true);
        }

        ScheduleTitleBarPassthroughUpdate();
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            SaveWindowPlacement();
            return;
        }

        var allTabs = MainTabView.TabItems.OfType<TabViewItem>().ToList();
        var unsavedTabs = allTabs
            .Where(t => t.Tag is DocumentTabViewModel vm && vm.HasUnsavedChanges)
            .ToList();

        if (unsavedTabs.Count == 0)
        {
            SaveWindowPlacement();
            foreach (var tab in allTabs)
            {
                if (tab.Tag is DocumentTabViewModel vm)
                    vm.DiscardRecoveryOnDispose = true;
            }
            return;
        }

        args.Cancel = true;
        if (_closingPromptActive) return;
        _closingPromptActive = true;
        try
        {
            if (_isSlideshowActive) ExitSlideshow();

            foreach (var tab in unsavedTabs)
            {
                MainTabView.SelectedItem = tab;
                SelectDocumentTabVisual();
                var canClose = await ConfirmCloseTabIfDirtyAsync(tab);
                if (!canClose) return;
            }

            foreach (var tab in MainTabView.TabItems.OfType<TabViewItem>())
            {
                if (tab.Tag is DocumentTabViewModel vm)
                    vm.DiscardRecoveryOnDispose = true;
            }

            SaveWindowPlacement();
            _allowClose = true;
            Close();
        }
        finally
        {
            _closingPromptActive = false;
        }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _pageTransitionVersion++;
        _savePlacementTimer.Stop();
        SaveWindowPlacement();

        SystemEffectsService.PreferencesChanged -= OnSystemPreferencesChanged;
        App.AvailableUpdateChanged -= OnAppAvailableUpdateChanged;
        Activated -= MainWindow_Activated;
        PowerEfficiencyService.ModeChanged -= OnPowerModeChanged;
        PowerEfficiencyService.MonitorTick -= OnPowerMonitorTick;
        AppWindow.Changed -= AppWindow_Changed;
        if (_subscribedXamlRoot is not null)
        {
            _subscribedXamlRoot.Changed -= XamlRoot_Changed;
            _subscribedXamlRoot = null;
        }
        if (_tabListScrollViewer is not null)
        {
            _tabListScrollViewer.ViewChanged -= TabListScrollViewer_ViewChanged;
            _tabListScrollViewer.SizeChanged -= TitleBarControl_SizeChanged;
            _tabListScrollViewer = null;
        }

        _fsHideTimer.Stop();
        CancelActiveUpdateOperations();
        if (_isSlideshowActive) SlideshowOverlay.Stop();

        var activeTab = MainTabView.SelectedItem as TabViewItem;
        foreach (var item in MainTabView.TabItems.OfType<TabViewItem>().ToArray())
        {
            if (ReferenceEquals(item, activeTab)) continue;
            DisposeTabResources(item);
        }
        // Dispose the active tab last so its NavigationPaneWidth wins when the window closes.
        if (activeTab is not null)
            DisposeTabResources(activeTab);

        App.UnregisterWindow(this);
    }

    // Permanent Far-Left Home Tab + Inline Settings Overlay (no redundant Settings tab!)
    private void SelectHomeTab() => SelectHomeTab(animate: true);

    private void SelectHomeTab(bool animate)
    {
        var alreadyShowingHome = _isHomeSelected && !_isSettingsOpen &&
            OverlayPageSurface.Visibility == Visibility.Visible &&
            HomeViewHost.Visibility == Visibility.Visible;

        _isHomeSelected = true;
        _isSettingsOpen = false;
        MainTabView.SelectedIndex = -1;
        HomeTabButton.IsChecked = true;
        TitleBarSettingsButton.IsChecked = false;

        _homeVm.RefreshRecent();
        RefreshHomeRecoveryList();
        _homeView.Visibility = Visibility.Visible;
        SetTabContentPresenterVisible(false);
        TransitionOverlayPage(HomeViewHost, SettingsViewHost, animate && !alreadyShowingHome);
        Title = "WinPDF";
        UpdateMinimumWindowSize();
    }

    public void ShowHomeBatchTools(BatchToolKind tool)
    {
        foreach (var existing in MainTabView.TabItems.OfType<TabViewItem>())
        {
            if (existing.Content is BatchToolsView existingView)
            {
                existingView.SelectTool(tool);
                MainTabView.SelectedItem = existing;
                SelectDocumentTabVisual();
                return;
            }
        }

        var view = new BatchToolsView();
        view.SelectTool(tool);
        var tab = new TabViewItem
        {
            Header = "Batch Tools",
            IconSource = new FontIconSource { Glyph = "\uE8AB" },
            MinWidth = _isCompactWindow ? 104 : 176,
            MaxWidth = _isCompactWindow ? 168 : 240,
            Content = view,
            Tag = null
        };
        WireBatchTabEvents(tab, view);
        MainTabView.TabItems.Add(tab);
        MainTabView.SelectedItem = tab;
        _lastSelectedDocTab = tab;
        SelectDocumentTabVisual();
        Title = "Batch Tools — WinPDF";
    }

    private void TabItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not TabViewItem tab) return;
        var idx = MainTabView.TabItems.IndexOf(tab);
        if (idx < 0) return;

        var total = MainTabView.TabItems.Count;
        var docVm = tab.Tag as DocumentTabViewModel;
        var hasSavedFile = docVm is not null && !docVm.IsUnsavedDraft && File.Exists(docVm.ActiveFilePath);

        var mf = ContextMenuBuilder.BuildTabHeaderMenu(
            canCloseOthers: total > 1,
            canCloseRight: idx < total - 1,
            hasSavedFile: hasSavedFile,
            close: () => _ = RequestCloseTabAsync(tab),
            closeOthers: () =>
            {
                foreach (var other in MainTabView.TabItems.OfType<TabViewItem>().Where(t => !ReferenceEquals(t, tab)).ToArray())
                    _ = RequestCloseTabAsync(other);
            },
            closeRight: () =>
            {
                for (var i = MainTabView.TabItems.Count - 1; i > idx; i--)
                {
                    if (MainTabView.TabItems[i] is TabViewItem rightTab)
                        _ = RequestCloseTabAsync(rightTab);
                }
            },
            openInNewWindow: () =>
            {
                SaveWindowPlacement();
                var isCurrentMaximized = AppWindow.Presenter is OverlappedPresenter op &&
                    op.State == OverlappedPresenterState.Maximized;
                var newWin = new MainWindow(restoreMaximizedState: isCurrentMaximized);
                MainTabView.TabItems.Remove(tab);
                newWin.AttachTransferredTab(tab);
                newWin.Activate();
                if (MainTabView.TabItems.Count == 0 && !_isSettingsOpen)
                    SelectHomeTab();
            },
            showInExplorer: () =>
            {
                if (docVm is not null && File.Exists(docVm.ActiveFilePath))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{docVm.ActiveFilePath}\"") { UseShellExecute = true });
            },
            copyPath: () =>
            {
                if (docVm is null) return;
                var dp = new DataPackage();
                dp.SetText(docVm.ActiveFilePath);
                Clipboard.SetContent(dp);
            });

        mf.ShowAt(tab, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(tab) });
        e.Handled = true;
    }

    private void WireBatchTabEvents(TabViewItem tab, BatchToolsView view)
    {
        ToolTipService.SetToolTip(tab, "Batch Tools — drag out to open in a new window");
        view.ClearHostHandlers();
        view.BackToHomeRequested += SelectHomeTab;
        view.OpenPdfRequested += path => _ = OpenFileAsync(path);
        view.FillFormRequested += () => _ = PickAndFillFormAsync();
        tab.PointerPressed -= TabItem_PointerPressed;
        tab.PointerPressed += TabItem_PointerPressed;
        tab.RightTapped -= TabItem_RightTapped;
        tab.RightTapped += TabItem_RightTapped;
    }

    private void SelectDocumentTabVisual()
    {
        _pageTransitionVersion++;
        _isHomeSelected = false;
        _isSettingsOpen = false;
        HomeTabButton.IsChecked = false;
        TitleBarSettingsButton.IsChecked = false;

        SetTabContentPresenterVisible(true);
        ResetOverlayHostVisual(HomeViewHost);
        ResetOverlayHostVisual(SettingsViewHost);
        HomeViewHost.Visibility = Visibility.Collapsed;
        SettingsViewHost.Visibility = Visibility.Collapsed;
        OverlayPageSurface.Visibility = Visibility.Collapsed;
        UpdateMinimumWindowSize();
    }

    private static void ResetOverlayHostVisual(FrameworkElement host)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(host, true);
        var visual = ElementCompositionPreview.GetElementVisual(host);
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Translation");
        visual.Opacity = 1f;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        host.IsHitTestVisible = true;
    }

    private void TransitionOverlayPage(Grid incomingHost, Grid outgoingHost, bool animate)
    {
        var version = ++_pageTransitionVersion;
        var wasOverlayVisible = OverlayPageSurface.Visibility == Visibility.Visible;
        var hasVisibleOutgoing = wasOverlayVisible && outgoingHost.Visibility == Visibility.Visible;

        OverlayPageSurface.Visibility = Visibility.Visible;

        if (!animate || !SystemEffectsService.EffectiveAnimationsEnabled || RootLayout.XamlRoot is null)
        {
            ResetOverlayHostVisual(outgoingHost);
            outgoingHost.Visibility = Visibility.Collapsed;
            ResetOverlayHostVisual(incomingHost);
            Canvas.SetZIndex(outgoingHost, 0);
            Canvas.SetZIndex(incomingHost, 1);
            incomingHost.Visibility = Visibility.Visible;
            return;
        }

        ElementCompositionPreview.SetIsTranslationEnabled(incomingHost, true);
        ElementCompositionPreview.SetIsTranslationEnabled(outgoingHost, true);

        var incomingVisual = ElementCompositionPreview.GetElementVisual(incomingHost);
        var outgoingVisual = ElementCompositionPreview.GetElementVisual(outgoingHost);
        var compositor = incomingVisual.Compositor;

        incomingVisual.StopAnimation("Opacity");
        incomingVisual.StopAnimation("Translation");
        outgoingVisual.StopAnimation("Opacity");
        outgoingVisual.StopAnimation("Translation");

        Canvas.SetZIndex(outgoingHost, 0);
        Canvas.SetZIndex(incomingHost, 1);

        incomingHost.IsHitTestVisible = true;
        incomingHost.Visibility = Visibility.Visible;

        // Windows 11 Fluent decelerate curve: gentle upward glide + crisp fade-in over steady OverlayPageSurface
        var slideEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));
        var fadeInEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.0f, 0.0f), new Vector2(0.2f, 1.0f));

        var startOffset = new Vector3(0f, 22f, 0f);
        incomingVisual.Opacity = 0f;
        incomingVisual.Properties.InsertVector3("Translation", startOffset);

        var slideIn = compositor.CreateVector3KeyFrameAnimation();
        slideIn.InsertKeyFrame(0f, startOffset);
        slideIn.InsertKeyFrame(1f, Vector3.Zero, slideEase);
        slideIn.Duration = TimeSpan.FromMilliseconds(240);

        var fadeIn = compositor.CreateScalarKeyFrameAnimation();
        fadeIn.InsertKeyFrame(0f, 0f);
        fadeIn.InsertKeyFrame(1f, 1f, fadeInEase);
        fadeIn.Duration = TimeSpan.FromMilliseconds(160);

        incomingVisual.StartAnimation("Translation", slideIn);
        incomingVisual.StartAnimation("Opacity", fadeIn);

        if (hasVisibleOutgoing)
        {
            outgoingHost.IsHitTestVisible = false;
            var fadeOutEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0.0f), new Vector2(1.0f, 1.0f));

            var fadeOut = compositor.CreateScalarKeyFrameAnimation();
            fadeOut.InsertKeyFrame(1f, 0f, fadeOutEase);
            fadeOut.Duration = TimeSpan.FromMilliseconds(100);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            outgoingVisual.StartAnimation("Opacity", fadeOut);
            batch.End();

            batch.Completed += (_, _) =>
            {
                if (_pageTransitionVersion != version) return;
                outgoingHost.Visibility = Visibility.Collapsed;
                ResetOverlayHostVisual(outgoingHost);
            };
        }
        else
        {
            ResetOverlayHostVisual(outgoingHost);
            outgoingHost.Visibility = Visibility.Collapsed;
        }
    }

    internal void UpdateMinimumWindowSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter overlapped) return;

        var minWidthDip = DefaultMinWindowWidthDip;
        if (!_isHomeSelected && !_isSettingsOpen &&
            (MainTabView.SelectedItem as TabViewItem)?.Content is DocumentTabView activeDoc)
        {
            minWidthDip = activeDoc.GetRequiredMinimumWindowWidth();
        }

        var scale = DisplayScaleHelper.GetScaleForWindow(this);
        var workArea = DisplayScaleHelper.GetWorkAreaForWindow(this);
        var (minWidthPx, minHeightPx) = DisplayScaleMath.ComputeMinimumWindowSizePx(
            minWidthDip,
            DefaultMinWindowHeightDip,
            workArea.Width,
            workArea.Height,
            scale);

        if (overlapped.PreferredMinimumWidth != minWidthPx)
            overlapped.PreferredMinimumWidth = minWidthPx;
        if (overlapped.PreferredMinimumHeight != minHeightPx)
            overlapped.PreferredMinimumHeight = minHeightPx;
    }

    public void ShowSettingsView()
    {
        if (_isSettingsOpen)
        {
            TitleBarSettingsButton.IsChecked = true;
            return;
        }

        if (MainTabView.SelectedItem is TabViewItem currentDoc)
            _lastSelectedDocTab = currentDoc;

        _isSettingsOpen = true;
        _isHomeSelected = false;
        MainTabView.SelectedIndex = -1;
        HomeTabButton.IsChecked = false;
        TitleBarSettingsButton.IsChecked = true;

        _settingsView.Refresh();
        SetTabContentPresenterVisible(false);
        TransitionOverlayPage(SettingsViewHost, HomeViewHost, animate: true);
        Title = "Settings — WinPDF";
        UpdateMinimumWindowSize();
    }

    private void CloseSettingsView()
    {
        if (!_isSettingsOpen) return;
        if (_lastSelectedDocTab is not null && MainTabView.TabItems.Contains(_lastSelectedDocTab))
        {
            MainTabView.SelectedItem = _lastSelectedDocTab;
            SelectDocumentTabVisual();
        }
        else
        {
            SelectHomeTab();
        }
    }

    private void SettingsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSuppressedTitleBarClick(TitleBarSettingsButton))
        {
            TitleBarSettingsButton.IsChecked = _isSettingsOpen;
            return;
        }

        if (_isSettingsOpen) CloseSettingsView();
        else ShowSettingsView();
    }

    private void HomeTabButton_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSuppressedTitleBarClick(HomeTabButton))
        {
            HomeTabButton.IsChecked = _isHomeSelected;
            return;
        }

        if (_isHomeSelected && !_isSettingsOpen)
        {
            HomeTabButton.IsChecked = true;
            return;
        }

        SelectHomeTab();
    }

    private void SetTabContentPresenterVisible(bool visible)
    {
        var presenter = FindDescendantByName(MainTabView, "TabContentPresenter");
        if (presenter is not null)
            presenter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    // Slideshow Mode
    public void StartSlideshow()
    {
        var docVm = !_isHomeSelected && !_isSettingsOpen
            ? (MainTabView.SelectedItem as TabViewItem)?.Tag as DocumentTabViewModel
            : null;
        if (docVm is null) return;

        _wasFullScreenBeforeSlideshow = IsFullScreen;
        _isSlideshowActive = true;

        FullScreenHoverSensor.Visibility = Visibility.Collapsed;
        SetFullScreenCaptionVisible(false);
        UpdateNotificationVisibilityForOverlayState();

        if (!IsFullScreen)
        {
            CaptureCurrentWindowPlacement();
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }

        SlideshowOverlay.Visibility = Visibility.Visible;
        SlideshowOverlay.Start(docVm);
        UpdateTitleBarLayout();
    }

    public void ExitSlideshow()
    {
        if (!_isSlideshowActive) return;
        _isSlideshowActive = false;
        SlideshowOverlay.Stop();
        SlideshowOverlay.Visibility = Visibility.Collapsed;

        if (!_wasFullScreenBeforeSlideshow && IsFullScreen)
            AppWindow.SetPresenter(AppWindowPresenterKind.Default);

        ApplyFullScreenState();
    }

    private void SlideshowOverlay_ExitRequested() => ExitSlideshow();
    private void SlideshowOverlay_CloseWindowRequested() => Close();

    // Normal Full Screen Mode: keeps tabs, toolbar, and nav pane in place; floats only caption buttons on top hover
    public void ToggleFullScreen()
    {
        if (_isSlideshowActive)
        {
            ExitSlideshow();
            return;
        }

        var enter = !IsFullScreen;
        if (enter)
            CaptureCurrentWindowPlacement();
        AppWindow.SetPresenter(enter ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
        ApplyFullScreenState();
    }

    private void SetFullScreenCaptionVisible(bool visible)
    {
        FullScreenCaptionOverlay.Opacity = visible ? 1.0 : 0.0;
        FullScreenCaptionOverlay.Translation = visible ? Vector3.Zero : new Vector3(0, -40, 0);
        FullScreenCaptionOverlay.IsHitTestVisible = visible;
    }

    public void ApplyFullScreenState()
    {
        if (_isSlideshowActive) return;

        var fs = IsFullScreen;
        FullScreenHoverSensor.Visibility = fs ? Visibility.Visible : Visibility.Collapsed;
        if (!fs)
        {
            _fsHideTimer.Stop();
            SetFullScreenCaptionVisible(false);
        }
        UpdateNotificationVisibilityForOverlayState();

        HookTabStripScrollVisuals();
        UpdateTitleBarLayout();
        UpdateMinimumWindowSize();

        foreach (var tab in MainTabView.TabItems.OfType<TabViewItem>())
        {
            if (tab.Content is DocumentTabView docView)
                docView.UpdateFullScreenIndicator(fs);
        }
    }

    private static FrameworkElement? FindDescendantByName(DependencyObject root, string name)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && fe.Name == name)
                return fe;
            var found = FindDescendantByName(child, name);
            if (found is not null) return found;
        }
        return null;
    }

    private void FullScreenHoverSensor_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!IsFullScreen || _isSlideshowActive) return;
        _fsHideTimer.Stop();
        SetFullScreenCaptionVisible(true);
    }

    private void FullScreenCaptionOverlay_PointerEntered(object sender, PointerRoutedEventArgs e) => _fsHideTimer.Stop();

    private void FullScreenCaptionOverlay_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (IsFullScreen)
        {
            _fsHideTimer.Stop();
            _fsHideTimer.Start();
        }
    }

    private void FsMinimize_Click(object sender, RoutedEventArgs e) => ShowWindow(WindowNative.GetWindowHandle(this), SW_MINIMIZE);
    private void FsExitFullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();
    private void FsCloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    // Open & Create PDF
    public async Task PickAndOpenFilesAsync()
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary
        };
        picker.FileTypeFilter.Add(".pdf");

        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0) return;

        await OpenFilesAsync(files.Select(f => f.Path));
    }

    public async Task ShowCreatePdfDialogAsync()
    {
        if (RootLayout.XamlRoot is null) return;

        string? capturedImagePath = null;
        string? carriedTitle = null;
        string? carriedAuthor = null;
        string? carriedSubject = null;
        string? carriedKeywords = null;

        while (true)
        {
            var dialog = new CreatePdfDialog(
                this,
                capturedImagePath,
                carriedTitle,
                carriedAuthor,
                carriedSubject,
                carriedKeywords)
            {
                XamlRoot = RootLayout.XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };

            await dialog.ShowAsync();

            if (dialog.TakePhotoRequested)
            {
                carriedTitle = dialog.SelectedImageTitle;
                carriedAuthor = dialog.SelectedAuthor;
                carriedSubject = dialog.SelectedSubject;
                carriedKeywords = dialog.SelectedKeywords;
                var camDialog = new CameraCaptureDialog
                {
                    XamlRoot = RootLayout.XamlRoot,
                    RequestedTheme = SystemEffectsService.EffectiveTheme
                };
                await camDialog.ShowAsync();
                if (!string.IsNullOrWhiteSpace(camDialog.CapturedPhotoPath))
                    capturedImagePath = camDialog.CapturedPhotoPath;
                continue;
            }

            if (!dialog.IsConfirmed) return;

            try
            {
                CreatedDraftResult draft;
                if (dialog.CreateFromImage && !string.IsNullOrWhiteSpace(dialog.SelectedImagePath))
                {
                    draft = await PdfCreatorService.CreateFromImageDraftAsync(
                        dialog.SelectedImagePath,
                        dialog.SelectedImageTitle,
                        dialog.SelectedAuthor,
                        dialog.SelectedSubject,
                        dialog.SelectedKeywords);
                }
                else
                {
                    var opts = dialog.GetBlankOptions();
                    draft = await Task.Run(() => PdfCreatorService.CreateBlankDraft(opts));
                }

                await OpenDraftFileAsync(draft.CacheFilePath, draft.DisplayTitle);
            }
            catch (Exception ex)
            {
                await ShowErrorDialogAsync("Could not create PDF", ex.Message);
            }
            return;
        }
    }

    public async Task OpenFilesAsync(IEnumerable<string> filePaths)
    {
        foreach (var path in filePaths)
            await OpenFileAsync(path);
    }

    private async Task OpenDraftFileAsync(string cachePath, string displayTitle)
    {
        var session = await PdfDocumentSessionFactory.OpenAsync(cachePath);
        var docVm = new DocumentTabViewModel(session, isUnsavedDraft: true, displayTitle: displayTitle);
        CreateAndSelectDocumentTab(docVm);
    }

    public async Task OpenFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;

        var isInternalDraft = PdfCreatorService.IsInternalDraftPath(filePath);
        var isLegacyDraft = PdfCreatorService.IsLegacyDraftPath(filePath);

        foreach (var existing in MainTabView.TabItems.OfType<TabViewItem>())
        {
            if (existing.Tag is DocumentTabViewModel existingDoc &&
                ((!existingDoc.IsUnsavedDraft &&
                  string.Equals(existingDoc.ActiveFilePath, filePath, StringComparison.OrdinalIgnoreCase)) ||
                 (!string.IsNullOrWhiteSpace(existingDoc.LegacyDraftSourcePath) &&
                  string.Equals(existingDoc.LegacyDraftSourcePath, filePath, StringComparison.OrdinalIgnoreCase)) ||
                 string.Equals(existingDoc.Session.Info.FilePath, filePath, StringComparison.OrdinalIgnoreCase)))
            {
                MainTabView.SelectedItem = existing;
                SelectDocumentTabVisual();
                return;
            }
        }

        string? password = null;
        var incorrectAttempt = false;
        var isCloudPlaceholder = PdfiumDocumentSession.IsCloudOnlyPlaceholder(filePath);
        while (true)
        {
            try
            {
                IPdfDocumentSession session;
                if (isCloudPlaceholder)
                {
                    var opened = await OpenCloudPlaceholderWithProgressAsync(filePath, password);
                    if (opened is null) return; // User cancelled cloud hydration
                    session = opened;
                    isCloudPlaceholder = false;
                }
                else
                {
                    session = await PdfDocumentSessionFactory.OpenAsync(filePath, password);
                }

                if (!isInternalDraft)
                {
                    RecentFilesStore.Record(filePath, session.PageCount);
                    _homeVm.RefreshRecent();
                }

                var docVm = new DocumentTabViewModel(
                    session,
                    isUnsavedDraft: isInternalDraft,
                    displayTitle: session.Info.FileName,
                    documentPassword: password,
                    legacyDraftSourcePath: isLegacyDraft ? filePath : null);
                CreateAndSelectDocumentTab(docVm);
                return;
            }
            catch (PdfPasswordRequiredException)
            {
                password = await PromptForPasswordAsync(Path.GetFileName(filePath), incorrectAttempt);
                if (password is null) return;
                incorrectAttempt = true;
            }
            catch (TimeoutException ex)
            {
                await ShowErrorDialogAsync("Cloud file download timed out", ex.Message);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                await ShowErrorDialogAsync("Could not open PDF", ex.Message);
                return;
            }
        }
    }

    private async Task<IPdfDocumentSession?> OpenCloudPlaceholderWithProgressAsync(string filePath, string? password)
    {
        var fileName = Path.GetFileName(filePath);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var userCancelled = false;

        var xamlRoot = await EnsureXamlRootAsync();
        ContentDialog? progressDialog = null;
        Task<ContentDialogResult>? dialogTask = null;

        if (xamlRoot is not null)
        {
            var panel = new StackPanel { Spacing = 12, MinWidth = 320 };
            panel.Children.Add(new ProgressRing { IsActive = true, Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Center });
            panel.Children.Add(new TextBlock
            {
                Text = $"Downloading \"{fileName}\" from cloud storage (OneDrive)...",
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                FontSize = 13
            });

            progressDialog = new ContentDialog
            {
                Title = "Opening cloud file",
                Content = panel,
                CloseButtonText = "Cancel",
                XamlRoot = xamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };
            AutomationProperties.SetName(progressDialog, "Opening cloud file");
            progressDialog.CloseButtonClick += (_, _) =>
            {
                userCancelled = true;
                try { cts.Cancel(); } catch { }
            };
            dialogTask = progressDialog.ShowAsync().AsTask();
        }

        try
        {
            var session = await PdfDocumentSessionFactory.OpenAsync(filePath, password, cts.Token);
            return session;
        }
        catch (OperationCanceledException) when (!userCancelled)
        {
            throw new TimeoutException(
                $"Timed out waiting for \"{fileName}\" to download from cloud storage (OneDrive). Check your internet connection or OneDrive sync status and try again.");
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            if (progressDialog is not null)
            {
                try { progressDialog.Hide(); } catch { }
                if (dialogTask is not null)
                {
                    try { await dialogTask; } catch { }
                }
            }
        }
    }

    private void CreateAndSelectDocumentTab(DocumentTabViewModel docVm)
    {
        var docView = new DocumentTabView();
        docView.Attach(docVm);

        var tab = new TabViewItem
        {
            Header = docVm.Header,
            IconSource = new FontIconSource { Glyph = docVm.IconGlyph },
            MinWidth = _isCompactWindow ? 104 : 176,
            MaxWidth = _isCompactWindow ? 168 : 240,
            Content = docView,
            Tag = docVm
        };
        AutomationProperties.SetName(tab, docVm.DisplayTitle);

        WireTabEvents(tab, docView, docVm);
        MainTabView.TabItems.Add(tab);
        MainTabView.SelectedItem = tab;
        _lastSelectedDocTab = tab;
        SelectDocumentTabVisual();
        ApplyFullScreenState();
    }

    private void WireTabEvents(TabViewItem tab, DocumentTabView docView, DocumentTabViewModel docVm)
    {
        ToolTipService.SetToolTip(tab, docVm.IsUnsavedDraft ? $"{docVm.DisplayTitle} (Unsaved draft)" : docVm.ActiveFilePath);

        docVm.PropertyChanged += OnDocVmHeaderChanged;

        void OnDocVmHeaderChanged(object? s, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DocumentTabViewModel.Header))
            {
                tab.Header = docVm.Header;
                AutomationProperties.SetName(tab, docVm.DisplayTitle);
                ToolTipService.SetToolTip(tab, docVm.IsUnsavedDraft ? $"{docVm.DisplayTitle} (Unsaved draft)" : docVm.ActiveFilePath);
                if (ReferenceEquals(MainTabView.SelectedItem, tab))
                    Title = $"{docVm.Header} — WinPDF";
            }
        }

        tab.PointerPressed -= TabItem_PointerPressed;
        tab.PointerPressed += TabItem_PointerPressed;
        tab.RightTapped -= TabItem_RightTapped;
        tab.RightTapped += TabItem_RightTapped;

        docView.SaveRequested += vm => _ = SaveDocumentAsync(vm);
        docView.SaveAsRequested += vm => _ = SaveDocumentAsAsync(vm);
        docView.FlattenRequested += vm => _ = FlattenDocumentAsAsync(vm);
        docView.DeleteDraftRequested += vm => _ = DeleteDraftTabAsync(vm);
        docView.OpenDraftRequested += (path, title) => _ = OpenDraftFileAsync(path, title);
        docView.OpenFileRequested += path => _ = OpenFileAsync(path);
        docView.ToggleFullScreenRequested += ToggleFullScreen;
        docView.StartSlideshowRequested += StartSlideshow;
        docView.OpenSettingsRequested += ShowSettingsView;
        docView.LayoutConstraintsChanged += UpdateMinimumWindowSize;
    }

    internal void AttachTransferredTab(TabViewItem tab)
    {
        if (tab.Content is DocumentTabView oldView && tab.Tag is DocumentTabViewModel docVm)
        {
            var freshView = new DocumentTabView();
            oldView.Detach();
            freshView.Attach(docVm);
            tab.Content = freshView;
            WireTabEvents(tab, freshView, docVm);
        }
        else if (tab.Content is BatchToolsView batchView)
        {
            WireBatchTabEvents(tab, batchView);
        }

        tab.MinWidth = _isCompactWindow ? 104 : 176;
        tab.MaxWidth = _isCompactWindow ? 168 : 240;

        MainTabView.TabItems.Add(tab);
        MainTabView.SelectedItem = tab;
        _lastSelectedDocTab = tab;
        SelectDocumentTabVisual();
        ApplyFullScreenState();
    }

    private void FlushActiveFormEditsForDocument(DocumentTabViewModel docVm)
    {
        foreach (var tab in MainTabView.TabItems.OfType<TabViewItem>())
        {
            if (ReferenceEquals(tab.Tag, docVm) && tab.Content is DocumentTabView docView)
            {
                docView.FlushActiveFormFieldEdits();
                break;
            }
        }
    }

    // Save / Save As / Draft Deletion
    public async Task<bool> SaveDocumentAsync(DocumentTabViewModel docVm)
    {
        FlushActiveFormEditsForDocument(docVm);

        // Enforce PDF security permissions before modifying/saving
        if (docVm.HasBakedDocumentEdits && !docVm.Permissions.CanModify)
        {
            await ShowErrorDialogAsync("Save restricted", "Modifying this PDF's content is restricted by the document's security permissions.");
            return false;
        }
        if (docVm.HasUnsavedChanges && !docVm.Permissions.CanModify && !docVm.Permissions.CanAnnotateOrFillForms)
        {
            await ShowErrorDialogAsync("Save restricted", "Saving edits or annotations is restricted by this PDF's security permissions.");
            return false;
        }

        if (docVm.IsUnsavedDraft ||
            string.IsNullOrWhiteSpace(docVm.SavedFilePath) ||
            PdfCreatorService.IsInternalDraftPath(docVm.SavedFilePath))
        {
            return await SaveDocumentAsAsync(docVm);
        }

        // Guard signed PDFs, PDF/A, PDF 2.0, and Tagged PDF/UA before overwriting in place
        if (docVm.HasUnsavedChanges && File.Exists(docVm.SavedFilePath))
        {
            var compliance = await Task.Run(() => PdfAnnotationSaver.InspectCompliance(docVm.SavedFilePath, docVm.DocumentPassword));
            if (compliance.HasDigitalSignatures)
            {
                var xamlRoot = await EnsureXamlRootAsync();
                if (xamlRoot is not null)
                {
                    var sigDlg = new ContentDialog
                    {
                        Title = "This PDF is digitally signed",
                        Content = $"Saving changes directly to \"{docVm.DisplayTitle}\" will invalidate its existing digital signature(s).\n\nChoose \"Save a Copy\" to preserve the original signed file.",
                        PrimaryButtonText = "Save a Copy",
                        CloseButtonText = "Cancel",
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = xamlRoot,
                        RequestedTheme = SystemEffectsService.EffectiveTheme
                    };
                    var res = await DialogAccessibilityHelper.ShowWithFocusManagementAsync(sigDlg);
                    if (res == ContentDialogResult.Primary)
                        return await SaveDocumentAsAsync(docVm);
                    return false;
                }
            }
            else if (compliance.IsPdfA || compliance.IsTaggedPdf || compliance.IsPdf20)
            {
                var xamlRoot = await EnsureXamlRootAsync();
                if (xamlRoot is not null)
                {
                    var standards = new List<string>();
                    if (compliance.IsPdfA) standards.Add($"{compliance.PdfAConformance} archival conformance");
                    if (compliance.IsPdf20) standards.Add($"PDF {compliance.VersionDisplay} features");
                    if (compliance.IsTaggedPdf) standards.Add("Tagged PDF/UA accessibility structure");

                    var stdDlg = new ContentDialog
                    {
                        Title = "Special PDF format detected",
                        Content = $"\"{docVm.DisplayTitle}\" contains {string.Join(", ", standards)}. Saving changes in place may alter these properties.\n\nSave a copy to keep the original file untouched?",
                        PrimaryButtonText = "Save a Copy",
                        SecondaryButtonText = "Save In Place",
                        CloseButtonText = "Cancel",
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = xamlRoot,
                        RequestedTheme = SystemEffectsService.EffectiveTheme
                    };
                    var res = await DialogAccessibilityHelper.ShowWithFocusManagementAsync(stdDlg);
                    if (res == ContentDialogResult.Primary)
                        return await SaveDocumentAsAsync(docVm);
                    if (res != ContentDialogResult.Secondary)
                        return false;
                }
            }
        }

        if (!_savingDocuments.Add(docVm))
            return false;

        try
        {
            await docVm.SaveToPathAsync(docVm.SavedFilePath);
            _homeVm.RefreshRecent();
            RefreshHomeRecoveryList();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var saveElsewhere = await ShowSaveFallbackDialogAsync(
                "Could not save PDF in place",
                $"\"{docVm.DisplayTitle}\" could not be overwritten at its current location ({ex.Message}). Would you like to save a copy to another location?");
            if (saveElsewhere)
            {
                _savingDocuments.Remove(docVm);
                return await SaveDocumentAsAsync(docVm);
            }
            return false;
        }
        catch (Exception ex)
        {
            await ShowErrorDialogAsync("Could not save PDF", ex.Message);
            return false;
        }
        finally
        {
            _savingDocuments.Remove(docVm);
        }
    }

    public async Task<bool> SaveDocumentAsAsync(DocumentTabViewModel docVm)
    {
        FlushActiveFormEditsForDocument(docVm);

        if (docVm.HasBakedDocumentEdits && !docVm.Permissions.CanModify)
        {
            await ShowErrorDialogAsync("Save restricted", "Modifying this PDF's content is restricted by the document's security permissions.");
            return false;
        }
        if (docVm.HasUnsavedChanges && !docVm.Permissions.CanModify && !docVm.Permissions.CanAnnotateOrFillForms)
        {
            await ShowErrorDialogAsync("Save restricted", "Saving edits or annotations is restricted by this PDF's security permissions.");
            return false;
        }

        if (!_savingDocuments.Add(docVm))
            return false;

        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = Path.GetFileNameWithoutExtension(docVm.DisplayTitle)
            };
            picker.FileTypeChoices.Add("PDF Document", [".pdf"]);

            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file is null) return false;

            await docVm.SaveToPathAsync(file.Path);
            _homeVm.RefreshRecent();
            RefreshHomeRecoveryList();
            return true;
        }
        catch (Exception ex)
        {
            await ShowErrorDialogAsync("Could not save PDF", ex.Message);
            return false;
        }
        finally
        {
            _savingDocuments.Remove(docVm);
        }
    }

    public async Task<bool> FlattenDocumentAsAsync(DocumentTabViewModel docVm)
    {
        FlushActiveFormEditsForDocument(docVm);

        if (!docVm.Permissions.CanModify)
        {
            await ShowErrorDialogAsync("Flatten restricted", "Modifying or flattening this PDF is restricted by the document's security permissions.");
            return false;
        }

        var baseName = Path.GetFileNameWithoutExtension(docVm.DisplayTitle);
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = $"{baseName}_flattened"
        };
        picker.FileTypeChoices.Add("PDF Document", [".pdf"]);

        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file is null) return false;

        try
        {
            await docVm.SaveToPathAsync(file.Path, flatten: true);
            _homeVm.RefreshRecent();

            if (RootLayout.XamlRoot is not null)
            {
                var dlg = new ContentDialog
                {
                    Title = "Flattened PDF saved",
                    Content = $"All annotations, signatures, and form values were flattened into \"{file.Name}\".",
                    PrimaryButtonText = "Open flattened PDF",
                    CloseButtonText = "Done",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = RootLayout.XamlRoot,
                    RequestedTheme = SystemEffectsService.EffectiveTheme
                };
                if (await dlg.ShowAsync() == ContentDialogResult.Primary)
                {
                    await OpenFileAsync(file.Path);
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            await ShowErrorDialogAsync("Could not flatten PDF", ex.Message);
            return false;
        }
    }

    private async Task DeleteDraftTabAsync(DocumentTabViewModel docVm)
    {
        if (RootLayout.XamlRoot is null) return;
        var dlg = new ContentDialog
        {
            Title = $"Delete draft \"{docVm.DisplayTitle}\"?",
            Content = "This unsaved PDF draft will be permanently removed from cache.",
            PrimaryButtonText = "Delete draft",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootLayout.XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        if (!string.IsNullOrWhiteSpace(docVm.LegacyDraftSourcePath))
        {
            RecentFilesStore.Remove(docVm.LegacyDraftSourcePath);
            PdfCreatorService.TryDeleteLegacyDraftFile(docVm.LegacyDraftSourcePath);
            _homeVm.RefreshRecent();
        }

        docVm.DiscardRecoveryOnDispose = true;
        var tab = MainTabView.TabItems.OfType<TabViewItem>().FirstOrDefault(t => ReferenceEquals(t.Tag, docVm));
        if (tab is not null)
            ForceCloseTab(tab);
    }

    private async Task<bool> ConfirmCloseTabIfDirtyAsync(TabViewItem tab)
    {
        if (tab.Tag is not DocumentTabViewModel docVm || !docVm.HasUnsavedChanges)
            return true;

        if (RootLayout.XamlRoot is null) return true;

        var dlg = new ContentDialog
        {
            Title = $"Save changes to \"{docVm.DisplayTitle}\"?",
            Content = docVm.IsUnsavedDraft
                ? "This new PDF is only stored in temporary cache. Save it before closing or discard the draft."
                : "You have unsaved form or comment edits. Save before closing?",
            PrimaryButtonText = "Save",
            SecondaryButtonText = "Don't Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        var result = await dlg.ShowAsync();
        if (result == ContentDialogResult.Primary)
            return await SaveDocumentAsync(docVm);
        return result == ContentDialogResult.Secondary;
    }

    private async Task RequestCloseTabAsync(TabViewItem tab)
    {
        if (tab.Content is BatchToolsView { IsRunning: true })
        {
            await ShowErrorDialogAsync("Batch in progress", "Cancel or wait for the running batch before closing this tab.");
            return;
        }
        if (!await ConfirmCloseTabIfDirtyAsync(tab)) return;
        ForceCloseTab(tab);
    }

    private void ForceCloseTab(TabViewItem tab)
    {
        var wasOnHome = _isHomeSelected;
        var wasOnSettings = _isSettingsOpen;
        var previousSelectedTab = MainTabView.SelectedItem as TabViewItem;
        var closingActiveTab = !wasOnHome && !wasOnSettings && ReferenceEquals(previousSelectedTab, tab);

        if (ReferenceEquals(tab, _lastSelectedDocTab))
            _lastSelectedDocTab = null;

        if (tab.Tag is DocumentTabViewModel vm)
            vm.DiscardRecoveryOnDispose = true;

        if (!closingActiveTab)
        {
            _suppressTabSelectionChanged = true;
            try
            {
                MainTabView.TabItems.Remove(tab);
                if (wasOnHome || wasOnSettings)
                {
                    MainTabView.SelectedIndex = -1;
                }
                else if (previousSelectedTab is not null &&
                         MainTabView.TabItems.Contains(previousSelectedTab) &&
                         !ReferenceEquals(MainTabView.SelectedItem, previousSelectedTab))
                {
                    MainTabView.SelectedItem = previousSelectedTab;
                }
            }
            finally
            {
                _suppressTabSelectionChanged = false;
            }
        }
        else
        {
            MainTabView.TabItems.Remove(tab);
        }

        DisposeTabResources(tab);
        RefreshHomeRecoveryList();

        if (closingActiveTab && MainTabView.TabItems.Count == 0 && !_isSettingsOpen)
            SelectHomeTab();
    }

    private static void DisposeTabResources(TabViewItem tab)
    {
        if (tab.Content is DocumentTabView docView)
        {
            docView.PersistNavigationPaneWidth();
            docView.Detach();
        }
        else if (tab.Content is BatchToolsView batchView)
            batchView.ClearHostHandlers();
        if (tab.Tag is IDisposable disposable)
            disposable.Dispose();
        tab.Content = null;
        tab.Tag = null;
    }

    private void TabItem_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is TabViewItem tab &&
            e.GetCurrentPoint(tab).Properties.IsMiddleButtonPressed)
        {
            _ = RequestCloseTabAsync(tab);
            e.Handled = true;
        }
    }

    private void MainTabView_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        _ = RequestCloseTabAsync(args.Tab);
    }

    private void MainTabView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTabSelectionChanged) return;

        var now = DateTimeOffset.UtcNow;
        foreach (var removed in e.RemovedItems.OfType<TabViewItem>())
        {
            if (removed.Content is DocumentTabView prevDocView)
                prevDocView.ClearTextSelection();
            if (removed.Tag is DocumentTabViewModel prevDoc)
            {
                prevDoc.LastActiveUtc = now;
                if (!prevDoc.IsSleeping)
                {
                    prevDoc.Session.SetBackgroundPriority(true);
                    prevDoc.Session.TrimWorkingSet();
                }
            }
        }

        if (MainTabView.SelectedItem is TabViewItem tab && tab.Tag is DocumentTabViewModel doc)
        {
            doc.LastActiveUtc = now;
            if (doc.IsSleeping)
            {
                tab.Opacity = 1.0;
                ToolTipService.SetToolTip(tab, doc.DisplayTitle);
                _ = doc.WakeAsync();
            }
            else
            {
                var throttleWorkers = PowerEfficiencyService.CurrentMode != AppPowerMode.Normal ||
                    PowerEfficiencyService.IsEnergySaverActive;
                doc.Session.SetBackgroundPriority(throttleWorkers);
            }
            _lastSelectedDocTab = tab;
            SelectDocumentTabVisual();
            Title = $"{doc.Header} — WinPDF";
        }
        else if (MainTabView.SelectedItem is TabViewItem batchTab && batchTab.Content is BatchToolsView)
        {
            _lastSelectedDocTab = batchTab;
            SelectDocumentTabVisual();
            Title = "Batch Tools — WinPDF";
        }
        else if (MainTabView.TabItems.Count == 0 && !_isSettingsOpen)
        {
            SelectHomeTab();
        }

        ScheduleTitleBarPassthroughUpdate();
    }

    // Explorer-Style Multi-Window Tab Docking + Single-Tab Window Move
    private void MainTabView_TabDragStarting(TabView sender, TabViewTabDragStartingEventArgs args)
    {
        var token = App.RegisterTabTransfer(this, args.Tab);
        args.Data.Properties["WinPdfTabToken"] = token;
        args.Data.RequestedOperation = DataPackageOperation.Move;
    }

    private void MainTabView_TabDroppedOutside(TabView sender, TabViewTabDroppedOutsideEventArgs args)
    {
        var tab = args.Tab;
        App.ClearTabTransfer(tab);
        if (!MainTabView.TabItems.Contains(tab)) return;

        GetCursorPos(out var cursor);

        var targetWindow = FindOtherWindowAtScreenPoint(cursor.X, cursor.Y);
        if (targetWindow is not null)
        {
            TransferTabToWindow(tab, targetWindow);
            return;
        }

        var targetWorkArea = DisplayScaleHelper.GetWorkAreaForScreenPoint(cursor.X, cursor.Y);
        var targetScale = DisplayScaleHelper.GetScaleForScreenPoint(cursor.X, cursor.Y);
        var grabOffsetX = DisplayScaleMath.DipToPhysicalPixels(200.0, targetScale);
        var grabOffsetY = DisplayScaleMath.DipToPhysicalPixels(20.0, targetScale);

        if (MainTabView.TabItems.Count <= 1)
        {
            if (IsFullScreen) ToggleFullScreen();
            var sz = AppWindow.Size;
            var (clampedX, clampedY) = DisplayScaleMath.ClampWindowPositionToWorkArea(
                cursor.X - grabOffsetX,
                cursor.Y - grabOffsetY,
                sz.Width,
                sz.Height,
                targetWorkArea.X,
                targetWorkArea.Y,
                targetWorkArea.Width,
                targetWorkArea.Height);
            AppWindow.Move(new PointInt32(clampedX, clampedY));
            UpdateMinimumWindowSize();
            return;
        }

        MainTabView.TabItems.Remove(tab);
        if (MainTabView.TabItems.Count == 0)
            SelectHomeTab();

        var newWindow = new MainWindow(initialTransferredTab: tab);
        var (_, _, targetW, targetH) = DisplayScaleMath.ComputeInitialWindowBounds(
            DefaultWindowWidthDip,
            DefaultWindowHeightDip,
            DefaultMinWindowWidthDip,
            DefaultMinWindowHeightDip,
            targetWorkArea.X,
            targetWorkArea.Y,
            targetWorkArea.Width,
            targetWorkArea.Height,
            targetScale);
        var (newX, newY) = DisplayScaleMath.ClampWindowPositionToWorkArea(
            cursor.X - grabOffsetX,
            cursor.Y - grabOffsetY,
            targetW,
            targetH,
            targetWorkArea.X,
            targetWorkArea.Y,
            targetWorkArea.Width,
            targetWorkArea.Height);
        newWindow.AppWindow.MoveAndResize(new RectInt32(newX, newY, targetW, targetH));
        newWindow.UpdateMinimumWindowSize();
        newWindow.Activate();
    }

    private MainWindow? FindOtherWindowAtScreenPoint(int screenX, int screenY)
    {
        foreach (var w in App.ActiveWindows)
        {
            if (ReferenceEquals(w, this)) continue;
            var pos = w.AppWindow.Position;
            var sz = w.AppWindow.Size;
            if (screenX >= pos.X && screenX <= pos.X + sz.Width &&
                screenY >= pos.Y && screenY <= pos.Y + sz.Height)
            {
                return w;
            }
        }
        return null;
    }

    private void TransferTabToWindow(TabViewItem tab, MainWindow targetWindow)
    {
        MainTabView.TabItems.Remove(tab);
        targetWindow.AttachTransferredTab(tab);
        targetWindow.Activate();

        if (MainTabView.TabItems.Count == 0)
        {
            if (App.ActiveWindows.Count > 1)
            {
                _allowClose = true;
                Close();
            }
            else
            {
                SelectHomeTab();
            }
        }
    }

    private void MainTabView_TabStripDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Properties.ContainsKey("WinPdfTabToken"))
            e.AcceptedOperation = DataPackageOperation.Move;
    }

    private void MainTabView_TabStripDrop(object sender, DragEventArgs e)
    {
        if (e.DataView.Properties.TryGetValue("WinPdfTabToken", out var obj) && obj is string token &&
            App.TryConsumeTabTransfer(token, out var sourceWindow, out var tab))
        {
            if (ReferenceEquals(sourceWindow, this)) return;
            sourceWindow.TransferTabToWindow(tab, this);
        }
    }

    // '+' Menu Flyout with live Mica/MicaAlt/Acrylic backdrop
    private void AddTabFlyout_Opening(object sender, object e)
    {
        if (ConsumeSuppressedTitleBarClick(AddTabMenuButton))
        {
            AddTabFlyout.Hide();
            return;
        }

        RecentFilesSubMenu.Items.Clear();
        var recent = RecentFilesStore.Load();
        if (recent.Count == 0)
        {
            RecentFilesSubMenu.Items.Add(new MenuFlyoutItem { Text = "No recent files", IsEnabled = false });
        }
        else
        {
            foreach (var entry in recent.Take(8))
            {
                var item = new MenuFlyoutItem
                {
                    Text = entry.FileName,
                    Icon = new FontIcon { Glyph = "\uEA90" }
                };
                ToolTipService.SetToolTip(item, entry.FilePath);
                var targetPath = entry.FilePath;
                item.Click += (_, _) => _ = OpenFileAsync(targetPath);
                RecentFilesSubMenu.Items.Add(item);
            }
        }

        SystemEffectsService.ApplyToFlyout(AddTabFlyout);
    }

    private void OpenFileMenu_Click(object sender, RoutedEventArgs e) => _ = PickAndOpenFilesAsync();
    private void CreatePdfMenu_Click(object sender, RoutedEventArgs e) => _ = ShowCreatePdfDialogAsync();

    private void NewWindowMenu_Click(object sender, RoutedEventArgs e)
    {
        SaveWindowPlacement();
        var isCurrentMaximized = AppWindow.Presenter is OverlappedPresenter op &&
            op.State == OverlappedPresenterState.Maximized;

        if (isCurrentMaximized)
        {
            var maxWin = new MainWindow(restoreMaximizedState: true);
            maxWin.Activate();
            return;
        }

        var w = new MainWindow(restoreMaximizedState: false);
        var scale = DisplayScaleHelper.GetScaleForWindow(this);
        var workArea = DisplayScaleHelper.GetWorkAreaForWindow(this);
        var offset = DisplayScaleMath.DipToPhysicalPixels(28.0, scale);
        var curPos = AppWindow.Position;
        var curSz = AppWindow.Size;
        var targetW = curSz.Width > 0 ? curSz.Width : w.AppWindow.Size.Width;
        var targetH = curSz.Height > 0 ? curSz.Height : w.AppWindow.Size.Height;
        var (nx, ny) = DisplayScaleMath.ClampWindowPositionToWorkArea(
            curPos.X + offset,
            curPos.Y + offset,
            targetW,
            targetH,
            workArea.X,
            workArea.Y,
            workArea.Width,
            workArea.Height);
        w.AppWindow.MoveAndResize(new RectInt32(nx, ny, targetW, targetH));
        w.Activate();
    }

    // Drag & Drop PDFs onto Window
    private void RootLayout_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
            e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void RootLayout_Drop(object sender, DragEventArgs e)
    {
        if (e.Handled || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();

        if (!_isHomeSelected && !_isSettingsOpen &&
            (MainTabView.SelectedItem as TabViewItem)?.Content is BatchToolsView activeBatch)
        {
            var droppedPaths = items.OfType<StorageFile>().Select(f => f.Path).ToArray();
            if (droppedPaths.Length > 0)
                await activeBatch.AddFilesFromPathsAsync(droppedPaths);
            return;
        }

        var pdfs = items
            .OfType<StorageFile>()
            .Where(f => string.Equals(f.FileType, ".pdf", StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Path)
            .ToArray();

        if (pdfs.Length > 0)
            await OpenFilesAsync(pdfs);
    }

    // Keyboard shortcuts: Slideshow nav + Ctrl+Tab skipping Home & Settings
    private void RootLayout_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isSlideshowActive)
        {
            if (SlideshowOverlay.HandleKeyDown(e.Key))
                e.Handled = true;
            return;
        }

        if (e.Key != VirtualKey.Tab) return;

        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrl) return;

        var docTabs = MainTabView.TabItems.OfType<TabViewItem>().ToList();
        if (docTabs.Count == 0)
        {
            e.Handled = true;
            return;
        }

        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        var currentIdx = MainTabView.SelectedItem is TabViewItem current ? docTabs.IndexOf(current) : -1;
        int nextIdx = currentIdx < 0
            ? (shift ? docTabs.Count - 1 : 0)
            : (currentIdx + (shift ? -1 : 1) + docTabs.Count) % docTabs.Count;

        MainTabView.SelectedItem = docTabs[nextIdx];
        SelectDocumentTabVisual();
        e.Handled = true;
    }

    private static bool IsTextInputFocused(XamlRoot? xamlRoot)
    {
        if (xamlRoot is null) return false;
        var focused = FocusManager.GetFocusedElement(xamlRoot);
        if (focused is TextBox or PasswordBox or RichEditBox or AutoSuggestBox or NumberBox or ComboBox)
            return true;
        if (focused is DependencyObject dep)
        {
            var cur = dep;
            while (cur is not null)
            {
                if (cur is TextBox or PasswordBox or RichEditBox or AutoSuggestBox or NumberBox or ComboBox)
                    return true;
                cur = VisualTreeHelper.GetParent(cur);
            }
        }
        return false;
    }

    private void RootLayout_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isSlideshowActive) return;

        if (e.Key == VirtualKey.F5)
        {
            StartSlideshow();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.F11)
        {
            ToggleFullScreen();
            e.Handled = true;
            return;
        }

        var textInputFocused = IsTextInputFocused(RootLayout.XamlRoot);

        if (e.Key == VirtualKey.Delete &&
            !textInputFocused &&
            !_isHomeSelected && !_isSettingsOpen &&
            (MainTabView.SelectedItem as TabViewItem)?.Content is DocumentTabView delDoc &&
            delDoc.TryDeleteSelectedAnnotation())
        {
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            if (UpdateNotificationFlyout.IsOpen)
            {
                HideUpdateNotification();
                e.Handled = true;
                return;
            }
            if (IsFullScreen)
            {
                ToggleFullScreen();
                e.Handled = true;
                return;
            }
            if (_isSettingsOpen)
            {
                CloseSettingsView();
                e.Handled = true;
                return;
            }
            if (!_isHomeSelected &&
                (MainTabView.SelectedItem as TabViewItem)?.Content is DocumentTabView currentDoc &&
                currentDoc.TryClearActiveTool())
            {
                e.Handled = true;
                return;
            }
        }

        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        var activeTab = MainTabView.SelectedItem as TabViewItem;
        var activeDocView = !_isHomeSelected && !_isSettingsOpen ? activeTab?.Content as DocumentTabView : null;
        var activeDocVm = !_isHomeSelected && !_isSettingsOpen ? activeTab?.Tag as DocumentTabViewModel : null;

        if (!ctrl)
        {
            if (!textInputFocused && activeDocView is not null)
            {
                switch (e.Key)
                {
                    case VirtualKey.Home:
                        activeDocView.NavigateFirstPage();
                        e.Handled = true;
                        return;
                    case VirtualKey.End:
                        activeDocView.NavigateLastPage();
                        e.Handled = true;
                        return;
                    case VirtualKey.PageUp:
                        activeDocView.NavigatePageUp();
                        e.Handled = true;
                        return;
                    case VirtualKey.PageDown:
                        activeDocView.NavigatePageDown();
                        e.Handled = true;
                        return;
                }
            }
            return;
        }

        switch (e.Key)
        {
            case (VirtualKey)188: // Ctrl+,
                if (_isSettingsOpen) CloseSettingsView();
                else ShowSettingsView();
                e.Handled = true;
                break;
            case VirtualKey.O:
                if (activeDocView is not null &&
                    InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) &&
                    FocusManager.GetFocusedElement(RootLayout.XamlRoot) is not TextBox and not PasswordBox)
                {
                    activeDocView.TriggerOcrPages();
                }
                else
                {
                    _ = PickAndOpenFilesAsync();
                }
                e.Handled = true;
                break;
            case VirtualKey.N:
                _ = ShowCreatePdfDialogAsync();
                e.Handled = true;
                break;
            case VirtualKey.Z:
                if (activeDocView is not null &&
                    FocusManager.GetFocusedElement(RootLayout.XamlRoot) is not TextBox and not PasswordBox)
                {
                    var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                    if (shift) activeDocView.Redo();
                    else activeDocView.Undo();
                    e.Handled = true;
                }
                break;
            case VirtualKey.Y:
                if (activeDocView is not null &&
                    FocusManager.GetFocusedElement(RootLayout.XamlRoot) is not TextBox and not PasswordBox)
                {
                    activeDocView.Redo();
                    e.Handled = true;
                }
                break;
            case VirtualKey.S:
                if (activeDocVm is not null)
                {
                    var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                    if (shift)
                        _ = SaveDocumentAsAsync(activeDocVm);
                    else
                        _ = SaveDocumentAsync(activeDocVm);
                    e.Handled = true;
                }
                break;
            case VirtualKey.P:
                if (activeDocView is not null)
                {
                    _ = activeDocView.PrintDocumentAsync(this);
                    e.Handled = true;
                }
                break;
            case VirtualKey.W:
                if (!_isHomeSelected && !_isSettingsOpen && activeTab is not null)
                {
                    _ = RequestCloseTabAsync(activeTab);
                    e.Handled = true;
                }
                break;
            case VirtualKey.F:
                activeDocView?.OpenAndFocusSearch();
                e.Handled = true;
                break;
            case VirtualKey.G:
                if (activeDocView is not null)
                {
                    activeDocView.FocusPageNumberBox();
                    e.Handled = true;
                }
                break;
            case (VirtualKey)187:
            case VirtualKey.Add:
                activeDocView?.ZoomIn();
                e.Handled = true;
                break;
            case (VirtualKey)189:
            case VirtualKey.Subtract:
                activeDocView?.ZoomOut();
                e.Handled = true;
                break;
            case VirtualKey.Number0:
            case VirtualKey.NumberPad0:
                activeDocView?.ResetZoom();
                e.Handled = true;
                break;
            case VirtualKey.B:
                if (activeDocView is not null &&
                    FocusManager.GetFocusedElement(RootLayout.XamlRoot) is not TextBox and not PasswordBox)
                {
                    activeDocView.TriggerAddBookmark();
                    e.Handled = true;
                }
                break;
            case VirtualKey.D:
                if (activeDocView is not null &&
                    FocusManager.GetFocusedElement(RootLayout.XamlRoot) is not TextBox and not PasswordBox)
                {
                    var shiftD = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                    if (shiftD) activeDocView.TriggerDeleteCurrentPage();
                    else activeDocView.TriggerDocumentProperties();
                    e.Handled = true;
                }
                break;
            case VirtualKey.E:
                if (activeDocView is not null &&
                    InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) &&
                    FocusManager.GetFocusedElement(RootLayout.XamlRoot) is not TextBox and not PasswordBox)
                {
                    activeDocView.TriggerExtractPages();
                    e.Handled = true;
                }
                break;
            case VirtualKey.A:
                if (activeDocView is not null &&
                    activeDocVm is not null &&
                    activeDocVm.ActiveMode != AppWorkspaceMode.Organize &&
                    FocusManager.GetFocusedElement(RootLayout.XamlRoot) is not TextBox and not PasswordBox and not RichEditBox)
                {
                    if (activeDocView.TrySelectAllText())
                        e.Handled = true;
                }
                break;
            case VirtualKey.C:
                if (activeDocView is not null &&
                    FocusManager.GetFocusedElement(RootLayout.XamlRoot) is not TextBox and not PasswordBox and not RichEditBox)
                {
                    if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
                    {
                        activeDocView.TriggerCropPages();
                        e.Handled = true;
                    }
                    else if (activeDocView.TryCopySelectedText())
                    {
                        e.Handled = true;
                    }
                }
                break;
            case VirtualKey.R:
                if (activeDocView is not null &&
                    InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) &&
                    FocusManager.GetFocusedElement(RootLayout.XamlRoot) is not TextBox and not PasswordBox)
                {
                    activeDocView.TriggerResizePages();
                    e.Handled = true;
                }
                break;
        }
    }

    private async Task<XamlRoot?> EnsureXamlRootAsync()
    {
        if (RootLayout.XamlRoot is not null) return RootLayout.XamlRoot;
        var tcs = new TaskCompletionSource<XamlRoot?>();
        void OnLoaded(object s, RoutedEventArgs e)
        {
            RootLayout.Loaded -= OnLoaded;
            tcs.TrySetResult(RootLayout.XamlRoot);
        }
        RootLayout.Loaded += OnLoaded;
        if (RootLayout.XamlRoot is not null)
        {
            RootLayout.Loaded -= OnLoaded;
            return RootLayout.XamlRoot;
        }
        return await tcs.Task;
    }

    private async Task<string?> PromptForPasswordAsync(string fileName, bool isIncorrectAttempt)
    {
        var xamlRoot = await EnsureXamlRootAsync();
        if (xamlRoot is null) return null;

        var box = new PasswordBox
        {
            Header = "Document password",
            PlaceholderText = "Enter password to unlock",
            PasswordRevealMode = PasswordRevealMode.Peek
        };

        var panel = new StackPanel { Spacing = 8, MinWidth = 310 };
        panel.Children.Add(new TextBlock
        {
            Text = $"\"{fileName}\" is password protected.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13
        });
        panel.Children.Add(box);

        if (isIncorrectAttempt)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Incorrect password. Please try again.",
                FontSize = 12,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 217, 48, 37))
            });
        }

        var submittedByEnter = false;
        var dialog = new ContentDialog
        {
            Title = "Password required",
            Content = panel,
            PrimaryButtonText = "Unlock",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                submittedByEnter = true;
                dialog.Hide();
                e.Handled = true;
            }
        };

        AutomationProperties.SetName(box, "Document password");
        AutomationProperties.SetName(dialog, "Password required");

        await _dialogSemaphore.WaitAsync();
        ContentDialogResult result;
        try
        {
            result = await DialogAccessibilityHelper.ShowWithFocusManagementAsync(dialog, box);
        }
        finally
        {
            _dialogSemaphore.Release();
        }
        return (result == ContentDialogResult.Primary || submittedByEnter) ? box.Password : null;
    }

    // Crash & Unexpected Close Recovery
    private async Task CheckStartupRecoveryAsync()
    {
        var entries = RecoveryStore.LoadRecoverableEntries(App.GetAllActiveRecoveryIds());
        RefreshHomeRecoveryList();
        if (entries.Count == 0) return;

        var xamlRoot = await EnsureXamlRootAsync();
        if (xamlRoot is null) return;

        var panel = new StackPanel { Spacing = 8, MinWidth = 360, MaxWidth = 460 };
        panel.Children.Add(new TextBlock
        {
            Text = entries.Count == 1
                ? "WinPDF found 1 unsaved document from a previous session that closed unexpectedly."
                : $"WinPDF found {entries.Count} unsaved documents from a previous session that closed unexpectedly.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13
        });

        var listStack = new StackPanel { Spacing = 6 };
        foreach (var entry in entries.Take(8))
        {
            var itemPanel = new StackPanel { Spacing = 1 };
            itemPanel.Children.Add(new TextBlock
            {
                Text = entry.DisplayTitle,
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            itemPanel.Children.Add(new TextBlock
            {
                Text = entry.Subtitle,
                FontSize = 11,
                Opacity = 0.72,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            listStack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 128, 128, 128)),
                Padding = new Thickness(10, 7, 10, 7),
                Child = itemPanel
            });
        }

        if (entries.Count > 8)
        {
            listStack.Children.Add(new TextBlock
            {
                Text = $"+ {entries.Count - 8} more unsaved files",
                FontSize = 11,
                Opacity = 0.7
            });
        }

        panel.Children.Add(new ScrollViewer { MaxHeight = 220, Content = listStack });

        await _dialogSemaphore.WaitAsync();
        ContentDialogResult result;
        try
        {
            var dlg = new ContentDialog
            {
                Title = "Recover unsaved files?",
                Content = panel,
                PrimaryButtonText = entries.Count == 1 ? "Recover" : "Recover all",
                SecondaryButtonText = entries.Count == 1 ? "Discard" : "Discard all",
                CloseButtonText = "Review on Home",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = xamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };
            result = await dlg.ShowAsync();
        }
        finally
        {
            _dialogSemaphore.Release();
        }

        if (result == ContentDialogResult.Primary)
        {
            foreach (var entry in entries)
                await RecoverEntryAsync(entry);
        }
        else if (result == ContentDialogResult.Secondary)
        {
            RecoveryStore.DeleteAll(entries.Select(e => e.RecoveryId));
            RefreshHomeRecoveryList();
        }
    }

    private async Task RecoverEntryByIdAsync(string recoveryId)
    {
        var entry = _homeVm.RecoverableEntries.FirstOrDefault(e =>
            string.Equals(e.RecoveryId, recoveryId, StringComparison.OrdinalIgnoreCase));
        if (entry is not null)
            await RecoverEntryAsync(entry);
    }

    private async Task RecoverAllEntriesAsync()
    {
        var entries = _homeVm.RecoverableEntries.ToList();
        foreach (var entry in entries)
            await RecoverEntryAsync(entry);
    }

    private async Task RecoverEntryAsync(RecoveryEntry entry)
    {
        if (!File.Exists(entry.BasePdfPath))
        {
            RecoveryStore.Delete(entry.RecoveryId);
            RefreshHomeRecoveryList();
            return;
        }

        // If already open in a tab, just focus it
        foreach (var existing in MainTabView.TabItems.OfType<TabViewItem>())
        {
            if (existing.Tag is DocumentTabViewModel existingDoc &&
                string.Equals(existingDoc.RecoveryId, entry.RecoveryId, StringComparison.OrdinalIgnoreCase))
            {
                MainTabView.SelectedItem = existing;
                SelectDocumentTabVisual();
                return;
            }
        }

        string? password = null;
        var incorrectAttempt = false;
        while (true)
        {
            try
            {
                var session = await PdfDocumentSessionFactory.OpenAsync(entry.BasePdfPath, password);
                var originalPath = !entry.Manifest.IsUnsavedDraft && !string.IsNullOrWhiteSpace(entry.Manifest.OriginalFilePath)
                    ? entry.Manifest.OriginalFilePath
                    : null;

                var docVm = new DocumentTabViewModel(
                    session,
                    isUnsavedDraft: entry.Manifest.IsUnsavedDraft || string.IsNullOrWhiteSpace(originalPath),
                    displayTitle: entry.Manifest.DisplayTitle,
                    documentPassword: password,
                    recoveryId: entry.Manifest.RecoveryId,
                    legacyDraftSourcePath: entry.Manifest.LegacyDraftSourcePath,
                    restoredOriginalFilePath: originalPath,
                    hasBakedDocumentEdits: entry.Manifest.HasBakedDocumentEdits);

                docVm.RestoreRecoveredState(entry.Manifest);
                CreateAndSelectDocumentTab(docVm);
                RefreshHomeRecoveryList();
                return;
            }
            catch (PdfPasswordRequiredException)
            {
                password = await PromptForPasswordAsync(entry.DisplayTitle, incorrectAttempt);
                if (password is null) return;
                incorrectAttempt = true;
            }
            catch (Exception ex)
            {
                await ShowErrorDialogAsync("Could not recover PDF", ex.Message);
                return;
            }
        }
    }

    private async Task DiscardRecoveryEntryAsync(string recoveryId)
    {
        var entry = _homeVm.RecoverableEntries.FirstOrDefault(e =>
            string.Equals(e.RecoveryId, recoveryId, StringComparison.OrdinalIgnoreCase));
        if (entry is null || RootLayout.XamlRoot is null) return;

        await _dialogSemaphore.WaitAsync();
        ContentDialogResult res;
        try
        {
            var dlg = new ContentDialog
            {
                Title = $"Discard \"{entry.DisplayTitle}\"?",
                Content = "This recovered unsaved snapshot will be permanently deleted.",
                PrimaryButtonText = "Discard",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootLayout.XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };
            res = await dlg.ShowAsync();
        }
        finally
        {
            _dialogSemaphore.Release();
        }

        if (res == ContentDialogResult.Primary)
        {
            RecoveryStore.Delete(recoveryId);
            RefreshHomeRecoveryList();
        }
    }

    private async Task DiscardAllRecoveryEntriesAsync()
    {
        var entries = _homeVm.RecoverableEntries.ToList();
        if (entries.Count == 0 || RootLayout.XamlRoot is null) return;

        await _dialogSemaphore.WaitAsync();
        ContentDialogResult res;
        try
        {
            var dlg = new ContentDialog
            {
                Title = "Discard all recovered files?",
                Content = $"Permanently delete {entries.Count} recovered unsaved snapshot{(entries.Count == 1 ? string.Empty : "s")}?",
                PrimaryButtonText = "Discard all",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootLayout.XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };
            res = await dlg.ShowAsync();
        }
        finally
        {
            _dialogSemaphore.Release();
        }

        if (res == ContentDialogResult.Primary)
        {
            RecoveryStore.DeleteAll(entries.Select(e => e.RecoveryId));
            RefreshHomeRecoveryList();
        }
    }

    private async Task PickAndFillFormAsync()
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary
        };
        picker.FileTypeFilter.Add(".pdf");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        await OpenFileAsync(file.Path);
        if ((MainTabView.SelectedItem as TabViewItem)?.Content is DocumentTabView docView)
            docView.EnterFillFormMode();
    }

    private async Task ShowHomeOrganizeLauncherAsync()
    {
        if (RootLayout.XamlRoot is null) return;

        await _dialogSemaphore.WaitAsync();
        ContentDialogResult res;
        try
        {
            var dlg = new ContentDialog
            {
                Title = "Organize pages",
                Content = "Open an existing PDF directly in Organize mode, or merge multiple PDFs into a new document.",
                PrimaryButtonText = "Open PDF to organize...",
                SecondaryButtonText = "Merge PDFs...",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootLayout.XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };
            res = await dlg.ShowAsync();
        }
        finally
        {
            _dialogSemaphore.Release();
        }

        if (res == ContentDialogResult.Primary)
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".pdf");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            await OpenFileAsync(file.Path);
            if ((MainTabView.SelectedItem as TabViewItem)?.Content is DocumentTabView docView)
                docView.SwitchToMode(AppWorkspaceMode.Organize);
        }
        else if (res == ContentDialogResult.Secondary)
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".pdf");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count < 2)
            {
                if (files is { Count: 1 })
                    await ShowErrorDialogAsync("Select at least 2 PDFs", "Please choose two or more PDF files to merge.");
                return;
            }

            try
            {
                var sources = files.Select(f => new PdfMergeSource(f.Path)).ToList();
                var mergedDraft = Path.Combine(PdfCreatorService.DraftCacheDirectory, $"merged_{Guid.NewGuid():N}.pdf");
                await PdfPageOrganizeService.MergePdfsAsync(sources, mergedDraft);
                await OpenDraftFileAsync(mergedDraft, "Merged Document.pdf");
                if ((MainTabView.SelectedItem as TabViewItem)?.Content is DocumentTabView docView)
                    docView.SwitchToMode(AppWorkspaceMode.Organize);
            }
            catch (Exception ex)
            {
                await ShowErrorDialogAsync("Merge PDFs failed", ex.Message);
            }
        }
    }

    private async Task<bool> ShowSaveFallbackDialogAsync(string title, string message)
    {
        if (RootLayout.XamlRoot is null) return false;
        await _dialogSemaphore.WaitAsync();
        try
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                PrimaryButtonText = "Save As...",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootLayout.XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            _dialogSemaphore.Release();
        }
    }

    private async Task ShowErrorDialogAsync(string title, string message)
    {
        if (RootLayout.XamlRoot is null) return;
        await _dialogSemaphore.WaitAsync();
        try
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = "OK",
                XamlRoot = RootLayout.XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };
            await dialog.ShowAsync();
        }
        finally
        {
            _dialogSemaphore.Release();
        }
    }
}
