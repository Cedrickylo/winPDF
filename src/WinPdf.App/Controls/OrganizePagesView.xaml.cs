using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Runtime.InteropServices.WindowsRuntime;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.Core.Models;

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
    private double _cardWidth = 188.0;
    private const double MinCardWidth = 120.0;
    private const double MaxCardWidth = 320.0;
    private const double DefaultCardWidth = 188.0;

    public OrganizePagesView()
    {
        InitializeComponent();
        PagesGridView.ItemsSource = _cards;
        _cards.CollectionChanged += Cards_CollectionChanged;
        OrganizeRootGrid.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(PagesGridView_PointerWheelChanged), handledEventsToo: true);
        OrganizeRootGrid.AddHandler(UIElement.ManipulationDeltaEvent, new ManipulationDeltaEventHandler(OrganizeRootGrid_ManipulationDelta), handledEventsToo: true);
    }

    public void StepZoom(double deltaPixels) => ApplyCardWidth(_cardWidth + deltaPixels);
    public void ResetZoom() => ApplyCardWidth(DefaultCardWidth);

    private void ApplyCardWidth(double targetWidth)
    {
        var clamped = Math.Clamp(Math.Round(targetWidth), MinCardWidth, MaxCardWidth);
        if (Math.Abs(clamped - _cardWidth) < 0.5) return;

        _cardWidth = clamped;
        _syncingZoomSlider = true;
        try
        {
            CardSizeSlider.Value = clamped;
        }
        finally
        {
            _syncingZoomSlider = false;
        }

        foreach (var card in _cards)
            card.UpdateScale(_cardWidth);
    }

    private void PagesGridView_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var isCtrlDown = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control) ||
            InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!isCtrlDown) return;

        var delta = e.GetCurrentPoint(PagesGridView).Properties.MouseWheelDelta;
        if (delta == 0) return;

        // Works smoothly for both discrete mouse wheel notches (+/-120) and precision trackpad pinch deltas
        var step = (delta / 120.0) * 24.0;
        if (Math.Abs(step) < 1.0) step = delta > 0 ? 1.0 : -1.0;
        ApplyCardWidth(_cardWidth + step);
        e.Handled = true;
    }

    private void OrganizeRootGrid_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        var scale = e.Delta.Scale;
        if (Math.Abs(scale - 1.0f) < 0.001f) return;

        ApplyCardWidth(_cardWidth * scale);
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
                var renderW = Math.Clamp((int)Math.Round(card.PaperWidth * 1.8), 220, 520);
                using var bmp = await vm.Session.RenderPageAsync(card.OriginalPageIndex, renderW, ReadingTheme.Light, 0);
                if (e.InRecycleQueue || _vm != vm || epoch != _renderEpoch) return;

                var wb = new WriteableBitmap(bmp.PixelWidth, bmp.PixelHeight);
                using (var stream = wb.PixelBuffer.AsStream())
                {
                    stream.Write(bmp.Pixels);
                }
                wb.Invalidate();
                img.Source = wb;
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
