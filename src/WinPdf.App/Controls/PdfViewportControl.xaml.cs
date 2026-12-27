using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.Core.Models;
using WinPdf.Core.Services;

namespace WinPdf.App.Controls;

public sealed partial class PdfViewportControl : UserControl
{
    private const double SingleBasePageWidth = 820.0;
    private const double SpreadBasePageWidth = 560.0;
    private const double PageSpacing = 14.0;
    private const double SpreadGap = 12.0;
    private const double HostPaddingX = 24.0;
    private const double HostPaddingY = 18.0;

    private DocumentTabViewModel? _viewModel;
    private readonly List<PageSlot> _slots = [];
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _zoomSettleTimer;

    private bool _isPanning;
    private Point _panStartPoint;
    private double _panStartH;
    private double _panStartV;
    private float _lastZoomRendered = 1.0f;
    private long _renderEpoch;
    private CancellationTokenSource? _reflowCts;

    public PdfViewportControl()
    {
        InitializeComponent();

        _zoomSettleTimer = DispatcherQueue.CreateTimer();
        _zoomSettleTimer.Interval = TimeSpan.FromMilliseconds(90);
        _zoomSettleTimer.IsRepeating = false;
        _zoomSettleTimer.Tick += (_, _) => _ = RefreshVisiblePagesAsync(forceRerender: true);
    }

    public event Action<int, PdfNormalizedRect>? CommentSpotClicked;

    public void Attach(DocumentTabViewModel viewModel)
    {
        Detach();
        _viewModel = viewModel;
        _viewModel.NavigationRequested += OnNavigationRequested;
        _viewModel.SearchMatchFocused += OnSearchMatchFocused;
        _viewModel.AnnotationFocused += OnAnnotationFocused;
        _viewModel.VisualOptionsChanged += OnVisualOptionsChanged;
        _viewModel.LayoutOptionsChanged += OnLayoutOptionsChanged;
        _viewModel.InteractiveOverlaysChanged += OnInteractiveOverlaysChanged;

        RebuildLayout();
    }

    public void ResumeIfNeeded()
    {
        if (_viewModel is null) return;
        if (_viewModel.LayoutMode == PageLayoutMode.Reflow)
        {
            if (ReflowHost.Children.Count == 0)
            {
                _ = LoadReflowViewAsync();
            }
            return;
        }

        if (_slots.Count == 0 && _viewModel.PageCount > 0)
        {
            RebuildPageSlots();
        }
        _ = RefreshVisiblePagesAsync(forceRerender: true);
    }

    public void Detach()
    {
        _zoomSettleTimer.Stop();
        _reflowCts?.Cancel();
        _reflowCts?.Dispose();
        _reflowCts = null;

        if (_viewModel is not null)
        {
            _viewModel.NavigationRequested -= OnNavigationRequested;
            _viewModel.SearchMatchFocused -= OnSearchMatchFocused;
            _viewModel.AnnotationFocused -= OnAnnotationFocused;
            _viewModel.VisualOptionsChanged -= OnVisualOptionsChanged;
            _viewModel.LayoutOptionsChanged -= OnLayoutOptionsChanged;
            _viewModel.InteractiveOverlaysChanged -= OnInteractiveOverlaysChanged;
            _viewModel = null;
        }

        ClearAllSlots();
        ReflowHost.Children.Clear();
    }

    public void SetZoom(float targetZoom)
    {
        var clamped = Math.Clamp(targetZoom, 0.25f, 5.0f);
        if (_viewModel?.LayoutMode == PageLayoutMode.Reflow)
        {
            _viewModel.ZoomFactor = clamped;
            ApplyReflowFontScale();
            return;
        }

        var prevZoom = ViewportScroll.ZoomFactor;
        if (Math.Abs(clamped - prevZoom) < 0.001f) return;

        var ratio = clamped / prevZoom;
        var centerH = (ViewportScroll.HorizontalOffset + ViewportScroll.ViewportWidth * 0.5) * ratio - ViewportScroll.ViewportWidth * 0.5;
        var centerV = (ViewportScroll.VerticalOffset + ViewportScroll.ViewportHeight * 0.5) * ratio - ViewportScroll.ViewportHeight * 0.5;

        ViewportScroll.ChangeView(Math.Max(0, centerH), Math.Max(0, centerV), clamped, disableAnimation: false);
    }

    public void StepZoom(float delta)
    {
        var current = _viewModel?.LayoutMode == PageLayoutMode.Reflow
            ? _viewModel.ZoomFactor
            : ViewportScroll.ZoomFactor;
        SetZoom(current + delta);
    }

    public void FitWidth()
    {
        if (_viewModel is null) return;
        if (_viewModel.LayoutMode == PageLayoutMode.Reflow)
        {
            SetZoom(1.0f);
            return;
        }

        if (_slots.Count == 0 || ViewportScroll.ViewportWidth <= 40) return;
        var currentIdx = Math.Clamp(_viewModel.CurrentPageNumber - 1, 0, _slots.Count - 1);
        var isSpread = _viewModel.LayoutMode is PageLayoutMode.Double or PageLayoutMode.Cover;
        var targetWidth = isSpread
            ? (_slots[currentIdx].LogicalWidth * 2 + SpreadGap)
            : _slots[currentIdx].LogicalWidth;

        var target = (float)((ViewportScroll.ViewportWidth - 56.0) / Math.Max(100.0, targetWidth));
        SetZoom(target);
    }

    public void FitPage()
    {
        if (_viewModel is null) return;
        if (_viewModel.LayoutMode == PageLayoutMode.Reflow)
        {
            SetZoom(1.0f);
            return;
        }

        if (_slots.Count == 0 || ViewportScroll.ViewportWidth <= 40 || ViewportScroll.ViewportHeight <= 40) return;
        var currentIdx = Math.Clamp(_viewModel.CurrentPageNumber - 1, 0, _slots.Count - 1);
        var slot = _slots[currentIdx];
        var isSpread = _viewModel.LayoutMode is PageLayoutMode.Double or PageLayoutMode.Cover;
        var totalW = isSpread ? (slot.LogicalWidth * 2 + SpreadGap) : slot.LogicalWidth;

        var zx = (ViewportScroll.ViewportWidth - 56.0) / Math.Max(100.0, totalW);
        var zy = (ViewportScroll.ViewportHeight - 40.0) / Math.Max(100.0, slot.LogicalHeight);
        SetZoom((float)Math.Min(zx, zy));
    }

    public void ScrollToPage(int pageIndex)
    {
        if (_viewModel?.LayoutMode == PageLayoutMode.Reflow)
        {
            if (pageIndex >= 0 && pageIndex < ReflowHost.Children.Count && ReflowHost.Children[pageIndex] is FrameworkElement fe)
            {
                fe.StartBringIntoView();
            }
            return;
        }

        if ((uint)pageIndex >= (uint)_slots.Count) return;
        var slot = _slots[pageIndex];
        var zoom = ViewportScroll.ZoomFactor;
        if (_viewModel?.IsVerticalScrolling == false)
        {
            ViewportScroll.ChangeView(Math.Max(0, (slot.LeftX - 16.0) * zoom), null, null, disableAnimation: false);
        }
        else
        {
            ViewportScroll.ChangeView(null, Math.Max(0, (slot.TopY - 8.0) * zoom), null, disableAnimation: false);
        }
    }

    private void OnNavigationRequested(int pageIndex) => ScrollToPage(pageIndex);

    private void OnSearchMatchFocused(SearchMatch match)
    {
        if (_viewModel?.LayoutMode == PageLayoutMode.Reflow)
        {
            ScrollToPage(match.PageIndex);
            return;
        }

        if ((uint)match.PageIndex >= (uint)_slots.Count) return;
        var slot = _slots[match.PageIndex];
        double matchOffsetY = 0;
        if (match.Rects.Count > 0)
        {
            var r = TransformRect(match.Rects[0], _viewModel?.RotationSteps ?? 0);
            matchOffsetY = r.Y * slot.LogicalHeight;
        }

        var zoom = ViewportScroll.ZoomFactor;
        if (_viewModel?.IsVerticalScrolling == false)
        {
            ViewportScroll.ChangeView(Math.Max(0, (slot.LeftX - 16.0) * zoom), null, null, disableAnimation: false);
        }
        else
        {
            var targetV = Math.Max(0, (slot.TopY + matchOffsetY) * zoom - ViewportScroll.ViewportHeight * 0.35);
            ViewportScroll.ChangeView(null, targetV, null, disableAnimation: false);
        }

        RedrawAllVisibleHighlights();
    }

    private void OnAnnotationFocused(PdfAnnotationSummary annotation)
    {
        ScrollToPage(annotation.PageIndex);
        RedrawAllVisibleHighlights();
    }

    private void OnInteractiveOverlaysChanged()
    {
        if (_viewModel is null || _slots.Count == 0 || _viewModel.LayoutMode == PageLayoutMode.Reflow) return;
        var (first, last) = GetVisiblePageRange();
        for (var i = Math.Max(0, first - 1); i <= Math.Min(_slots.Count - 1, last + 1); i++)
        {
            PopulateInteractiveLayer(_slots[i], _viewModel);
        }
    }

    private void OnLayoutOptionsChanged()
    {
        var currentPage = Math.Max(0, (_viewModel?.CurrentPageNumber ?? 1) - 1);
        RebuildLayout();
        ScrollToPage(currentPage);
    }

    private void OnVisualOptionsChanged()
    {
        ApplyThemeBackground();
        if (_viewModel is null) return;

        if (_viewModel.LayoutMode == PageLayoutMode.Reflow)
        {
            ApplyReflowTheme();
            return;
        }

        foreach (var slot in _slots)
        {
            slot.PaperBorder.Background = GetPaperBrush(_viewModel.ReadingTheme, _viewModel.CustomColorPalette);
            slot.LastRenderedWidth = 0;
        }

        RedrawAllVisibleHighlights();
        _ = RefreshVisiblePagesAsync(forceRerender: true);
    }

    private void RebuildLayout()
    {
        ApplyThemeBackground();
        if (_viewModel is null) return;

        if (_viewModel.LayoutMode == PageLayoutMode.Reflow)
        {
            ViewportScroll.Visibility = Visibility.Collapsed;
            ReflowScroll.Visibility = Visibility.Visible;
            ClearAllSlots();
            _viewModel.Cache.InvalidateAll();
            _ = LoadReflowViewAsync();
            return;
        }

        _reflowCts?.Cancel();
        ReflowScroll.Visibility = Visibility.Collapsed;
        ViewportScroll.Visibility = Visibility.Visible;

        RebuildPageSlots();
        _ = RefreshVisiblePagesAsync(forceRerender: true);
    }

    private async Task LoadReflowViewAsync()
    {
        var vm = _viewModel;
        if (vm is null) return;

        _reflowCts?.Cancel();
        _reflowCts?.Dispose();
        _reflowCts = new CancellationTokenSource();
        var ct = _reflowCts.Token;

        ReflowHost.Children.Clear();
        var paper = GetPaperBrush(vm.ReadingTheme, vm.CustomColorPalette);
        var fg = GetForegroundBrush(vm.ReadingTheme, vm.CustomColorPalette);
        var borderBrush = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128));
        var fontSize = Math.Clamp(15.0 * vm.ZoomFactor, 11.0, 32.0);

        for (var i = 0; i < vm.PageCount; i++)
        {
            if (ct.IsCancellationRequested || _viewModel != vm) return;
            var text = await vm.Session.ExtractPageTextAsync(i, ct);
            if (ct.IsCancellationRequested || _viewModel != vm) return;

            var card = new Border
            {
                Background = paper,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(28, 22, 28, 24)
            };

            var stack = new StackPanel { Spacing = 10 };
            stack.Children.Add(new TextBlock
            {
                Text = $"Page {i + 1}",
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Opacity = 0.6,
                Foreground = fg
            });

            stack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(text) ? "(No selectable text on this page)" : text.Trim(),
                FontSize = fontSize,
                LineHeight = fontSize * 1.55,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = fg,
                Tag = "ReflowBody"
            });

            card.Child = stack;
            ReflowHost.Children.Add(card);
        }
    }

    private void ApplyReflowTheme()
    {
        if (_viewModel is null) return;
        var paper = GetPaperBrush(_viewModel.ReadingTheme, _viewModel.CustomColorPalette);
        var fg = GetForegroundBrush(_viewModel.ReadingTheme, _viewModel.CustomColorPalette);

        foreach (var child in ReflowHost.Children.OfType<Border>())
        {
            child.Background = paper;
            if (child.Child is StackPanel sp)
            {
                foreach (var tb in sp.Children.OfType<TextBlock>())
                    tb.Foreground = fg;
            }
        }
    }

    private void ApplyReflowFontScale()
    {
        if (_viewModel is null) return;
        var fontSize = Math.Clamp(15.0 * _viewModel.ZoomFactor, 11.0, 32.0);
        foreach (var child in ReflowHost.Children.OfType<Border>())
        {
            if (child.Child is StackPanel sp)
            {
                foreach (var tb in sp.Children.OfType<TextBlock>())
                {
                    if (tb.Tag as string == "ReflowBody")
                    {
                        tb.FontSize = fontSize;
                        tb.LineHeight = fontSize * 1.55;
                    }
                }
            }
        }
    }

    private void ApplyThemeBackground()
    {
        var theme = _viewModel?.ReadingTheme ?? ReadingTheme.Light;
        var custom = _viewModel?.CustomColorPalette ?? ReadingColorPalette.DefaultCustom;

        if (theme == ReadingTheme.Light)
        {
            // Clear local value so XAML {ThemeResource SolidBackgroundFillColorSecondaryBrush} tracks Light/Dark live!
            RootGrid.ClearValue(Panel.BackgroundProperty);
            return;
        }

        RootGrid.Background = theme switch
        {
            ReadingTheme.Dark => new SolidColorBrush(Color.FromArgb(255, 22, 22, 24)),
            ReadingTheme.Sepia => new SolidColorBrush(Color.FromArgb(255, 232, 222, 200)),
            ReadingTheme.Custom => new SolidColorBrush(DarkenColor(FromArgb(custom.BackgroundArgb), 0.85)),
            _ => null
        };
    }

    private static SolidColorBrush GetPaperBrush(ReadingTheme theme, ReadingColorPalette custom) => theme switch
    {
        ReadingTheme.Dark => new SolidColorBrush(Color.FromArgb(255, 30, 30, 30)),
        ReadingTheme.Sepia => new SolidColorBrush(Color.FromArgb(255, 246, 237, 217)),
        ReadingTheme.Custom => new SolidColorBrush(FromArgb(custom.BackgroundArgb)),
        _ => new SolidColorBrush(Colors.White)
    };

    private static SolidColorBrush GetForegroundBrush(ReadingTheme theme, ReadingColorPalette custom) => theme switch
    {
        ReadingTheme.Dark => new SolidColorBrush(Color.FromArgb(255, 230, 230, 230)),
        ReadingTheme.Sepia => new SolidColorBrush(Color.FromArgb(255, 58, 46, 32)),
        ReadingTheme.Custom => new SolidColorBrush(FromArgb(custom.ForegroundArgb)),
        _ => new SolidColorBrush(Color.FromArgb(255, 28, 28, 30))
    };

    private static Color FromArgb(uint argb) => Color.FromArgb(
        (byte)((argb >> 24) & 0xFF),
        (byte)((argb >> 16) & 0xFF),
        (byte)((argb >> 8) & 0xFF),
        (byte)(argb & 0xFF));

    private static Color DarkenColor(Color c, double factor) => Color.FromArgb(
        255,
        (byte)Math.Clamp(c.R * factor, 0, 255),
        (byte)Math.Clamp(c.G * factor, 0, 255),
        (byte)Math.Clamp(c.B * factor, 0, 255));

    private void RebuildPageSlots()
    {
        ClearAllSlots();
        if (_viewModel is null) return;

        var rotOdd = (_viewModel.RotationSteps & 1) == 1;
        var isVertical = _viewModel.IsVerticalScrolling;
        var layout = _viewModel.LayoutMode;
        var baseWidth = layout is PageLayoutMode.Double or PageLayoutMode.Cover
            ? SpreadBasePageWidth
            : SingleBasePageWidth;

        PagesHost.Orientation = isVertical ? Orientation.Vertical : Orientation.Horizontal;
        PagesHost.HorizontalAlignment = isVertical ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        PagesHost.VerticalAlignment = isVertical ? VerticalAlignment.Top : VerticalAlignment.Center;

        var paperBrush = GetPaperBrush(_viewModel.ReadingTheme, _viewModel.CustomColorPalette);
        var borderBrush = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128));

        var groups = new List<List<int>>();
        var total = _viewModel.Session.Pages.Count;
        var i = 0;
        if (layout == PageLayoutMode.Cover && total > 0)
        {
            groups.Add([0]);
            i = 1;
        }

        while (i < total)
        {
            if (layout is PageLayoutMode.Double or PageLayoutMode.Cover && i + 1 < total)
            {
                groups.Add([i, i + 1]);
                i += 2;
            }
            else
            {
                groups.Add([i]);
                i += 1;
            }
        }

        double cursorX = HostPaddingX;
        double cursorY = HostPaddingY;

        foreach (var group in groups)
        {
            if (group.Count == 1)
            {
                var slot = CreateSlot(group[0], baseWidth, rotOdd, paperBrush, borderBrush, cursorX, cursorY);
                PagesHost.Children.Add(slot.PaperBorder);
                _slots.Add(slot);

                if (isVertical) cursorY += slot.LogicalHeight + PageSpacing;
                else cursorX += slot.LogicalWidth + PageSpacing;
            }
            else
            {
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Spacing = SpreadGap
                };

                var leftSlot = CreateSlot(group[0], baseWidth, rotOdd, paperBrush, borderBrush, cursorX, cursorY);
                var rightSlot = CreateSlot(group[1], baseWidth, rotOdd, paperBrush, borderBrush, cursorX + leftSlot.LogicalWidth + SpreadGap, cursorY);

                row.Children.Add(leftSlot.PaperBorder);
                row.Children.Add(rightSlot.PaperBorder);
                PagesHost.Children.Add(row);

                _slots.Add(leftSlot);
                _slots.Add(rightSlot);

                var groupH = Math.Max(leftSlot.LogicalHeight, rightSlot.LogicalHeight);
                var groupW = leftSlot.LogicalWidth + SpreadGap + rightSlot.LogicalWidth;
                if (isVertical) cursorY += groupH + PageSpacing;
                else cursorX += groupW + PageSpacing;
            }
        }
    }

    private PageSlot CreateSlot(
        int pageIndex,
        double baseWidth,
        bool rotOdd,
        Brush paperBrush,
        Brush borderBrush,
        double leftX,
        double topY)
    {
        var info = _viewModel!.Session.Pages[pageIndex];
        var logicalW = rotOdd ? info.HeightPoints : info.WidthPoints;
        var logicalH = rotOdd ? info.WidthPoints : info.HeightPoints;
        var ratio = logicalH / Math.Max(1.0, logicalW);

        var width = baseWidth;
        var height = Math.Round(baseWidth * ratio);

        var img = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        var highlights = new Canvas
        {
            IsHitTestVisible = false,
            Width = width,
            Height = height
        };

        var interactive = new Canvas
        {
            Width = width,
            Height = height
        };

        var grid = new Grid { Width = width, Height = height };
        grid.Children.Add(img);
        grid.Children.Add(highlights);
        grid.Children.Add(interactive);

        var border = new Border
        {
            Width = width,
            Height = height,
            Background = paperBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            Child = grid
        };

        var slot = new PageSlot(pageIndex, leftX, topY, width, height, rotOdd, border, img, highlights, interactive);
        grid.Tapped += (_, e) =>
        {
            if (_viewModel is null || !_viewModel.IsCommentToolActive) return;
            var pos = e.GetPosition(grid);
            var nx = Math.Clamp(pos.X / slot.LogicalWidth, 0.01, 0.94);
            var ny = Math.Clamp(pos.Y / slot.LogicalHeight, 0.01, 0.94);
            CommentSpotClicked?.Invoke(slot.PageIndex, new PdfNormalizedRect(nx, ny, 0.035, 0.035));
            e.Handled = true;
        };

        return slot;
    }

    private void ClearAllSlots()
    {
        foreach (var slot in _slots)
        {
            slot.Image.Source = null;
            slot.Highlights.Children.Clear();
            slot.Interactive.Children.Clear();
        }
        _slots.Clear();
        PagesHost.Children.Clear();
    }

    private void ViewportScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_viewModel is null || _slots.Count == 0 || _viewModel.LayoutMode == PageLayoutMode.Reflow) return;

        var zoom = ViewportScroll.ZoomFactor;
        if (Math.Abs(_viewModel.ZoomFactor - zoom) > 0.002f)
            _viewModel.ZoomFactor = zoom;

        UpdateCurrentPageIndicator();

        var zoomChanged = Math.Abs(zoom - _lastZoomRendered) > 0.03f;
        if (zoomChanged && e.IsIntermediate)
        {
            _zoomSettleTimer.Stop();
            _zoomSettleTimer.Start();
            _ = RefreshVisiblePagesAsync(forceRerender: false);
        }
        else if (zoomChanged)
        {
            _zoomSettleTimer.Stop();
            _ = RefreshVisiblePagesAsync(forceRerender: true);
        }
        else
        {
            _ = RefreshVisiblePagesAsync(forceRerender: false);
        }
    }

    private void ViewportScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_viewModel is not null && _slots.Count > 0 && _viewModel.LayoutMode != PageLayoutMode.Reflow)
            _ = RefreshVisiblePagesAsync(forceRerender: false);
    }

    private void ViewportScroll_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        var delta = e.GetCurrentPoint(ViewportScroll).Properties.MouseWheelDelta;

        if (ctrlState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            StepZoom(delta > 0 ? 0.15f : -0.15f);
            e.Handled = true;
            return;
        }

        if (_viewModel?.IsVerticalScrolling == false)
        {
            var nextH = Math.Clamp(ViewportScroll.HorizontalOffset - delta * 1.1, 0, ViewportScroll.ScrollableWidth);
            ViewportScroll.ChangeView(nextH, null, null, disableAnimation: true);
            e.Handled = true;
        }
    }

    private void ViewportScroll_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_viewModel is null || _viewModel.ActiveMode != AppWorkspaceMode.Read || _viewModel.IsCommentToolActive) return;
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;

        // Do not hijack left-click when interacting with overlaid form controls
        if (e.OriginalSource is Control) return;

        var pt = e.GetCurrentPoint(ViewportScroll);
        if (!pt.Properties.IsLeftButtonPressed) return;

        _isPanning = true;
        _panStartPoint = pt.Position;
        _panStartH = ViewportScroll.HorizontalOffset;
        _panStartV = ViewportScroll.VerticalOffset;
        ViewportScroll.CapturePointer(e.Pointer);
    }

    private void ViewportScroll_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPanning) return;
        var pt = e.GetCurrentPoint(ViewportScroll).Position;
        var dx = pt.X - _panStartPoint.X;
        var dy = pt.Y - _panStartPoint.Y;
        ViewportScroll.ChangeView(
            Math.Max(0, _panStartH - dx),
            Math.Max(0, _panStartV - dy),
            null,
            disableAnimation: true);
    }

    private void ViewportScroll_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPanning) return;
        _isPanning = false;
        ViewportScroll.ReleasePointerCapture(e.Pointer);
    }

    private (int First, int Last) GetVisiblePageRange()
    {
        if (_slots.Count == 0) return (0, -1);

        var zoom = Math.Max(0.1, ViewportScroll.ZoomFactor);
        var isVertical = _viewModel?.IsVerticalScrolling != false;

        if (isVertical)
        {
            var topUnscaled = ViewportScroll.VerticalOffset / zoom;
            var bottomUnscaled = (ViewportScroll.VerticalOffset + Math.Max(400, ViewportScroll.ViewportHeight)) / zoom;

            int first = -1, last = -1;
            for (var i = 0; i < _slots.Count; i++)
            {
                var s = _slots[i];
                if (s.TopY + s.LogicalHeight >= topUnscaled && s.TopY <= bottomUnscaled)
                {
                    if (first == -1) first = i;
                    last = i;
                }
                else if (first != -1 && s.TopY > bottomUnscaled) break;
            }
            return first == -1 ? (0, Math.Min(1, _slots.Count - 1)) : (first, last);
        }
        else
        {
            var leftUnscaled = ViewportScroll.HorizontalOffset / zoom;
            var rightUnscaled = (ViewportScroll.HorizontalOffset + Math.Max(400, ViewportScroll.ViewportWidth)) / zoom;

            int first = -1, last = -1;
            for (var i = 0; i < _slots.Count; i++)
            {
                var s = _slots[i];
                if (s.LeftX + s.LogicalWidth >= leftUnscaled && s.LeftX <= rightUnscaled)
                {
                    if (first == -1) first = i;
                    last = i;
                }
                else if (first != -1 && s.LeftX > rightUnscaled) break;
            }
            return first == -1 ? (0, Math.Min(1, _slots.Count - 1)) : (first, last);
        }
    }

    private void UpdateCurrentPageIndicator()
    {
        if (_viewModel is null || _slots.Count == 0) return;

        var (first, _) = GetVisiblePageRange();
        var oneBased = Math.Clamp(first + 1, 1, _slots.Count);
        if (_viewModel.CurrentPageNumber != oneBased)
            _viewModel.CurrentPageNumber = oneBased;
    }

    private async Task RefreshVisiblePagesAsync(bool forceRerender)
    {
        var vm = _viewModel;
        if (vm is null || _slots.Count == 0 || vm.LayoutMode == PageLayoutMode.Reflow) return;

        var (first, last) = GetVisiblePageRange();
        if (last < first) return;

        var evicted = vm.Cache.TrimToViewport(first, last);
        foreach (var pageIdx in evicted)
        {
            if ((uint)pageIdx < (uint)_slots.Count)
            {
                var slot = _slots[pageIdx];
                slot.Image.Source = null;
                slot.LastRenderedWidth = 0;
                slot.Highlights.Children.Clear();
                slot.Interactive.Children.Clear();
                slot.InteractivePopulated = false;
            }
        }

        var scale = XamlRoot?.RasterizationScale ?? 1.0;
        var zoom = ViewportScroll.ZoomFactor;
        var baseW = _slots[first].LogicalWidth;
        var targetWidthPx = Math.Clamp((int)Math.Round(baseW * zoom * scale), 240, 3200);
        if (forceRerender) _lastZoomRendered = zoom;

        var theme = vm.ReadingTheme;
        var palette = vm.CustomColorPalette;
        var rotation = vm.RotationSteps;
        var crop = vm.CropMargins;
        var epoch = Interlocked.Increment(ref _renderEpoch);

        var start = Math.Max(0, first - 2);
        var end = Math.Min(_slots.Count - 1, last + 2);

        for (var idx = start; idx <= end; idx++)
        {
            if (_viewModel != vm) return;

            var slot = _slots[idx];
            DrawHighlightsForSlot(slot, vm);
            if (!slot.InteractivePopulated)
            {
                PopulateInteractiveLayer(slot, vm);
            }

            if (!forceRerender &&
                slot.Image.Source is not null &&
                Math.Abs(slot.LastRenderedWidth - targetWidthPx) <= 48)
            {
                continue;
            }

            _ = RenderSlotAsync(vm, slot, targetWidthPx, theme, palette, rotation, crop, epoch);
        }
    }

    private static void PopulateInteractiveLayer(PageSlot slot, DocumentTabViewModel vm)
    {
        slot.Interactive.Children.Clear();
        slot.InteractivePopulated = true;

        // 1. Interactive PDF AcroForm fields (editable live on page!)
        foreach (var field in vm.FormFields)
        {
            if (field.PageIndex != slot.PageIndex) continue;

            var r = TransformRect(field.Rect, vm.RotationSteps);
            var w = Math.Max(18, r.Width * slot.LogicalWidth);
            var h = Math.Max(18, r.Height * slot.LogicalHeight);
            var x = r.X * slot.LogicalWidth;
            var y = r.Y * slot.LogicalHeight;

            if (field.Kind == PdfFormFieldKind.CheckBox)
            {
                var cb = new CheckBox
                {
                    IsChecked = field.BoolValue,
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                cb.Checked += (_, _) => { field.BoolValue = true; vm.MarkEdited(); };
                cb.Unchecked += (_, _) => { field.BoolValue = false; vm.MarkEdited(); };
                Canvas.SetLeft(cb, x);
                Canvas.SetTop(cb, y);
                slot.Interactive.Children.Add(cb);
            }
            else if (field.Kind == PdfFormFieldKind.Choice && field.Options.Count > 0)
            {
                var combo = new ComboBox
                {
                    Width = w,
                    Height = Math.Max(26, h),
                    MinHeight = 24,
                    FontSize = 11,
                    ItemsSource = field.Options,
                    SelectedItem = field.Options.FirstOrDefault(o => string.Equals(o, field.TextValue, StringComparison.Ordinal)),
                    Background = new SolidColorBrush(Color.FromArgb(210, 232, 242, 255))
                };
                SystemEffectsService.AttachComboBox(combo);
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedItem is string val)
                    {
                        field.TextValue = val;
                        vm.MarkEdited();
                    }
                };
                Canvas.SetLeft(combo, x);
                Canvas.SetTop(combo, y);
                slot.Interactive.Children.Add(combo);
            }
            else
            {
                var tb = new TextBox
                {
                    Width = w,
                    Height = Math.Max(24, h),
                    MinHeight = 22,
                    MinWidth = 24,
                    Padding = new Thickness(4, 2, 4, 2),
                    FontSize = Math.Clamp(h * 0.55, 10, 14),
                    Text = field.TextValue,
                    AcceptsReturn = field.IsMultiline,
                    TextWrapping = field.IsMultiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    Background = new SolidColorBrush(Color.FromArgb(190, 230, 241, 255)),
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 18, 22, 28)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(140, 0, 120, 212)),
                    BorderThickness = new Thickness(1)
                };
                tb.TextChanged += (_, _) =>
                {
                    if (!string.Equals(field.TextValue, tb.Text, StringComparison.Ordinal))
                    {
                        field.TextValue = tb.Text;
                        vm.MarkEdited();
                    }
                };
                Canvas.SetLeft(tb, x);
                Canvas.SetTop(tb, y);
                slot.Interactive.Children.Add(tb);
            }
        }

        // 2. Sticky-note Comment Pins added in this session
        foreach (var comment in vm.PendingComments)
        {
            if (comment.PageIndex != slot.PageIndex) continue;
            var r = TransformRect(comment.Rect, vm.RotationSteps);

            var pin = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(245, 255, 208, 0)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 168, 120, 0)),
                BorderThickness = new Thickness(1.5),
                Child = new FontIcon
                {
                    Glyph = "\uE90A",
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 42, 32, 8)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            ToolTipService.SetToolTip(pin, $"{comment.Author}: {comment.Contents}");
            Canvas.SetLeft(pin, r.X * slot.LogicalWidth);
            Canvas.SetTop(pin, r.Y * slot.LogicalHeight);
            slot.Interactive.Children.Add(pin);
        }
    }

    private async Task RenderSlotAsync(
        DocumentTabViewModel vm,
        PageSlot slot,
        int targetWidthPx,
        ReadingTheme theme,
        ReadingColorPalette palette,
        int rotation,
        bool cropMargins,
        long epoch)
    {
        try
        {
            var bmp = await vm.Cache.GetOrRenderAsync(slot.PageIndex, targetWidthPx, theme, rotation, default, palette, cropMargins);
            if (bmp is null || bmp.IsDisposed || _viewModel != vm) return;

            var (first, last) = GetVisiblePageRange();
            if (slot.PageIndex < first - 2 || slot.PageIndex > last + 2)
                return;

            var wb = new WriteableBitmap(bmp.PixelWidth, bmp.PixelHeight);
            try
            {
                using var pixelStream = wb.PixelBuffer.AsStream();
                pixelStream.Write(bmp.Pixels);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            wb.Invalidate();

            if (_viewModel == vm && (epoch >= slot.LastEpoch || slot.Image.Source is null))
            {
                slot.Image.Source = wb;
                slot.LastRenderedWidth = bmp.PixelWidth;
                slot.LastEpoch = epoch;
            }
        }
        catch
        {
        }
    }

    private void RedrawAllVisibleHighlights()
    {
        var vm = _viewModel;
        if (vm is null || _slots.Count == 0 || vm.LayoutMode == PageLayoutMode.Reflow) return;

        var (first, last) = GetVisiblePageRange();
        for (var i = Math.Max(0, first - 1); i <= Math.Min(_slots.Count - 1, last + 1); i++)
        {
            DrawHighlightsForSlot(_slots[i], vm);
        }
    }

    private static void DrawHighlightsForSlot(PageSlot slot, DocumentTabViewModel vm)
    {
        slot.Highlights.Children.Clear();

        if (vm.SearchMatches.Count > 0)
        {
            var activeIdx = vm.ActiveSearchMatchIndex;
            var normalFill = new SolidColorBrush(Color.FromArgb(105, 255, 214, 0));
            var activeFill = new SolidColorBrush(Color.FromArgb(165, 255, 140, 0));
            var activeStroke = new SolidColorBrush(Color.FromArgb(230, 217, 92, 0));

            for (var i = 0; i < vm.SearchMatches.Count; i++)
            {
                var match = vm.SearchMatches[i];
                if (match.PageIndex != slot.PageIndex) continue;

                var isActive = i == activeIdx;
                foreach (var rawRect in match.Rects)
                {
                    var r = TransformRect(rawRect, vm.RotationSteps);
                    var rect = new Rectangle
                    {
                        Width = Math.Max(4, r.Width * slot.LogicalWidth),
                        Height = Math.Max(4, r.Height * slot.LogicalHeight),
                        Fill = isActive ? activeFill : normalFill,
                        Stroke = isActive ? activeStroke : null,
                        StrokeThickness = isActive ? 1.5 : 0,
                        RadiusX = 2,
                        RadiusY = 2
                    };
                    Canvas.SetLeft(rect, r.X * slot.LogicalWidth);
                    Canvas.SetTop(rect, r.Y * slot.LogicalHeight);
                    slot.Highlights.Children.Add(rect);
                }
            }
        }

        if (vm.FocusedAnnotation is { } annot && annot.PageIndex == slot.PageIndex && annot.Rect.Width > 0 && annot.Rect.Height > 0)
        {
            var r = TransformRect(annot.Rect, vm.RotationSteps);
            var frame = new Rectangle
            {
                Width = Math.Max(14, r.Width * slot.LogicalWidth),
                Height = Math.Max(14, r.Height * slot.LogicalHeight),
                Fill = new SolidColorBrush(Color.FromArgb(45, 0, 120, 212)),
                Stroke = new SolidColorBrush(Color.FromArgb(230, 0, 120, 212)),
                StrokeThickness = 2,
                RadiusX = 3,
                RadiusY = 3
            };
            Canvas.SetLeft(frame, r.X * slot.LogicalWidth);
            Canvas.SetTop(frame, r.Y * slot.LogicalHeight);
            slot.Highlights.Children.Add(frame);
        }
    }

    private static PdfNormalizedRect TransformRect(PdfNormalizedRect r, int rotationSteps)
    {
        return (((rotationSteps % 4) + 4) % 4) switch
        {
            1 => new PdfNormalizedRect(1.0 - r.Y - r.Height, r.X, r.Height, r.Width),
            2 => new PdfNormalizedRect(1.0 - r.X - r.Width, 1.0 - r.Y - r.Height, r.Width, r.Height),
            3 => new PdfNormalizedRect(r.Y, 1.0 - r.X - r.Width, r.Height, r.Width),
            _ => r
        };
    }

    private sealed class PageSlot(
        int pageIndex,
        double leftX,
        double topY,
        double logicalWidth,
        double logicalHeight,
        bool isRotatedOdd,
        Border paperBorder,
        Image image,
        Canvas highlights,
        Canvas interactive)
    {
        public int PageIndex { get; } = pageIndex;
        public double LeftX { get; } = leftX;
        public double TopY { get; } = topY;
        public double LogicalWidth { get; } = logicalWidth;
        public double LogicalHeight { get; } = logicalHeight;
        public bool IsRotatedOdd { get; } = isRotatedOdd;
        public Border PaperBorder { get; } = paperBorder;
        public Image Image { get; } = image;
        public Canvas Highlights { get; } = highlights;
        public Canvas Interactive { get; } = interactive;
        public bool InteractivePopulated { get; set; }
        public int LastRenderedWidth { get; set; }
        public long LastEpoch { get; set; }
    }
}
