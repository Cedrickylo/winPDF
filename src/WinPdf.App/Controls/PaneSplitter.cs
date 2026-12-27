using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace WinPdf.App.Controls;

/// <summary>
/// Lightweight horizontal resize handle for split panes using native Windows West-East resize cursor.
/// </summary>
public sealed class PaneSplitter : Grid
{
    private readonly Border _indicator;
    private bool _dragging;
    private double _lastScreenX;

    public PaneSplitter()
    {
        Width = 6;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);

        _indicator = new Border
        {
            Width = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = 0,
            Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"]
        };
        Children.Add(_indicator);

        PointerEntered += (_, _) => _indicator.Opacity = 0.65;
        PointerExited += (_, _) => { if (!_dragging) _indicator.Opacity = 0; };
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerReleased;
    }

    public event Action<double>? DragDelta;

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(null);
        if (!pt.Properties.IsLeftButtonPressed) return;

        _dragging = true;
        _lastScreenX = pt.Position.X;
        _indicator.Opacity = 1.0;
        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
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
        _dragging = false;
        _indicator.Opacity = 0;
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }
}
