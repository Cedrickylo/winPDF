using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Runtime.InteropServices.WindowsRuntime;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;

namespace WinPdf.App.Controls;

public sealed partial class OrganizePageCardItem : ObservableObject
{
    public OrganizePageCardItem(int pageIndex, double widthPoints, double heightPoints, double cardWidth)
    {
        OriginalPageIndex = pageIndex;
        WidthPoints = widthPoints;
        HeightPoints = heightPoints;
        PageLabel = $"Page {pageIndex + 1}";
        DimensionsText = $"{widthPoints / 72.0:0.0} × {heightPoints / 72.0:0.0} in";
        UpdateScale(cardWidth);
    }

    public int OriginalPageIndex { get; }
    public double WidthPoints { get; }
    public double HeightPoints { get; }
    public string PageLabel { get; }
    public string DimensionsText { get; }

    [ObservableProperty]
    public partial double CardWidth { get; set; } = 188.0;

    [ObservableProperty]
    public partial double StageHeight { get; set; } = 192.0;

    [ObservableProperty]
    public partial double PaperWidth { get; set; } = 139.0;

    [ObservableProperty]
    public partial double PaperHeight { get; set; } = 180.0;

    public void UpdateScale(double cardWidth)
    {
        var clamped = Math.Clamp(cardWidth, DisplayScaleMath.OrganizeMinCardWidth, DisplayScaleMath.OrganizeMaxCardWidth);
        CardWidth = clamped;

        var stageW = Math.Max(60.0, clamped - 20.0);
        var stageH = Math.Round(stageW * 1.14);
        StageHeight = stageH;

        var availW = Math.Max(32.0, stageW - 12.0);
        var availH = Math.Max(32.0, stageH - 12.0);
        var aspect = HeightPoints > 0.1 ? Math.Clamp(WidthPoints / HeightPoints, 0.25, 4.0) : (8.5 / 11.0);

        double pw, ph;
        if (availW / availH > aspect)
        {
            ph = availH;
            pw = ph * aspect;
        }
        else
        {
            pw = availW;
            ph = pw / aspect;
        }

        PaperWidth = Math.Max(24.0, Math.Round(pw));
        PaperHeight = Math.Max(24.0, Math.Round(ph));
    }
}

public sealed partial class OrganizePagesView : UserControl
{
    private DocumentTabViewModel? _vm;
    private readonly ObservableCollection<OrganizePageCardItem> _cards = [];
    private bool _isRebuilding;
    private bool _pendingReorderDispatch;
    private bool _syncingZoomSlider;
    private long _renderEpoch;
    private long _previewRefreshEpoch;
    private XamlRoot? _subscribedXamlRoot;
    private ScrollViewer? _gridScrollViewer;
    private double _lastRasterizationScale;
    private bool _isPinchZooming;
    private bool _resettingScrollZoom;
    private double _pinchBaseCardWidth = DefaultCardWidth;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _previewRefreshTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _pinchCommitTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _resetZoomGuardTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _marqueeAutoScrollTimer;
    private double _cardWidth = DisplayScaleMath.OrganizeDefaultCardWidth;
    private const double MinCardWidth = DisplayScaleMath.OrganizeMinCardWidth;
    private const double MaxCardWidth = DisplayScaleMath.OrganizeMaxCardWidth;
    private const double DefaultCardWidth = DisplayScaleMath.OrganizeDefaultCardWidth;

    // Rubber-band marquee drag-selection state (mouse, pen, and touchscreen)
    private readonly HashSet<uint> _activeTouchPointerIds = [];
    private uint? _marqueePointerId;
    private PointerDeviceType _marqueePointerDeviceType;
    private bool _marqueeActive;
    private bool _touchMarqueeScrollLocked;
    private bool _isUpdatingMarqueeSelection;
    private long _marqueePressTimestampTicks;
    private Windows.Foundation.Point _marqueeStartViewportPos;
    private Windows.Foundation.Point _marqueeLastViewportPos;
    private double _marqueeAnchorContentX;
    private double _marqueeAnchorContentY;
    private bool _marqueeCtrlHeld;
    private bool _marqueeShiftHeld;
    private HashSet<int> _marqueeInitialSelection = [];

    public OrganizePagesView()
    {
        _previewRefreshTimer = DispatcherQueue.CreateTimer();
        _previewRefreshTimer.Interval = TimeSpan.FromMilliseconds(150);
        _previewRefreshTimer.IsRepeating = false;
        _previewRefreshTimer.Tick += (_, _) => _ = RefreshRealizedCardPreviewsAsync();

        _pinchCommitTimer = DispatcherQueue.CreateTimer();
        _pinchCommitTimer.Interval = TimeSpan.FromMilliseconds(140);
        _pinchCommitTimer.IsRepeating = false;
        _pinchCommitTimer.Tick += (_, _) => CommitPinchZoom();

        _resetZoomGuardTimer = DispatcherQueue.CreateTimer();
        _resetZoomGuardTimer.Interval = TimeSpan.FromMilliseconds(150);
        _resetZoomGuardTimer.IsRepeating = false;
        _resetZoomGuardTimer.Tick += (_, _) => _resettingScrollZoom = false;

        _marqueeAutoScrollTimer = DispatcherQueue.CreateTimer();
        _marqueeAutoScrollTimer.Interval = TimeSpan.FromMilliseconds(16);
        _marqueeAutoScrollTimer.IsRepeating = true;
        _marqueeAutoScrollTimer.Tick += MarqueeAutoScrollTimer_Tick;

        _syncingZoomSlider = true;
        try
        {
            InitializeComponent();
        }
        finally
        {
            _syncingZoomSlider = false;
        }

        SyncZoomPercentLabel(_cardWidth);

        PagesGridView.ItemsSource = _cards;
        _cards.CollectionChanged += Cards_CollectionChanged;
        OrganizeRootGrid.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(PagesGridView_PointerWheelChanged), handledEventsToo: false);
        OrganizeRootGrid.RightTapped += OrganizeRootGrid_RightTapped;

        PagesGridHost.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(PagesGridHost_PointerPressed), handledEventsToo: true);
        PagesGridHost.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(PagesGridHost_PointerMoved), handledEventsToo: true);
        PagesGridHost.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(PagesGridHost_PointerReleased), handledEventsToo: true);
        PagesGridHost.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(PagesGridHost_PointerCanceled), handledEventsToo: true);
        PagesGridHost.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(PagesGridHost_PointerCaptureLost), handledEventsToo: true);

        Loaded += OrganizePagesView_Loaded;
        Unloaded += OrganizePagesView_Unloaded;
    }

    private void OrganizePagesView_Loaded(object sender, RoutedEventArgs e)
    {
        SubscribeToXamlRoot();
        EnsureGridScrollViewerAttached();
        var scale = DisplayScaleHelper.GetScaleForElement(this);
        if (Math.Abs(scale - _lastRasterizationScale) > 0.01)
        {
            _lastRasterizationScale = scale;
            _ = RefreshRealizedCardPreviewsAsync();
        }
    }

    private void OrganizePagesView_Unloaded(object sender, RoutedEventArgs e)
    {
        _activeTouchPointerIds.Clear();
        CancelMarqueeSelection();
        UnsubscribeFromXamlRoot();
        DetachGridScrollViewer();
        _previewRefreshTimer.Stop();
        _pinchCommitTimer.Stop();
        _resetZoomGuardTimer.Stop();
    }

    private void PagesGridView_Loaded(object sender, RoutedEventArgs e)
    {
        EnsureGridScrollViewerAttached();
    }

    private void PagesGridView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_gridScrollViewer is null)
            EnsureGridScrollViewerAttached();
    }

    private void EnsureGridScrollViewerAttached()
    {
        if (_gridScrollViewer is not null) return;
        var sv = FindDescendant<ScrollViewer>(PagesGridView);
        if (sv is null) return;

        _gridScrollViewer = sv;
        sv.ZoomMode = ZoomMode.Enabled;
        sv.HorizontalScrollMode = ScrollMode.Auto;
        sv.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
        sv.VerticalScrollMode = ScrollMode.Auto;
        sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        sv.IsZoomInertiaEnabled = false;
        SyncScrollViewerZoomLimits();
        sv.ViewChanged += GridScrollViewer_ViewChanged;
    }

    private void DetachGridScrollViewer()
    {
        UnlockTouchGridScroll();
        if (_gridScrollViewer is not null)
        {
            _gridScrollViewer.ViewChanged -= GridScrollViewer_ViewChanged;
            _gridScrollViewer = null;
        }
        _isPinchZooming = false;
        _resettingScrollZoom = false;
    }

    private void SyncScrollViewerZoomLimits()
    {
        if (_gridScrollViewer is null) return;
        var (minZoom, maxZoom) = DisplayScaleMath.ComputePinchZoomLimits(_cardWidth, MinCardWidth, MaxCardWidth);
        _gridScrollViewer.MinZoomFactor = minZoom;
        _gridScrollViewer.MaxZoomFactor = maxZoom;
    }

    private void GridScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        var sv = _gridScrollViewer;
        if (sv is null) return;

        var zoom = sv.ZoomFactor;
        if (_resettingScrollZoom)
        {
            if (Math.Abs(zoom - 1.0f) < 0.005f || !e.IsIntermediate)
            {
                _resettingScrollZoom = false;
                _resetZoomGuardTimer.Stop();
            }
            return;
        }

        if (!_isPinchZooming && Math.Abs(zoom - 1.0f) <= 0.004f)
            return;

        if (!_isPinchZooming)
        {
            _isPinchZooming = true;
            _pinchBaseCardWidth = _cardWidth;
        }

        var liveWidth = DisplayScaleMath.ComputePinchedCardWidth(_pinchBaseCardWidth, zoom, MinCardWidth, MaxCardWidth);
        _syncingZoomSlider = true;
        try
        {
            CardSizeSlider.Value = liveWidth;
            SyncZoomPercentLabel(liveWidth);
        }
        finally
        {
            _syncingZoomSlider = false;
        }

        if (e.IsIntermediate)
        {
            _pinchCommitTimer.Stop();
            _pinchCommitTimer.Start();
        }
        else
        {
            CommitPinchZoom();
        }
    }

    private void CommitPinchZoom()
    {
        _pinchCommitTimer.Stop();
        if (!_isPinchZooming || _gridScrollViewer is not { } sv) return;

        _isPinchZooming = false;
        var finalWidth = DisplayScaleMath.ComputePinchedCardWidth(_pinchBaseCardWidth, sv.ZoomFactor, MinCardWidth, MaxCardWidth);
        var verticalRatio = sv.ScrollableHeight > 1.0
            ? Math.Clamp(sv.VerticalOffset / sv.ScrollableHeight, 0.0, 1.0)
            : 0.0;

        if (Math.Abs(sv.ZoomFactor - 1.0f) > 0.003f)
        {
            _resettingScrollZoom = true;
            _resetZoomGuardTimer.Stop();
            _resetZoomGuardTimer.Start();
            sv.ChangeView(0.0, null, 1.0f, disableAnimation: true);
        }

        ApplyCardWidth(finalWidth);

        if (verticalRatio > 0.01)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_gridScrollViewer is { } curSv && curSv.ScrollableHeight > 1.0)
                {
                    curSv.ChangeView(0.0, verticalRatio * curSv.ScrollableHeight, null, disableAnimation: true);
                }
            });
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    private void SubscribeToXamlRoot()
    {
        if (ReferenceEquals(_subscribedXamlRoot, XamlRoot)) return;
        UnsubscribeFromXamlRoot();
        if (XamlRoot is not null)
        {
            _subscribedXamlRoot = XamlRoot;
            _subscribedXamlRoot.Changed += XamlRoot_Changed;
        }
    }

    private void UnsubscribeFromXamlRoot()
    {
        if (_subscribedXamlRoot is not null)
        {
            _subscribedXamlRoot.Changed -= XamlRoot_Changed;
            _subscribedXamlRoot = null;
        }
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        var newScale = DisplayScaleMath.NormalizeScale(sender.RasterizationScale);
        if (Math.Abs(newScale - _lastRasterizationScale) > 0.01)
        {
            _lastRasterizationScale = newScale;
            _ = RefreshRealizedCardPreviewsAsync();
        }
    }

    public void StepZoom(double deltaPixels) => ApplyCardWidth(_cardWidth + deltaPixels);
    public void ResetZoom() => ApplyCardWidth(DefaultCardWidth);

    private void SyncZoomPercentLabel(double cardWidth)
    {
        if (ZoomPercentInput is not null)
            ZoomPercentInput.Value = DisplayScaleMath.CardWidthToOrganizeZoomPercent(cardWidth);
    }

    private void ZoomPercentInput_ValueCommitted(double zoomPercent)
    {
        _isPinchZooming = false;
        _pinchCommitTimer?.Stop();
        var targetWidth = DisplayScaleMath.OrganizeZoomPercentToCardWidth(zoomPercent);
        ApplyCardWidth(targetWidth);
        SyncZoomPercentLabel(_cardWidth);
    }

    private void ApplyCardWidth(double targetWidth)
    {
        var clamped = Math.Clamp(Math.Round(targetWidth), MinCardWidth, MaxCardWidth);
        SyncZoomPercentLabel(clamped);
        if (Math.Abs(clamped - _cardWidth) < 0.5) return;

        _cardWidth = clamped;
        if (CardSizeSlider is not null)
        {
            _syncingZoomSlider = true;
            try
            {
                CardSizeSlider.Value = clamped;
            }
            finally
            {
                _syncingZoomSlider = false;
            }
        }

        foreach (var card in _cards)
            card.UpdateScale(_cardWidth);

        SyncScrollViewerZoomLimits();

        _previewRefreshTimer?.Stop();
        _previewRefreshTimer?.Start();
    }

    private void PagesGridView_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled) return;

        var isCtrlDown = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control) ||
            InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!isCtrlDown) return;

        var delta = e.GetCurrentPoint(PagesGridView).Properties.MouseWheelDelta;
        if (delta == 0) return;

        // Smoothly handles discrete mouse wheel notches (+/-120) and Ctrl+Wheel touchpad deltas
        var step = (delta / 120.0) * 24.0;
        if (Math.Abs(step) < 1.0) step = delta > 0 ? 1.0 : -1.0;
        ApplyCardWidth(_cardWidth + step);
        e.Handled = true;
    }

    public event Action? SelectionChanged;
    public event Action<IReadOnlyList<int>>? ReorderRequested;
    public event Action<IReadOnlyList<int>, int>? RotateRequested;
    public event Action<IReadOnlyList<int>>? DuplicateRequested;
    public event Action<IReadOnlyList<int>>? DeleteRequested;
    public event Action<int>? InsertBlankAtRequested;
    public event Action<IReadOnlyList<int>>? ExtractRequested;
    public event Action<int>? OpenPageInReadModeRequested;
    public event Action? InsertPdfRequested;
    public event Action? CropRequested;
    public event Action? ResizeRequested;
    public event Action? CompressRequested;
    public event Action? MergeRequested;
    public event Action? UndoRequested;
    public event Action? RedoRequested;
    public event Action? PrintRequested;

    public IReadOnlyList<int> GetSelectedPageIndices()
    {
        return PagesGridView.SelectedItems
            .OfType<OrganizePageCardItem>()
            .Select(c => c.OriginalPageIndex)
            .Distinct()
            .OrderBy(i => i)
            .ToList();
    }

    public int SelectedCount => PagesGridView.SelectedItems.Count;

    public void Attach(DocumentTabViewModel viewModel)
    {
        Detach();
        _vm = viewModel;
        _vm.DocumentPagesChanged += OnDocumentPagesChanged;
        RefreshCards();
    }

    public void Detach()
    {
        _activeTouchPointerIds.Clear();
        CancelMarqueeSelection();
        UnsubscribeFromXamlRoot();
        DetachGridScrollViewer();
        _previewRefreshTimer.Stop();
        _pinchCommitTimer.Stop();
        _resetZoomGuardTimer.Stop();
        if (_vm is not null)
        {
            _vm.DocumentPagesChanged -= OnDocumentPagesChanged;
            _vm = null;
        }
        _renderEpoch++;
        _isRebuilding = true;
        try
        {
            _cards.Clear();
        }
        finally
        {
            _isRebuilding = false;
        }
    }

    public void RefreshCards(IReadOnlyCollection<int>? restoreSelection = null)
    {
        if (_vm is null) return;
        EnsureGridScrollViewerAttached();
        _renderEpoch++;
        _isRebuilding = true;
        try
        {
            _cards.Clear();
            var pages = _vm.Session.Pages;
            for (var i = 0; i < pages.Count; i++)
            {
                _cards.Add(new OrganizePageCardItem(i, pages[i].WidthPoints, pages[i].HeightPoints, _cardWidth));
            }

            if (restoreSelection is { Count: > 0 })
            {
                var set = new HashSet<int>(restoreSelection);
                foreach (var card in _cards)
                {
                    if (set.Contains(card.OriginalPageIndex))
                        PagesGridView.SelectedItems.Add(card);
                }
            }
        }
        finally
        {
            _isRebuilding = false;
        }

        UpdateStatusHint();
        SelectionChanged?.Invoke();
    }

    public void SelectAll()
    {
        PagesGridView.SelectAll();
        UpdateStatusHint();
        SelectionChanged?.Invoke();
    }

    public void ClearSelection()
    {
        PagesGridView.SelectedItems.Clear();
        UpdateStatusHint();
        SelectionChanged?.Invoke();
    }

    public void SelectOddPages()
    {
        PagesGridView.SelectedItems.Clear();
        for (var i = 0; i < _cards.Count; i += 2)
            PagesGridView.SelectedItems.Add(_cards[i]);
        UpdateStatusHint();
        SelectionChanged?.Invoke();
    }

    public void SelectEvenPages()
    {
        PagesGridView.SelectedItems.Clear();
        for (var i = 1; i < _cards.Count; i += 2)
            PagesGridView.SelectedItems.Add(_cards[i]);
        UpdateStatusHint();
        SelectionChanged?.Invoke();
    }

    public void InvertSelection()
    {
        var currentlySelected = new HashSet<OrganizePageCardItem>(PagesGridView.SelectedItems.OfType<OrganizePageCardItem>());
        PagesGridView.SelectedItems.Clear();
        foreach (var card in _cards)
        {
            if (!currentlySelected.Contains(card))
                PagesGridView.SelectedItems.Add(card);
        }
        UpdateStatusHint();
        SelectionChanged?.Invoke();
    }

    private void OnDocumentPagesChanged()
    {
        DispatcherQueue.TryEnqueue(() => RefreshCards());
    }

    private void Cards_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isRebuilding || _vm is null) return;
        if (e.Action != NotifyCollectionChangedAction.Add && e.Action != NotifyCollectionChangedAction.Move)
            return;

        if (_pendingReorderDispatch) return;
        _pendingReorderDispatch = true;

        DispatcherQueue.TryEnqueue(() =>
        {
            _pendingReorderDispatch = false;
            if (_isRebuilding || _vm is null) return;
            if (_cards.Count != _vm.PageCount) return;

            var newOrder = _cards.Select(c => c.OriginalPageIndex).ToList();
            var isIdentity = true;
            for (var i = 0; i < newOrder.Count; i++)
            {
                if (newOrder[i] != i)
                {
                    isIdentity = false;
                    break;
                }
            }

            if (!isIdentity)
            {
                ReorderRequested?.Invoke(newOrder);
            }
        });
    }

    private void PagesGridView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not FrameworkElement root) return;
        if (root.FindName("CardPreviewImage") is not Image img) return;

        if (args.InRecycleQueue)
        {
            img.Source = null;
            return;
        }

        if (args.Item is not OrganizePageCardItem card) return;

        if (args.Phase == 0)
        {
            img.Source = null;
            args.RegisterUpdateCallback(LoadPreviewAsync);
            args.Handled = true;
        }

        async void LoadPreviewAsync(ListViewBase s, ContainerContentChangingEventArgs e)
        {
            var vm = _vm;
            var epoch = _renderEpoch;
            if (vm is null || e.InRecycleQueue || card.OriginalPageIndex >= vm.Session.PageCount) return;

            try
            {
                var scale = DisplayScaleHelper.GetScaleForElement(this);
                var renderW = DisplayScaleMath.ComputeThumbnailRenderWidthPx(card.PaperWidth, scale, minWidthPx: 200, maxWidthPx: 1024);
                using var bmp = await vm.Session.RenderPageAsync(card.OriginalPageIndex, renderW, ReadingTheme.Light, 0);
                if (e.InRecycleQueue || _vm != vm || epoch != _renderEpoch) return;

                var wb = new WriteableBitmap(bmp.PixelWidth, bmp.PixelHeight);
                using (var stream = wb.PixelBuffer.AsStream())
                {
                    stream.Write(bmp.Pixels);
                }
                wb.Invalidate();
                img.Source = wb;
                img.Tag = bmp.PixelWidth;
            }
            catch
            {
            }
        }
    }

    private async Task RefreshRealizedCardPreviewsAsync()
    {
        var vm = _vm;
        if (vm is null || Visibility != Visibility.Visible || _cards.Count == 0)
            return;

        var epoch = Interlocked.Increment(ref _previewRefreshEpoch);
        var renderEpoch = _renderEpoch;
        var scale = DisplayScaleHelper.GetScaleForElement(this);

        for (var i = 0; i < _cards.Count; i++)
        {
            if (_vm != vm || epoch != _previewRefreshEpoch || renderEpoch != _renderEpoch) return;
            if (PagesGridView.ContainerFromIndex(i) is not GridViewItem container) continue;
            if (container.ContentTemplateRoot is not FrameworkElement root) continue;
            if (root.FindName("CardPreviewImage") is not Image img) continue;

            var card = _cards[i];
            if (card.OriginalPageIndex >= vm.Session.PageCount) continue;

            var targetW = DisplayScaleMath.ComputeThumbnailRenderWidthPx(card.PaperWidth, scale, minWidthPx: 200, maxWidthPx: 1024);
            if (img.Tag is int prevW && Math.Abs(prevW - targetW) <= 36 && img.Source is not null)
                continue;

            try
            {
                using var bmp = await vm.Session.RenderPageAsync(card.OriginalPageIndex, targetW, ReadingTheme.Light, 0);
                if (_vm != vm || epoch != _previewRefreshEpoch || renderEpoch != _renderEpoch) return;

                var wb = new WriteableBitmap(bmp.PixelWidth, bmp.PixelHeight);
                using (var stream = wb.PixelBuffer.AsStream())
                {
                    stream.Write(bmp.Pixels);
                }
                wb.Invalidate();
                img.Source = wb;
                img.Tag = bmp.PixelWidth;
            }
            catch
            {
            }
        }
    }

    private void PagesGridView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRebuilding || _isUpdatingMarqueeSelection) return;
        UpdateStatusHint();
        SelectionChanged?.Invoke();
    }

    private void UpdateStatusHint()
    {
        var total = _cards.Count;
        var sel = PagesGridView.SelectedItems.Count;
        StatusHintText.Text = sel > 0
            ? $"{sel} of {total} {(total == 1 ? "page" : "pages")} selected · Drag any page to reorder · Double-click to open"
            : $"{total} {(total == 1 ? "page" : "pages")} · Drag empty space to box-select · Drag pages to reorder · Ctrl/Shift+Click to multi-select";
    }

    // -------------------------------------------------------------------------
    // Rubber-band marquee drag-selection on empty grid background (mouse, pen & touch)
    // -------------------------------------------------------------------------

    private void LockTouchGridScroll()
    {
        EnsureGridScrollViewerAttached();
        if (_touchMarqueeScrollLocked || _gridScrollViewer is null) return;
        _touchMarqueeScrollLocked = true;
        _gridScrollViewer.VerticalScrollMode = ScrollMode.Disabled;
        _gridScrollViewer.HorizontalScrollMode = ScrollMode.Disabled;
        _gridScrollViewer.ZoomMode = ZoomMode.Disabled;
    }

    private void UnlockTouchGridScroll()
    {
        if (!_touchMarqueeScrollLocked) return;
        _touchMarqueeScrollLocked = false;
        if (_gridScrollViewer is not null)
        {
            _gridScrollViewer.VerticalScrollMode = ScrollMode.Auto;
            _gridScrollViewer.HorizontalScrollMode = ScrollMode.Auto;
            _gridScrollViewer.ZoomMode = ZoomMode.Enabled;
        }
    }

    private void RestoreSelectionIndices(HashSet<int> targetIndices)
    {
        var currentIndices = GetSelectedCardListIndices();
        if (targetIndices.SetEquals(currentIndices))
            return;

        _isUpdatingMarqueeSelection = true;
        try
        {
            foreach (var idx in currentIndices)
            {
                if (!targetIndices.Contains(idx) && idx >= 0 && idx < _cards.Count)
                    PagesGridView.SelectedItems.Remove(_cards[idx]);
            }
            foreach (var idx in targetIndices)
            {
                if (!currentIndices.Contains(idx) && idx >= 0 && idx < _cards.Count)
                    PagesGridView.SelectedItems.Add(_cards[idx]);
            }
        }
        finally
        {
            _isUpdatingMarqueeSelection = false;
        }

        UpdateStatusHint();
        SelectionChanged?.Invoke();
    }

    private bool IsPointerOnInteractiveChild(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null && !ReferenceEquals(cur, PagesGridHost))
        {
            if (cur is GridViewItem or ScrollBar or ButtonBase)
                return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private (double ScrollX, double ScrollY) GetGridScrollOffsets()
    {
        EnsureGridScrollViewerAttached();
        if (_gridScrollViewer is { } sv)
            return (sv.HorizontalOffset, sv.VerticalOffset);
        return (0.0, 0.0);
    }

    private HashSet<int> GetSelectedCardListIndices()
    {
        var set = new HashSet<int>();
        if (PagesGridView.SelectedItems.Count == 0) return set;
        var selectedRefs = new HashSet<OrganizePageCardItem>(PagesGridView.SelectedItems.OfType<OrganizePageCardItem>());
        for (var i = 0; i < _cards.Count; i++)
        {
            if (selectedRefs.Contains(_cards[i]))
                set.Add(i);
        }
        return set;
    }

    private void PagesGridHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var isTouch = e.Pointer.PointerDeviceType == PointerDeviceType.Touch;
        if (isTouch)
        {
            _activeTouchPointerIds.Add(e.Pointer.PointerId);

            // A second finger landed (pinch-to-zoom): abort any touch marquee immediately so
            // native 2-finger pinch-to-zoom takes over seamlessly without stray selection changes.
            if (_activeTouchPointerIds.Count >= 2)
            {
                if (_marqueePointerId.HasValue && _marqueePointerDeviceType == PointerDeviceType.Touch)
                {
                    var shouldRollback = _marqueeActive &&
                        System.Diagnostics.Stopwatch.GetElapsedTime(_marqueePressTimestampTicks).TotalMilliseconds < 450.0;
                    var snapshot = _marqueeInitialSelection;
                    CancelMarqueeSelection();
                    PagesGridHost.ReleasePointerCaptures();
                    if (shouldRollback)
                        RestoreSelectionIndices(snapshot);
                }
                return;
            }
        }

        if (_marqueePointerId.HasValue || _cards.Count == 0) return;

        var pt = e.GetCurrentPoint(PagesGridHost);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
            return;

        if (IsPointerOnInteractiveChild(e.OriginalSource as DependencyObject))
            return;

        var (scrollX, scrollY) = GetGridScrollOffsets();
        var pos = pt.Position;

        _marqueePointerId = e.Pointer.PointerId;
        _marqueePointerDeviceType = e.Pointer.PointerDeviceType;
        _marqueeActive = false;
        _marqueePressTimestampTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _marqueeStartViewportPos = pos;
        _marqueeLastViewportPos = pos;
        _marqueeAnchorContentX = pos.X + scrollX;
        _marqueeAnchorContentY = pos.Y + scrollY;
        _marqueeInitialSelection = GetSelectedCardListIndices();
        _marqueeCtrlHeld = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        _marqueeShiftHeld = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (isTouch)
        {
            LockTouchGridScroll();
            var dmCur = e.OriginalSource as DependencyObject;
            while (dmCur is not null)
            {
                if (dmCur is UIElement uiEl)
                    uiEl.CancelDirectManipulations();
                if (ReferenceEquals(dmCur, PagesGridHost))
                    break;
                dmCur = VisualTreeHelper.GetParent(dmCur);
            }
            _gridScrollViewer?.CancelDirectManipulations();
            PagesGridView.CancelDirectManipulations();
        }
        PagesGridHost.CancelDirectManipulations();
        PagesGridHost.CapturePointer(e.Pointer);
    }

    private void PagesGridHost_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_marqueePointerId.HasValue || e.Pointer.PointerId != _marqueePointerId.Value) return;

        if (_marqueePointerDeviceType == PointerDeviceType.Touch && _activeTouchPointerIds.Count >= 2)
        {
            CancelMarqueeSelection();
            PagesGridHost.ReleasePointerCaptures();
            return;
        }

        var pt = e.GetCurrentPoint(PagesGridHost);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
        {
            FinishMarqueeSelection(e.Pointer, commitClearOnClick: false);
            return;
        }

        var pos = pt.Position;
        _marqueeLastViewportPos = pos;

        if (!_marqueeActive)
        {
            var dx = pos.X - _marqueeStartViewportPos.X;
            var dy = pos.Y - _marqueeStartViewportPos.Y;
            var isTouch = _marqueePointerDeviceType == PointerDeviceType.Touch;
            if (!DisplayScaleMath.HasExceededMarqueeDragThreshold(dx, dy, isTouch))
                return;

            _marqueeActive = true;
            MarqueeSelectionBox.Visibility = Visibility.Visible;
        }

        UpdateMarqueeAutoScrollTimerState(pos);
        UpdateMarqueeVisualAndSelection(pos);
        e.Handled = true;
    }

    private void PagesGridHost_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
            _activeTouchPointerIds.Remove(e.Pointer.PointerId);

        if (!_marqueePointerId.HasValue || e.Pointer.PointerId != _marqueePointerId.Value) return;
        FinishMarqueeSelection(e.Pointer, commitClearOnClick: true);
        e.Handled = true;
    }

    private void PagesGridHost_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
            _activeTouchPointerIds.Remove(e.Pointer.PointerId);

        if (!_marqueePointerId.HasValue || e.Pointer.PointerId != _marqueePointerId.Value) return;
        FinishMarqueeSelection(e.Pointer, commitClearOnClick: false);
    }

    private void PagesGridHost_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_marqueePointerId.HasValue || e.Pointer.PointerId != _marqueePointerId.Value) return;
        CancelMarqueeSelection();
    }

    private void FinishMarqueeSelection(Pointer pointer, bool commitClearOnClick)
    {
        var wasActive = _marqueeActive;
        var hadModifier = _marqueeCtrlHeld || _marqueeShiftHeld;

        CancelMarqueeSelection();
        PagesGridHost.ReleasePointerCapture(pointer);

        if (commitClearOnClick && !wasActive && !hadModifier && PagesGridView.SelectedItems.Count > 0)
        {
            ClearSelection();
        }
    }

    private void CancelMarqueeSelection()
    {
        _marqueePointerId = null;
        _marqueeActive = false;
        _marqueeAutoScrollTimer.Stop();
        UnlockTouchGridScroll();
        if (MarqueeSelectionBox is not null)
        {
            MarqueeSelectionBox.Visibility = Visibility.Collapsed;
            MarqueeSelectionBox.Width = 0;
            MarqueeSelectionBox.Height = 0;
        }
    }

    private double GetMarqueeAutoScrollEdgeZone() =>
        _marqueePointerDeviceType == PointerDeviceType.Touch ? 52.0 : 38.0;

    private void UpdateMarqueeAutoScrollTimerState(Windows.Foundation.Point viewportPos)
    {
        var edgeZone = GetMarqueeAutoScrollEdgeZone();
        var hostH = PagesGridHost.ActualHeight;
        var canScroll = _gridScrollViewer is { ScrollableHeight: > 1.0 } && hostH > edgeZone * 2.0;
        var nearEdge = canScroll && (viewportPos.Y < edgeZone || viewportPos.Y > hostH - edgeZone);
        if (nearEdge)
        {
            if (!_marqueeAutoScrollTimer.IsRunning)
                _marqueeAutoScrollTimer.Start();
        }
        else if (_marqueeAutoScrollTimer.IsRunning)
        {
            _marqueeAutoScrollTimer.Stop();
        }
    }

    private void MarqueeAutoScrollTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!_marqueeActive || _gridScrollViewer is not { } sv || sv.ScrollableHeight <= 1.0)
        {
            _marqueeAutoScrollTimer.Stop();
            return;
        }

        var edgeZone = GetMarqueeAutoScrollEdgeZone();
        var hostH = PagesGridHost.ActualHeight;
        double delta = 0.0;
        if (_marqueeLastViewportPos.Y < edgeZone)
        {
            var t = Math.Clamp((edgeZone - _marqueeLastViewportPos.Y) / edgeZone, 0.0, 1.0);
            delta = -(4.0 + 18.0 * t);
        }
        else if (_marqueeLastViewportPos.Y > hostH - edgeZone)
        {
            var t = Math.Clamp((_marqueeLastViewportPos.Y - (hostH - edgeZone)) / edgeZone, 0.0, 1.0);
            delta = 4.0 + 18.0 * t;
        }
        else
        {
            _marqueeAutoScrollTimer.Stop();
            return;
        }

        var nextOffset = Math.Clamp(sv.VerticalOffset + delta, 0.0, sv.ScrollableHeight);
        if (Math.Abs(nextOffset - sv.VerticalOffset) > 0.25)
        {
            if (!sv.ChangeView(null, nextOffset, null, disableAnimation: true) && _touchMarqueeScrollLocked)
            {
                sv.VerticalScrollMode = ScrollMode.Auto;
                sv.ChangeView(null, nextOffset, null, disableAnimation: true);
                sv.VerticalScrollMode = ScrollMode.Disabled;
            }
            UpdateMarqueeVisualAndSelection(_marqueeLastViewportPos);
        }
    }

    private void UpdateMarqueeVisualAndSelection(Windows.Foundation.Point viewportPos)
    {
        var hostW = PagesGridHost.ActualWidth;
        var hostH = PagesGridHost.ActualHeight;
        if (hostW <= 0 || hostH <= 0) return;

        var (scrollX, scrollY) = GetGridScrollOffsets();
        var clampedX = Math.Clamp(viewportPos.X, 0.0, hostW);
        var clampedY = Math.Clamp(viewportPos.Y, 0.0, hostH);

        var curContentX = clampedX + scrollX;
        var curContentY = clampedY + scrollY;

        var (cLeft, cTop, cWidth, cHeight) = DisplayScaleMath.ComputeMarqueeRect(
            _marqueeAnchorContentX, _marqueeAnchorContentY, curContentX, curContentY);

        var vLeft = Math.Clamp(cLeft - scrollX, 0.0, hostW);
        var vTop = Math.Clamp(cTop - scrollY, 0.0, hostH);
        var vRight = Math.Clamp((cLeft + cWidth) - scrollX, 0.0, hostW);
        var vBottom = Math.Clamp((cTop + cHeight) - scrollY, 0.0, hostH);

        Canvas.SetLeft(MarqueeSelectionBox, vLeft);
        Canvas.SetTop(MarqueeSelectionBox, vTop);
        MarqueeSelectionBox.Width = Math.Max(0.0, vRight - vLeft);
        MarqueeSelectionBox.Height = Math.Max(0.0, vBottom - vTop);

        // Gather realized item bounds in content space and derive uniform wrap-grid geometry
        // so virtualized (scrolled-offscreen) items inside a tall marquee drag are also selected accurately.
        var realizedBounds = new Dictionary<int, Windows.Foundation.Rect>();
        double measuredItemW = _cardWidth;
        double measuredItemH = Math.Round(Math.Max(60.0, _cardWidth - 20.0) * 1.14) + 58.0;
        double originX = 32.0; // GridView Padding.Left (24) + ItemContainer Margin.Left (8)
        double originY = 28.0; // GridView Padding.Top (20) + ItemContainer Margin.Top (8)
        double strideX = _cardWidth + 16.0;
        double strideY = measuredItemH + 16.0;
        var cols = Math.Max(1, (int)Math.Floor((Math.Max(1.0, hostW - 48.0)) / Math.Max(1.0, strideX)));

        for (var i = 0; i < _cards.Count; i++)
        {
            if (PagesGridView.ContainerFromIndex(i) is GridViewItem container &&
                container.ActualWidth > 0 && container.ActualHeight > 0)
            {
                try
                {
                    var vb = container.TransformToVisual(PagesGridHost)
                        .TransformBounds(new Windows.Foundation.Rect(0, 0, container.ActualWidth, container.ActualHeight));
                    var cb = new Windows.Foundation.Rect(vb.X + scrollX, vb.Y + scrollY, vb.Width, vb.Height);
                    realizedBounds[i] = cb;
                    measuredItemW = cb.Width;
                    measuredItemH = cb.Height;
                }
                catch
                {
                }
            }
        }

        if (realizedBounds.Count > 0)
        {
            strideX = measuredItemW + 16.0;
            strideY = measuredItemH + 16.0;
            if (realizedBounds.TryGetValue(0, out var r0))
            {
                originX = r0.X;
                originY = r0.Y;
            }
            // Refine stride & column count from adjacent realized items when available
            foreach (var kvp in realizedBounds)
            {
                var idx = kvp.Key;
                if (realizedBounds.TryGetValue(idx + 1, out var next))
                {
                    if (Math.Abs(next.Y - kvp.Value.Y) < 4.0 && next.X > kvp.Value.X)
                    {
                        strideX = next.X - kvp.Value.X;
                    }
                    else if (next.Y > kvp.Value.Y)
                    {
                        strideY = next.Y - kvp.Value.Y;
                        // idx is last column of its row -> row width is idx % cols + 1
                        var inferredCols = (int)Math.Round((kvp.Value.X - originX) / Math.Max(1.0, strideX)) + 1;
                        if (inferredCols >= 1) cols = inferredCols;
                    }
                }
            }
            if (cols <= 0)
                cols = Math.Max(1, (int)Math.Floor((Math.Max(1.0, hostW - 48.0)) / Math.Max(1.0, strideX)));
        }

        var intersected = new List<int>();
        for (var i = 0; i < _cards.Count; i++)
        {
            double itemL, itemT, itemW, itemH;
            if (realizedBounds.TryGetValue(i, out var rb))
            {
                itemL = rb.X;
                itemT = rb.Y;
                itemW = rb.Width;
                itemH = rb.Height;
            }
            else
            {
                var row = i / cols;
                var col = i % cols;
                itemL = originX + col * strideX;
                itemT = originY + row * strideY;
                itemW = measuredItemW;
                itemH = measuredItemH;
            }

            if (DisplayScaleMath.RectsIntersect(cLeft, cTop, cWidth, cHeight, itemL, itemT, itemW, itemH))
                intersected.Add(i);
        }

        var desiredIndices = DisplayScaleMath.ComputeMarqueeSelectionIndices(
            _marqueeInitialSelection, intersected, _marqueeCtrlHeld, _marqueeShiftHeld);
        RestoreSelectionIndices(desiredIndices);
    }

    private void CardSizeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingZoomSlider) return;
        _isPinchZooming = false;
        _pinchCommitTimer?.Stop();
        ApplyCardWidth(e.NewValue);
    }

    private IReadOnlyList<int> ResolveActionTargets(int clickedPageIndex)
    {
        var selected = GetSelectedPageIndices();
        if (selected.Count > 0 && selected.Contains(clickedPageIndex))
            return selected;
        return new[] { clickedPageIndex };
    }

    private void CardContextFlyout_Opening(object sender, object e)
    {
        if (sender is MenuFlyout flyout)
            SystemEffectsService.ApplyToFlyout(flyout);
    }

    private void PageCard_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_vm is null || sender is not FrameworkElement fe || fe.Tag is not int idx) return;
        var targets = ResolveActionTargets(idx);
        var flyout = ContextMenuBuilder.BuildOrganizeCardMenu(
            _vm,
            openInRead: () => OpenPageInReadModeRequested?.Invoke(idx),
            rotateLeft: () => RotateRequested?.Invoke(targets, -90),
            rotateRight: () => RotateRequested?.Invoke(targets, 90),
            duplicate: () => DuplicateRequested?.Invoke(targets),
            delete: () => DeleteRequested?.Invoke(targets),
            insertBefore: () => InsertBlankAtRequested?.Invoke(idx),
            insertAfter: () => InsertBlankAtRequested?.Invoke(idx + 1),
            insertPdf: () => InsertPdfRequested?.Invoke(),
            extractSelected: () => ExtractRequested?.Invoke(targets),
            cropPages: () => CropRequested?.Invoke(),
            resizePages: () => ResizeRequested?.Invoke(),
            compressPdf: () => CompressRequested?.Invoke(),
            selectAll: SelectAll,
            clearSelection: ClearSelection,
            undo: () => UndoRequested?.Invoke(),
            redo: () => RedoRequested?.Invoke(),
            print: () => PrintRequested?.Invoke());

        flyout.ShowAt(fe, new FlyoutShowOptions { Position = e.GetPosition(fe) });
        e.Handled = true;
    }

    private void OrganizeRootGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.Handled || _vm is null) return;
        if (_marqueeActive)
        {
            e.Handled = true;
            return;
        }
        if (_marqueePointerId.HasValue)
        {
            CancelMarqueeSelection();
            PagesGridHost.ReleasePointerCaptures();
        }
        var flyout = ContextMenuBuilder.BuildOrganizeBackgroundMenu(
            _vm,
            insertBlank: () => InsertBlankAtRequested?.Invoke(_cards.Count),
            insertPdf: () => InsertPdfRequested?.Invoke(),
            mergeSplit: () => MergeRequested?.Invoke(),
            selectAll: SelectAll,
            clearSelection: ClearSelection,
            undo: () => UndoRequested?.Invoke(),
            redo: () => RedoRequested?.Invoke());

        flyout.ShowAt(OrganizeRootGrid, new FlyoutShowOptions { Position = e.GetPosition(OrganizeRootGrid) });
        e.Handled = true;
    }

    private void PageCard_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is int idx)
            OpenPageInReadModeRequested?.Invoke(idx);
    }

    private void ContextOpenPage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is int idx)
            OpenPageInReadModeRequested?.Invoke(idx);
    }

    private void CardRotateLeft_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is int idx)
            RotateRequested?.Invoke(ResolveActionTargets(idx), -90);
    }

    private void CardRotateRight_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is int idx)
            RotateRequested?.Invoke(ResolveActionTargets(idx), 90);
    }

    private void CardDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is int idx)
            DuplicateRequested?.Invoke(ResolveActionTargets(idx));
    }

    private void CardDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is int idx)
            DeleteRequested?.Invoke(ResolveActionTargets(idx));
    }

    private void ContextInsertBefore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is int idx)
            InsertBlankAtRequested?.Invoke(idx);
    }

    private void ContextInsertAfter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is int idx)
            InsertBlankAtRequested?.Invoke(idx + 1);
    }

    private void ContextExtract_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is int idx)
            ExtractRequested?.Invoke(ResolveActionTargets(idx));
    }
}
