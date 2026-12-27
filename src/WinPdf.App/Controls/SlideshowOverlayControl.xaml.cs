using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.Core.Models;

namespace WinPdf.App.Controls;

public sealed partial class SlideshowOverlayControl : UserControl
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _hudHideTimer;
    private DocumentTabViewModel? _vm;
    private int _currentPageIndex;
    private bool _pointerOverHud;
    private CancellationTokenSource? _renderCts;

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

    public void Stop()
    {
        _hudHideTimer.Stop();
        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = null;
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

        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = new CancellationTokenSource();
        var ct = _renderCts.Token;

        try
        {
            var scale = XamlRoot?.RasterizationScale ?? 1.0;
            var targetW = Math.Clamp((int)Math.Round(Math.Max(1280, ActualWidth) * scale), 1200, 3200);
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
