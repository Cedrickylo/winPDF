using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;

namespace WinPdf.App.Controls;

public sealed partial class SlideshowOverlayControl : UserControl
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _hudHideTimer;
    private DocumentTabViewModel? _vm;
    private int _currentPageIndex;
    private bool _pointerOverHud;
    private CancellationTokenSource? _renderCts;
    private XamlRoot? _subscribedXamlRoot;
    private double _lastRenderedScale;
    private int _lastRenderedTargetWidth;
    private uint? _swipePointerId;
    private Windows.Foundation.Point _swipeStartPos;

    public SlideshowOverlayControl()
    {
        InitializeComponent();

        _hudHideTimer = DispatcherQueue.CreateTimer();
        _hudHideTimer.Interval = TimeSpan.FromMilliseconds(2200);
        _hudHideTimer.IsRepeating = false;
        _hudHideTimer.Tick += (_, _) =>
        {
            if (!_pointerOverHud)
            {
                SetHudVisible(false);
            }
        };

        Loaded += SlideshowOverlayControl_Loaded;
        Unloaded += SlideshowOverlayControl_Unloaded;
        SizeChanged += SlideshowOverlayControl_SizeChanged;
        PointerReleased += SlideshowRoot_PointerReleased;
        PointerCanceled += SlideshowRoot_PointerCanceled;
        PointerCaptureLost += SlideshowRoot_PointerCanceled;
    }

    private void SlideshowOverlayControl_Loaded(object sender, RoutedEventArgs e)
    {
        SubscribeToXamlRoot();
        RerenderIfResolutionChanged();
    }

    private void SlideshowOverlayControl_Unloaded(object sender, RoutedEventArgs e)
    {
        UnsubscribeFromXamlRoot();
    }

    private void SlideshowOverlayControl_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RerenderIfResolutionChanged();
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
        RerenderIfResolutionChanged();
    }

    private void RerenderIfResolutionChanged()
    {
        if (_vm is null || _vm.PageCount == 0 || Visibility != Visibility.Visible) return;
        var scale = DisplayScaleHelper.GetScaleForElement(this);
        var desiredW = ComputeTargetSlideWidthPx(_vm, _currentPageIndex, scale);
        if (Math.Abs(scale - _lastRenderedScale) > 0.01 || Math.Abs(desiredW - _lastRenderedTargetWidth) > 48)
        {
            _ = RenderCurrentSlideAsync();
        }
    }

    private int ComputeTargetSlideWidthPx(DocumentTabViewModel vm, int pageIndex, double scale)
    {
        var pageInfo = vm.Session.Pages[Math.Clamp(pageIndex, 0, Math.Max(0, vm.Session.Pages.Count - 1))];
        var rotOdd = (vm.RotationSteps & 1) == 1;
        var pageW = rotOdd ? pageInfo.HeightPoints : pageInfo.WidthPoints;
        var pageH = rotOdd ? pageInfo.WidthPoints : pageInfo.HeightPoints;
        var availW = Math.Max(0, ActualWidth - 32.0);
        var availH = Math.Max(0, ActualHeight - 32.0);

        return DisplayScaleMath.ComputeSlideRenderWidthPx(
            availW,
            availH,
            pageW,
            pageH,
            scale,
            minWidthPx: 800,
            maxWidthPx: 4096,
            maxHeightPx: 4096);
    }

    public event Action? ExitRequested;
    public event Action? CloseWindowRequested;

    public void RefreshAnimationSettings()
    {
        var dur = SystemEffectsService.TransitionDuration(220);
        TopHudOpacityTrans.Duration = dur;
        BottomHudOpacityTrans.Duration = dur;
    }

    public void Start(DocumentTabViewModel viewModel)
    {
        RefreshAnimationSettings();
        _vm = viewModel;
        _currentPageIndex = Math.Clamp(viewModel.CurrentPageNumber - 1, 0, Math.Max(0, viewModel.PageCount - 1));
        SlideTitleText.Text = viewModel.DisplayTitle;
        ShowHudAndArmTimer();
        _ = RenderCurrentSlideAsync();
    }

    private void CancelAndDisposeRenderCts()
    {
        var current = Interlocked.Exchange(ref _renderCts, null);
        if (current is null) return;
        try { current.Cancel(); } catch (ObjectDisposedException) { }
        current.Dispose();
    }

    public void Stop()
    {
        _hudHideTimer.Stop();
        CancelAndDisposeRenderCts();
        SlideImage.Source = null;

        if (_vm is not null && _vm.PageCount > 0)
        {
            _vm.NavigateToPage(_currentPageIndex + 1);
        }
        _vm = null;
    }

    public bool HandleKeyDown(VirtualKey key)
    {
        if (_vm is null) return false;

        switch (key)
        {
            case VirtualKey.Right:
            case VirtualKey.Down:
            case VirtualKey.PageDown:
            case VirtualKey.Space:
            case VirtualKey.Enter:
                GoNext();
                return true;

            case VirtualKey.Left:
            case VirtualKey.Up:
            case VirtualKey.PageUp:
            case VirtualKey.Back:
                GoPrevious();
                return true;

            case VirtualKey.Home:
                GoToPage(0);
                return true;

            case VirtualKey.End:
                GoToPage(Math.Max(0, _vm.PageCount - 1));
                return true;

            case VirtualKey.Escape:
            case VirtualKey.F5:
                ExitRequested?.Invoke();
                return true;
        }

        return false;
    }

    private void GoPrevious()
    {
        if (_vm is null || _currentPageIndex <= 0) return;
        GoToPage(_currentPageIndex - 1);
    }

    private void GoNext()
    {
        if (_vm is null || _currentPageIndex + 1 >= _vm.PageCount) return;
        GoToPage(_currentPageIndex + 1);
    }

    private void GoToPage(int index)
    {
        if (_vm is null || _vm.PageCount == 0) return;
        var clamped = Math.Clamp(index, 0, _vm.PageCount - 1);
        if (clamped == _currentPageIndex && SlideImage.Source is not null) return;
        _currentPageIndex = clamped;
        _ = RenderCurrentSlideAsync();
    }

    private async Task RenderCurrentSlideAsync()
    {
        var vm = _vm;
        if (vm is null || vm.PageCount == 0) return;

        SlideCounterText.Text = $"{_currentPageIndex + 1} / {vm.PageCount}";
        PrevSlideBtn.IsEnabled = _currentPageIndex > 0;
        NextSlideBtn.IsEnabled = _currentPageIndex + 1 < vm.PageCount;

        CancelAndDisposeRenderCts();
        _renderCts = new CancellationTokenSource();
        var ct = _renderCts.Token;

        try
        {
            var scale = DisplayScaleHelper.GetScaleForElement(this);
            var targetW = ComputeTargetSlideWidthPx(vm, _currentPageIndex, scale);
            _lastRenderedScale = scale;
            _lastRenderedTargetWidth = targetW;

            using var bmp = await vm.Session.RenderPageAsync(
                _currentPageIndex,
                targetW,
                vm.ReadingTheme,
                vm.RotationSteps,
                ct,
                vm.CustomColorPalette,
                vm.CropMargins);

            if (ct.IsCancellationRequested || _vm != vm) return;

            var wb = new WriteableBitmap(bmp.PixelWidth, bmp.PixelHeight);
            using (var stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(bmp.Pixels);
            }
            wb.Invalidate();
            SlideImage.Source = wb;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void SetHudVisible(bool visible)
    {
        var opacity = visible ? 1.0 : 0.0;
        TopHudBar.Opacity = opacity;
        TopHudBar.IsHitTestVisible = visible;
        BottomHudPill.Opacity = opacity;
        BottomHudPill.IsHitTestVisible = visible;
    }

    private void ShowHudAndArmTimer()
    {
        SetHudVisible(true);
        _hudHideTimer.Stop();
        if (!_pointerOverHud)
            _hudHideTimer.Start();
    }

    private void SlideshowRoot_PointerMoved(object sender, PointerRoutedEventArgs e) => ShowHudAndArmTimer();

    private void SlideshowRoot_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        ShowHudAndArmTimer();
        if (e.Pointer.PointerDeviceType is Microsoft.UI.Input.PointerDeviceType.Touch or Microsoft.UI.Input.PointerDeviceType.Pen)
        {
            _swipePointerId = e.Pointer.PointerId;
            _swipeStartPos = e.GetCurrentPoint(this).Position;
        }
    }

    private void SlideshowRoot_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_swipePointerId.HasValue || _swipePointerId.Value != e.Pointer.PointerId)
            return;

        var end = e.GetCurrentPoint(this).Position;
        _swipePointerId = null;

        var dx = end.X - _swipeStartPos.X;
        var dy = end.Y - _swipeStartPos.Y;

        if (Math.Abs(dx) > 60.0 && Math.Abs(dx) > Math.Abs(dy) * 1.5)
        {
            if (dx < 0) GoNext();
            else GoPrevious();
            e.Handled = true;
            return;
        }

        // Quick tap on left/right thirds navigates slides; center tap keeps HUD toggle behavior
        if (dx * dx + dy * dy <= 144.0 && ActualWidth > 180 && !_pointerOverHud)
        {
            if (end.X < ActualWidth * 0.28)
            {
                GoPrevious();
                e.Handled = true;
            }
            else if (end.X > ActualWidth * 0.72)
            {
                GoNext();
                e.Handled = true;
            }
        }
    }

    private void SlideshowRoot_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_swipePointerId.HasValue && _swipePointerId.Value == e.Pointer.PointerId)
            _swipePointerId = null;
    }

    private void Hud_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _pointerOverHud = true;
        _hudHideTimer.Stop();
        SetHudVisible(true);
    }

    private void Hud_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _pointerOverHud = false;
        _hudHideTimer.Stop();
        _hudHideTimer.Start();
    }

    private void PrevSlide_Click(object sender, RoutedEventArgs e) => GoPrevious();
    private void NextSlide_Click(object sender, RoutedEventArgs e) => GoNext();
    private void ExitButton_Click(object sender, RoutedEventArgs e) => ExitRequested?.Invoke();
    private void CloseWindowButton_Click(object sender, RoutedEventArgs e) => CloseWindowRequested?.Invoke();
}
