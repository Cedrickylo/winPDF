using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace WinPdf.App.Controls;

/// <summary>
/// Lightweight horizontal resize handle for split panes using native Windows West-East resize cursor
/// with an expanded touch-friendly hit target (14 DIP) around the subtle 2 px visual indicator.
/// </summary>
public sealed class PaneSplitter : Grid
{
    private readonly Border _indicator;
    private bool _dragging;
    private uint? _activePointerId;
    private double _lastScreenX;

    public PaneSplitter()
    {
        Width = 14;
        Margin = new Thickness(-4, 0, -4, 0);
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);

        _indicator = new Border
        {
            Width = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = 0,
            Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
            IsHitTestVisible = false
        };
        Children.Add(_indicator);

        PointerEntered += (_, _) => _indicator.Opacity = 0.65;
        PointerExited += (_, _) => { if (!_dragging) _indicator.Opacity = 0; };
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerReleased;
        PointerCaptureLost += OnPointerReleased;
    }

    public event Action<double>? DragDelta;

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(null);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
            return;

        if (_activePointerId.HasValue && _activePointerId.Value != e.Pointer.PointerId)
            return;

        _dragging = true;
        _activePointerId = e.Pointer.PointerId;
        _lastScreenX = pt.Position.X;
        _indicator.Opacity = 1.0;
        CancelDirectManipulations();
        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        if (_activePointerId.HasValue && e.Pointer.PointerId != _activePointerId.Value) return;

        var currentX = e.GetCurrentPoint(null).Position.X;
        var delta = currentX - _lastScreenX;
        if (Math.Abs(delta) >= 0.5)
        {
            _lastScreenX = currentX;
            DragDelta?.Invoke(delta);
        }
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        if (_activePointerId.HasValue && e.Pointer.PointerId != _activePointerId.Value) return;

        _dragging = false;
        _activePointerId = null;
        _indicator.Opacity = 0;
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }
}
