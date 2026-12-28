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
        var clamped = Math.Clamp(cardWidth, 120.0, 320.0);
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
    private double _cardWidth = 188.0;
    private const double MinCardWidth = 120.0;
    private const double MaxCardWidth = 320.0;
    private const double DefaultCardWidth = 188.0;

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

        _syncingZoomSlider = true;
        try
        {
            InitializeComponent();
        }
        finally
        {
            _syncingZoomSlider = false;
        }

        PagesGridView.ItemsSource = _cards;
        _cards.CollectionChanged += Cards_CollectionChanged;
        OrganizeRootGrid.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(PagesGridView_PointerWheelChanged), handledEventsToo: false);
        OrganizeRootGrid.RightTapped += OrganizeRootGrid_RightTapped;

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

    private void ApplyCardWidth(double targetWidth)
    {
        var clamped = Math.Clamp(Math.Round(targetWidth), MinCardWidth, MaxCardWidth);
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
        if (_isRebuilding) return;
        UpdateStatusHint();
        SelectionChanged?.Invoke();
    }

    private void UpdateStatusHint()
    {
        var total = _cards.Count;
        var sel = PagesGridView.SelectedItems.Count;
        StatusHintText.Text = sel > 0
            ? $"{sel} of {total} {(total == 1 ? "page" : "pages")} selected · Drag any page to reorder · Double-click to open"
            : $"{total} {(total == 1 ? "page" : "pages")} · Drag pages to reorder · Ctrl+Click or Shift+Click to multi-select";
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
