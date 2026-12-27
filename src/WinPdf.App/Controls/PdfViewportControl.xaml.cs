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
using WinPdf.App.ViewModels;
using WinPdf.Core.Annotations;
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

    // Active M2 drawing state (zero overhead when tool == None)
    private PageSlot? _drawingSlot;
    private Point _dragStartLocal;
    private List<NormalizedPoint>? _activeInkStroke;
    private Polyline? _activeInkPolyline;
    private UIElement? _activeShapePreview;
    private bool _isErasing;

    public PdfViewportControl()
    {
        InitializeComponent();

        _zoomSettleTimer = DispatcherQueue.CreateTimer();
        _zoomSettleTimer.Interval = TimeSpan.FromMilliseconds(90);
        _zoomSettleTimer.IsRepeating = false;
        _zoomSettleTimer.Tick += (_, _) => _ = RefreshVisiblePagesAsync(forceRerender: true);
    }

    public event Action<int, PdfNormalizedRect>? CommentSpotClicked;
    public event Action<int, PdfNormalizedRect>? TextBoxSpotClicked;
    public event Action<int, double, double>? SignatureSpotClicked;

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
                _ = LoadReflowViewAsync();
            return;
        }

        if (_slots.Count == 0 && _viewModel.PageCount > 0)
            RebuildPageSlots();
        _ = RefreshVisiblePagesAsync(forceRerender: true);
    }

    public void Detach()
    {
        _zoomSettleTimer.Stop();
        _reflowCts?.Cancel();
        _reflowCts?.Dispose();
        _reflowCts = null;
        ResetDrawingState();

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
        if (_viewModel.LayoutMode == PageLayoutMode.Reflow) { SetZoom(1.0f); return; }
        if (_slots.Count == 0 || ViewportScroll.ViewportWidth <= 40) return;

        var currentIdx = Math.Clamp(_viewModel.CurrentPageNumber - 1, 0, _slots.Count - 1);
        var isSpread = _viewModel.LayoutMode is PageLayoutMode.Double or PageLayoutMode.Cover;
        var targetWidth = isSpread
            ? (_slots[currentIdx].LogicalWidth * 2 + SpreadGap)
            : _slots[currentIdx].LogicalWidth;

        SetZoom((float)((ViewportScroll.ViewportWidth - 56.0) / Math.Max(100.0, targetWidth)));
    }

    public void FitPage()
    {
        if (_viewModel is null) return;
        if (_viewModel.LayoutMode == PageLayoutMode.Reflow) { SetZoom(1.0f); return; }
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
                fe.StartBringIntoView();
            return;
        }

        if ((uint)pageIndex >= (uint)_slots.Count) return;
        var slot = _slots[pageIndex];
        var zoom = ViewportScroll.ZoomFactor;
        if (_viewModel?.IsVerticalScrolling == false)
            ViewportScroll.ChangeView(Math.Max(0, (slot.LeftX - 16.0) * zoom), null, null, disableAnimation: false);
        else
            ViewportScroll.ChangeView(null, Math.Max(0, (slot.TopY - 8.0) * zoom), null, disableAnimation: false);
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
            ViewportScroll.ChangeView(Math.Max(0, (slot.LeftX - 16.0) * zoom), null, null, disableAnimation: false);
        else
            ViewportScroll.ChangeView(null, Math.Max(0, (slot.TopY + matchOffsetY) * zoom - ViewportScroll.ViewportHeight * 0.35), null, disableAnimation: false);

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

    private static Color FromArgb(uint argb, double opacity = 1.0)
    {
        var baseA = (argb >> 24) & 0xFF;
        if (baseA == 0) baseA = 255;
        return Color.FromArgb(
            (byte)Math.Clamp(baseA * opacity, 0, 255),
            (byte)((argb >> 16) & 0xFF),
            (byte)((argb >> 8) & 0xFF),
            (byte)(argb & 0xFF));
    }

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

        var highlights = new Canvas { IsHitTestVisible = false, Width = width, Height = height };
        var interactive = new Canvas { Width = width, Height = height };
        var preview = new Canvas { IsHitTestVisible = false, Width = width, Height = height };

        var grid = new Grid
        {
            Width = width,
            Height = height,
            Background = new SolidColorBrush(Colors.Transparent)
        };
        grid.Children.Add(img);
        grid.Children.Add(highlights);
        grid.Children.Add(interactive);
        grid.Children.Add(preview);

        var border = new Border
        {
            Width = width,
            Height = height,
            Background = paperBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            Child = grid
        };

        var slot = new PageSlot(pageIndex, leftX, topY, width, height, rotOdd, border, grid, img, highlights, interactive, preview);

        grid.PointerPressed += (_, e) => PageSlot_PointerPressed(slot, e);
        grid.PointerMoved += (_, e) => PageSlot_PointerMoved(slot, e);
        grid.PointerReleased += (_, e) => PageSlot_PointerReleased(slot, e);
        grid.PointerCanceled += (_, e) => PageSlot_PointerReleased(slot, e);

        return slot;
    }

    // =========================================================================
    // M2 Interactive Drawing / Highlight / Shapes / TextBox / Note / Signature / Eraser
    // =========================================================================

    private void PageSlot_PointerPressed(PageSlot slot, PointerRoutedEventArgs e)
    {
        var vm = _viewModel;
        if (vm is null) return;

        var tool = vm.ActiveAnnotationTool;
        if (tool == AnnotationToolKind.None && vm.IsCommentToolActive)
            tool = AnnotationToolKind.StickyNote;

        if (tool == AnnotationToolKind.None) return;

        var pt = e.GetCurrentPoint(slot.Grid);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
            return;

        // Avoid starting annotation while typing inside an interactive form field
        if (e.OriginalSource is TextBox or ComboBox or CheckBox)
            return;

        var pos = pt.Position;
        var normPt = ToUnrotatedNormalized(pos.X / slot.LogicalWidth, pos.Y / slot.LogicalHeight, vm.RotationSteps);

        if (tool == AnnotationToolKind.StickyNote)
        {
            CommentSpotClicked?.Invoke(slot.PageIndex, new PdfNormalizedRect(
                Math.Clamp(normPt.X, 0.01, 0.94),
                Math.Clamp(normPt.Y, 0.01, 0.94),
                0.035,
                0.035));
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.TextBox)
        {
            TextBoxSpotClicked?.Invoke(slot.PageIndex, new PdfNormalizedRect(
                Math.Clamp(normPt.X, 0.02, 0.72),
                Math.Clamp(normPt.Y, 0.02, 0.90),
                0.26,
                0.08));
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.Signature)
        {
            SignatureSpotClicked?.Invoke(slot.PageIndex, normPt.X, normPt.Y);
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.Eraser)
        {
            _drawingSlot = slot;
            _isErasing = true;
            slot.Grid.CapturePointer(e.Pointer);
            TryEraseAt(slot, normPt.X, normPt.Y);
            e.Handled = true;
            return;
        }

        // Drag-based tools: Ink, Highlight, Underline, Strikethrough, Rectangle, Ellipse, Line, Arrow
        _drawingSlot = slot;
        _dragStartLocal = pos;
        slot.Preview.Children.Clear();
        slot.Grid.CapturePointer(e.Pointer);

        if (tool == AnnotationToolKind.Ink)
        {
            _activeInkStroke = [new NormalizedPoint(normPt.X, normPt.Y, pt.Properties.Pressure)];
            _activeInkPolyline = new Polyline
            {
                Stroke = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, vm.ActiveAnnotationOpacity)),
                StrokeThickness = Math.Max(1.2, vm.ActiveStrokeWidth),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            _activeInkPolyline.Points.Add(pos);
            slot.Preview.Children.Add(_activeInkPolyline);
        }
        else
        {
            UpdateShapePreview(slot, tool, pos, pos);
        }

        e.Handled = true;
    }

    private void PageSlot_PointerMoved(PageSlot slot, PointerRoutedEventArgs e)
    {
        var vm = _viewModel;
        if (vm is null || !ReferenceEquals(_drawingSlot, slot)) return;

        var tool = vm.ActiveAnnotationTool;
        if (_isErasing && tool == AnnotationToolKind.Eraser)
        {
            var cur = e.GetCurrentPoint(slot.Grid).Position;
            var norm = ToUnrotatedNormalized(cur.X / slot.LogicalWidth, cur.Y / slot.LogicalHeight, vm.RotationSteps);
            TryEraseAt(slot, norm.X, norm.Y);
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.Ink && _activeInkStroke is not null && _activeInkPolyline is not null)
        {
            var intermediates = e.GetIntermediatePoints(slot.Grid);
            for (var i = intermediates.Count - 1; i >= 0; i--)
            {
                var p = intermediates[i];
                var pos = p.Position;
                if (pos.X < 0 || pos.Y < 0 || pos.X > slot.LogicalWidth || pos.Y > slot.LogicalHeight)
                    continue;

                var lastUi = _activeInkPolyline.Points[^1];
                var dx = pos.X - lastUi.X;
                var dy = pos.Y - lastUi.Y;
                if (dx * dx + dy * dy < 2.25) continue;

                _activeInkPolyline.Points.Add(pos);
                var norm = ToUnrotatedNormalized(pos.X / slot.LogicalWidth, pos.Y / slot.LogicalHeight, vm.RotationSteps);
                _activeInkStroke.Add(new NormalizedPoint(norm.X, norm.Y, p.Properties.Pressure));
            }
            e.Handled = true;
            return;
        }

        var end = e.GetCurrentPoint(slot.Grid).Position;
        end = new Point(Math.Clamp(end.X, 0, slot.LogicalWidth), Math.Clamp(end.Y, 0, slot.LogicalHeight));
        UpdateShapePreview(slot, tool, _dragStartLocal, end);
        e.Handled = true;
    }

    private void PageSlot_PointerReleased(PageSlot slot, PointerRoutedEventArgs e)
    {
        var vm = _viewModel;
        if (vm is null || !ReferenceEquals(_drawingSlot, slot)) return;

        slot.Grid.ReleasePointerCapture(e.Pointer);
        var tool = vm.ActiveAnnotationTool;

        if (_isErasing)
        {
            ResetDrawingState();
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.Ink && _activeInkStroke is not null && _activeInkStroke.Count >= 2)
        {
            var minX = _activeInkStroke.Min(p => p.X);
            var minY = _activeInkStroke.Min(p => p.Y);
            var maxX = _activeInkStroke.Max(p => p.X);
            var maxY = _activeInkStroke.Max(p => p.Y);

            vm.AnnotationsStore.Add(new AnnotationItem
            {
                PageIndex = slot.PageIndex,
                Kind = AnnotationToolKind.Ink,
                Bounds = new PdfNormalizedRect(minX, minY, Math.Max(0.005, maxX - minX), Math.Max(0.005, maxY - minY)),
                ColorArgb = vm.ActiveAnnotationColorArgb,
                StrokeWidth = vm.ActiveStrokeWidth,
                Opacity = vm.ActiveAnnotationOpacity,
                Strokes = [_activeInkStroke]
            });
        }
        else if (tool is AnnotationToolKind.Highlight or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough
            or AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse or AnnotationToolKind.Line or AnnotationToolKind.Arrow)
        {
            var end = e.GetCurrentPoint(slot.Grid).Position;
            end = new Point(Math.Clamp(end.X, 0, slot.LogicalWidth), Math.Clamp(end.Y, 0, slot.LogicalHeight));
            var dx = Math.Abs(end.X - _dragStartLocal.X);
            var dy = Math.Abs(end.Y - _dragStartLocal.Y);

            if (dx >= 4 || dy >= 4)
            {
                var p0 = ToUnrotatedNormalized(_dragStartLocal.X / slot.LogicalWidth, _dragStartLocal.Y / slot.LogicalHeight, vm.RotationSteps);
                var p1 = ToUnrotatedNormalized(end.X / slot.LogicalWidth, end.Y / slot.LogicalHeight, vm.RotationSteps);

                var x = Math.Min(p0.X, p1.X);
                var y = Math.Min(p0.Y, p1.Y);
                var w = Math.Max(0.008, Math.Abs(p1.X - p0.X));
                var h = Math.Max(tool is AnnotationToolKind.Highlight or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough ? 0.016 : 0.008, Math.Abs(p1.Y - p0.Y));

                var item = new AnnotationItem
                {
                    PageIndex = slot.PageIndex,
                    Kind = tool,
                    Bounds = new PdfNormalizedRect(x, y, w, h),
                    ColorArgb = vm.ActiveAnnotationColorArgb,
                    StrokeWidth = vm.ActiveStrokeWidth,
                    Opacity = vm.ActiveAnnotationOpacity
                };

                if (tool is AnnotationToolKind.Line or AnnotationToolKind.Arrow)
                {
                    item.Strokes.Add([new NormalizedPoint(p0.X, p0.Y), new NormalizedPoint(p1.X, p1.Y)]);
                }

                vm.AnnotationsStore.Add(item);
            }
        }

        slot.Preview.Children.Clear();
        ResetDrawingState();
        e.Handled = true;
    }

    private void UpdateShapePreview(PageSlot slot, AnnotationToolKind tool, Point start, Point end)
    {
        var vm = _viewModel;
        if (vm is null) return;

        slot.Preview.Children.Clear();
        var x = Math.Min(start.X, end.X);
        var y = Math.Min(start.Y, end.Y);
        var w = Math.Max(4, Math.Abs(end.X - start.X));
        var h = Math.Max(4, Math.Abs(end.Y - start.Y));

        if (tool == AnnotationToolKind.Highlight)
        {
            var rect = new Rectangle
            {
                Width = w,
                Height = Math.Max(14, h),
                Fill = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, Math.Clamp(vm.ActiveAnnotationOpacity * 0.42, 0.15, 0.65))),
                RadiusX = 2,
                RadiusY = 2
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            _activeShapePreview = rect;
            slot.Preview.Children.Add(rect);
        }
        else if (tool is AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough)
        {
            var lineY = tool == AnnotationToolKind.Underline ? y + Math.Max(14, h) : y + Math.Max(14, h) * 0.5;
            var line = new Line
            {
                X1 = x,
                Y1 = lineY,
                X2 = x + w,
                Y2 = lineY,
                Stroke = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, vm.ActiveAnnotationOpacity)),
                StrokeThickness = Math.Max(2.0, vm.ActiveStrokeWidth * 0.8),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            _activeShapePreview = line;
            slot.Preview.Children.Add(line);
        }
        else if (tool == AnnotationToolKind.Rectangle)
        {
            var rect = new Rectangle
            {
                Width = w,
                Height = h,
                Stroke = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, vm.ActiveAnnotationOpacity)),
                StrokeThickness = Math.Max(1.2, vm.ActiveStrokeWidth)
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            _activeShapePreview = rect;
            slot.Preview.Children.Add(rect);
        }
        else if (tool == AnnotationToolKind.Ellipse)
        {
            var el = new Ellipse
            {
                Width = w,
                Height = h,
                Stroke = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, vm.ActiveAnnotationOpacity)),
                StrokeThickness = Math.Max(1.2, vm.ActiveStrokeWidth)
            };
            Canvas.SetLeft(el, x);
            Canvas.SetTop(el, y);
            _activeShapePreview = el;
            slot.Preview.Children.Add(el);
        }
        else if (tool is AnnotationToolKind.Line or AnnotationToolKind.Arrow)
        {
            var line = new Line
            {
                X1 = start.X,
                Y1 = start.Y,
                X2 = end.X,
                Y2 = end.Y,
                Stroke = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, vm.ActiveAnnotationOpacity)),
                StrokeThickness = Math.Max(1.5, vm.ActiveStrokeWidth),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            _activeShapePreview = line;
            slot.Preview.Children.Add(line);
        }
    }

    private void TryEraseAt(PageSlot slot, double normX, double normY)
    {
        var vm = _viewModel;
        if (vm is null) return;

        const double pad = 0.018;
        var pageItems = vm.AnnotationsStore.GetForPage(slot.PageIndex);
        for (var i = pageItems.Count - 1; i >= 0; i--)
        {
            var item = pageItems[i];
            var b = item.Bounds;
            if (normX >= b.X - pad && normX <= b.X + b.Width + pad &&
                normY >= b.Y - pad && normY <= b.Y + b.Height + pad)
            {
                vm.AnnotationsStore.RemoveById(item.Id);
                return;
            }
        }
    }

    private void ResetDrawingState()
    {
        if (_drawingSlot is not null)
            _drawingSlot.Preview.Children.Clear();
        _drawingSlot = null;
        _activeInkStroke = null;
        _activeInkPolyline = null;
        _activeShapePreview = null;
        _isErasing = false;
    }

    private void ClearAllSlots()
    {
        ResetDrawingState();
        foreach (var slot in _slots)
        {
            slot.Image.Source = null;
            slot.Highlights.Children.Clear();
            slot.Interactive.Children.Clear();
            slot.Preview.Children.Clear();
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
        if (_viewModel is null || _viewModel.ActiveAnnotationTool != AnnotationToolKind.None || _viewModel.IsCommentToolActive) return;
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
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
        ViewportScroll.ChangeView(
            Math.Max(0, _panStartH - (pt.X - _panStartPoint.X)),
            Math.Max(0, _panStartV - (pt.Y - _panStartPoint.Y)),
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
                PopulateInteractiveLayer(slot, vm);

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

        // 1. Committed M2 Annotations on this page
        foreach (var item in vm.AnnotationsStore.GetForPage(slot.PageIndex))
        {
            RenderAnnotationToCanvas(slot, item, vm.RotationSteps);
        }

        // 2. Interactive PDF AcroForm fields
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
                var cb = new CheckBox { IsChecked = field.BoolValue, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0) };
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
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedItem is string val) { field.TextValue = val; vm.MarkEdited(); }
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
    }

    private static void RenderAnnotationToCanvas(PageSlot slot, AnnotationItem item, int rotationSteps)
    {
        var r = TransformRect(item.Bounds, rotationSteps);
        var x = r.X * slot.LogicalWidth;
        var y = r.Y * slot.LogicalHeight;
        var w = Math.Max(4, r.Width * slot.LogicalWidth);
        var h = Math.Max(4, r.Height * slot.LogicalHeight);
        var color = FromArgb(item.ColorArgb, item.Opacity);

        switch (item.Kind)
        {
            case AnnotationToolKind.Highlight:
            {
                var rect = new Rectangle
                {
                    Width = w,
                    Height = Math.Max(12, h),
                    Fill = new SolidColorBrush(FromArgb(item.ColorArgb, Math.Clamp(item.Opacity * 0.42, 0.15, 0.65))),
                    RadiusX = 2,
                    RadiusY = 2,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                slot.Interactive.Children.Add(rect);
                break;
            }

            case AnnotationToolKind.Underline:
            case AnnotationToolKind.Strikethrough:
            {
                var lineY = item.Kind == AnnotationToolKind.Underline ? y + h : y + h * 0.5;
                var line = new Line
                {
                    X1 = x,
                    Y1 = lineY,
                    X2 = x + w,
                    Y2 = lineY,
                    Stroke = new SolidColorBrush(color),
                    StrokeThickness = Math.Max(2.0, item.StrokeWidth * 0.8),
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false
                };
                slot.Interactive.Children.Add(line);
                break;
            }

            case AnnotationToolKind.Rectangle:
            {
                var rect = new Rectangle
                {
                    Width = w,
                    Height = h,
                    Stroke = new SolidColorBrush(color),
                    StrokeThickness = Math.Max(1.2, item.StrokeWidth),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                slot.Interactive.Children.Add(rect);
                break;
            }

            case AnnotationToolKind.Ellipse:
            {
                var el = new Ellipse
                {
                    Width = w,
                    Height = h,
                    Stroke = new SolidColorBrush(color),
                    StrokeThickness = Math.Max(1.2, item.StrokeWidth),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(el, x);
                Canvas.SetTop(el, y);
                slot.Interactive.Children.Add(el);
                break;
            }

            case AnnotationToolKind.Line:
            case AnnotationToolKind.Arrow:
            {
                if (item.Strokes.Count == 0 || item.Strokes[0].Count < 2) break;
                var a = TransformPoint(item.Strokes[0][0], rotationSteps);
                var b = TransformPoint(item.Strokes[0][^1], rotationSteps);
                var x1 = a.X * slot.LogicalWidth;
                var y1 = a.Y * slot.LogicalHeight;
                var x2 = b.X * slot.LogicalWidth;
                var y2 = b.Y * slot.LogicalHeight;
                var brush = new SolidColorBrush(color);

                slot.Interactive.Children.Add(new Line
                {
                    X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                    Stroke = brush,
                    StrokeThickness = Math.Max(1.5, item.StrokeWidth),
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false
                });

                if (item.Kind == AnnotationToolKind.Arrow)
                {
                    var angle = Math.Atan2(y2 - y1, x2 - x1);
                    var headLen = Math.Max(10.0, item.StrokeWidth * 4.0);
                    const double spread = Math.PI / 6.0;
                    slot.Interactive.Children.Add(new Line
                    {
                        X1 = x2, Y1 = y2,
                        X2 = x2 - headLen * Math.Cos(angle - spread),
                        Y2 = y2 - headLen * Math.Sin(angle - spread),
                        Stroke = brush,
                        StrokeThickness = Math.Max(1.5, item.StrokeWidth),
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        IsHitTestVisible = false
                    });
                    slot.Interactive.Children.Add(new Line
                    {
                        X1 = x2, Y1 = y2,
                        X2 = x2 - headLen * Math.Cos(angle + spread),
                        Y2 = y2 - headLen * Math.Sin(angle + spread),
                        Stroke = brush,
                        StrokeThickness = Math.Max(1.5, item.StrokeWidth),
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        IsHitTestVisible = false
                    });
                }
                break;
            }

            case AnnotationToolKind.Ink:
            case AnnotationToolKind.Signature:
            {
                var brush = new SolidColorBrush(color);
                foreach (var stroke in item.Strokes)
                {
                    if (stroke.Count < 2) continue;
                    var poly = new Polyline
                    {
                        Stroke = brush,
                        StrokeThickness = Math.Max(1.2, item.StrokeWidth),
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        StrokeLineJoin = PenLineJoin.Round,
                        IsHitTestVisible = false
                    };
                    foreach (var p in stroke)
                    {
                        var tp = TransformPoint(p, rotationSteps);
                        poly.Points.Add(new Point(tp.X * slot.LogicalWidth, tp.Y * slot.LogicalHeight));
                    }
                    slot.Interactive.Children.Add(poly);
                }
                break;
            }

            case AnnotationToolKind.TextBox:
            {
                var tb = new TextBlock
                {
                    Text = item.Text,
                    FontSize = Math.Clamp(item.FontSize * 1.25, 10, 48),
                    Foreground = new SolidColorBrush(color),
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = Math.Max(120, w),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(tb, x);
                Canvas.SetTop(tb, y);
                slot.Interactive.Children.Add(tb);
                break;
            }

            case AnnotationToolKind.StickyNote:
            {
                var pin = new Border
                {
                    Width = 24,
                    Height = 24,
                    CornerRadius = new CornerRadius(12),
                    Background = new SolidColorBrush(FromArgb(item.ColorArgb, 0.96)),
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
                ToolTipService.SetToolTip(pin, $"{item.Author}: {item.Text}");
                Canvas.SetLeft(pin, x);
                Canvas.SetTop(pin, y);
                slot.Interactive.Children.Add(pin);
                break;
            }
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
            DrawHighlightsForSlot(_slots[i], vm);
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

    private static NormalizedPoint TransformPoint(NormalizedPoint p, int rotationSteps)
    {
        return (((rotationSteps % 4) + 4) % 4) switch
        {
            1 => new NormalizedPoint(1.0 - p.Y, p.X, p.Pressure),
            2 => new NormalizedPoint(1.0 - p.X, 1.0 - p.Y, p.Pressure),
            3 => new NormalizedPoint(p.Y, 1.0 - p.X, p.Pressure),
            _ => p
        };
    }

    private static NormalizedPoint ToUnrotatedNormalized(double nx, double ny, int rotationSteps)
    {
        var x = Math.Clamp(nx, 0, 1);
        var y = Math.Clamp(ny, 0, 1);
        return (((rotationSteps % 4) + 4) % 4) switch
        {
            1 => new NormalizedPoint(y, 1.0 - x),
            2 => new NormalizedPoint(1.0 - x, 1.0 - y),
            3 => new NormalizedPoint(1.0 - y, x),
            _ => new NormalizedPoint(x, y)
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
        Grid grid,
        Image image,
        Canvas highlights,
        Canvas interactive,
        Canvas preview)
    {
        public int PageIndex { get; } = pageIndex;
        public double LeftX { get; } = leftX;
        public double TopY { get; } = topY;
        public double LogicalWidth { get; } = logicalWidth;
        public double LogicalHeight { get; } = logicalHeight;
        public bool IsRotatedOdd { get; } = isRotatedOdd;
        public Border PaperBorder { get; } = paperBorder;
        public Grid Grid { get; } = grid;
        public Image Image { get; } = image;
        public Canvas Highlights { get; } = highlights;
        public Canvas Interactive { get; } = interactive;
        public Canvas Preview { get; } = preview;
        public bool InteractivePopulated { get; set; }
        public int LastRenderedWidth { get; set; }
        public long LastEpoch { get; set; }
    }
}
