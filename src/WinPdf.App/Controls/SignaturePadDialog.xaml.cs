using System.Globalization;
using System.Numerics;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using WinPdf.Core.Annotations;
using WinPdf.Core.Services;

namespace WinPdf.App.Controls;

public sealed partial class SignaturePadDialog : ContentDialog
{
    private readonly List<List<Vector2>> _rawStrokes = [];
    private List<Vector2>? _activeStroke;
    private uint? _activePointerId;
    private bool _activePenDown;
    private uint? _activePenPointerId;
    private uint _inkColorArgb = 0xFF141416;
    private float _strokeWidth = 2.5f;
    private bool _isSavedTab;
    private SavedSignatureEntry? _selectedSaved;

    public SignaturePadDialog()
    {
        InitializeComponent();
        LoadSavedSignatures();
        UpdateTabState();
        SignatureCanvas.PointerCanceled += SignatureCanvas_PointerReleased;
        SignatureCanvas.PointerCaptureLost += SignatureCanvas_PointerReleased;
        Closed += (_, _) =>
        {
            SignatureCanvas.RemoveFromVisualTree();
        };
        Opened += (_, _) =>
        {
            if (_isSavedTab) SavedListView.Focus(FocusState.Programmatic);
            else SignatureNameBox.Focus(FocusState.Programmatic);
        };
    }

    public SavedSignatureEntry? ResultSignature { get; private set; }

    private void LoadSavedSignatures()
    {
        var saved = SignatureStore.Load();
        SavedListView.ItemsSource = saved;
        NoSavedText.Visibility = saved.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SavedListView.Visibility = saved.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (saved.Count > 0 && _selectedSaved is null)
        {
            SavedListView.SelectedIndex = 0;
        }
    }

    private void UpdateTabState()
    {
        DrawPanel.Visibility = _isSavedTab ? Visibility.Collapsed : Visibility.Visible;
        SavedPanel.Visibility = _isSavedTab ? Visibility.Visible : Visibility.Collapsed;

        var defaultStyle = (Style)Application.Current.Resources["DefaultButtonStyle"];
        var subtleStyle = (Style)Application.Current.Resources["SubtleButtonStyle"];
        DrawTabBtn.Style = !_isSavedTab ? defaultStyle : subtleStyle;
        SavedTabBtn.Style = _isSavedTab ? defaultStyle : subtleStyle;

        IsPrimaryButtonEnabled = _isSavedTab
            ? _selectedSaved is not null
            : _rawStrokes.Any(s => s.Count >= 2);
    }

    private void DrawTabBtn_Click(object sender, RoutedEventArgs e)
    {
        _isSavedTab = false;
        UpdateTabState();
    }

    private void SavedTabBtn_Click(object sender, RoutedEventArgs e)
    {
        _isSavedTab = true;
        LoadSavedSignatures();
        UpdateTabState();
    }

    private void InkColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        if (uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb))
        {
            _inkColorArgb = argb;
            var accent = new SolidColorBrush(Color.FromArgb(255, 0, 120, 212));
            var subtle = new SolidColorBrush(Color.FromArgb(64, 128, 128, 128));
            InkBlackBtn.BorderBrush = ReferenceEquals(btn, InkBlackBtn) ? accent : subtle;
            InkBlackBtn.BorderThickness = new Thickness(ReferenceEquals(btn, InkBlackBtn) ? 2 : 1);
            InkNavyBtn.BorderBrush = ReferenceEquals(btn, InkNavyBtn) ? accent : subtle;
            InkNavyBtn.BorderThickness = new Thickness(ReferenceEquals(btn, InkNavyBtn) ? 2 : 1);
            InkRedBtn.BorderBrush = ReferenceEquals(btn, InkRedBtn) ? accent : subtle;
            InkRedBtn.BorderThickness = new Thickness(ReferenceEquals(btn, InkRedBtn) ? 2 : 1);
            SignatureCanvas.Invalidate();
        }
    }

    private void StrokeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        _strokeWidth = (float)e.NewValue;
        SignatureCanvas?.Invalidate();
    }

    private void ClearPad_Click(object sender, RoutedEventArgs e)
    {
        _rawStrokes.Clear();
        _activeStroke = null;
        _activePointerId = null;
        PadHintText.Visibility = Visibility.Visible;
        SignatureCanvas.Invalidate();
        UpdateTabState();
    }

    private void SignatureCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(SignatureCanvas);
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
            return;

        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Pen)
        {
            _activePenDown = true;
            _activePenPointerId = e.Pointer.PointerId;
        }
        else if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch && _activePenDown)
        {
            // Palm rejection while stylus is active
            return;
        }

        if (_activePointerId.HasValue && _activePointerId.Value != e.Pointer.PointerId)
            return;

        _activePointerId = e.Pointer.PointerId;
        _activeStroke = [new Vector2((float)pt.Position.X, (float)pt.Position.Y)];
        _rawStrokes.Add(_activeStroke);
        PadHintText.Visibility = Visibility.Collapsed;
        SignatureCanvas.CancelDirectManipulations();
        SignatureCanvas.CapturePointer(e.Pointer);
        SignatureCanvas.Invalidate();
        e.Handled = true;
    }

    private void SignatureCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_activeStroke is null) return;
        if (_activePointerId.HasValue && e.Pointer.PointerId != _activePointerId.Value) return;

        // Collect all high-frequency intermediate stylus/touch/mouse points for ultra-smooth curves
        var intermediates = e.GetIntermediatePoints(SignatureCanvas);
        for (var i = intermediates.Count - 1; i >= 0; i--)
        {
            var pos = intermediates[i].Position;
            var vec = new Vector2((float)pos.X, (float)pos.Y);
            if (_activeStroke.Count == 0 || Vector2.DistanceSquared(_activeStroke[^1], vec) >= 1.5f)
            {
                _activeStroke.Add(vec);
            }
        }

        SignatureCanvas.Invalidate();
        e.Handled = true;
    }

    private void SignatureCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Pen &&
            (!_activePenPointerId.HasValue || _activePenPointerId.Value == e.Pointer.PointerId))
        {
            _activePenDown = false;
            _activePenPointerId = null;
        }

        if (_activeStroke is null) return;
        if (_activePointerId.HasValue && e.Pointer.PointerId != _activePointerId.Value) return;
        _activeStroke = null;
        _activePointerId = null;
        SignatureCanvas.ReleasePointerCapture(e.Pointer);
        SignatureCanvas.Invalidate();
        UpdateTabState();
        e.Handled = true;
    }

    private void SignatureCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        var color = Color.FromArgb(
            255,
            (byte)((_inkColorArgb >> 16) & 0xFF),
            (byte)((_inkColorArgb >> 8) & 0xFF),
            (byte)(_inkColorArgb & 0xFF));

        using var strokeStyle = new CanvasStrokeStyle
        {
            StartCap = CanvasCapStyle.Round,
            EndCap = CanvasCapStyle.Round,
            LineJoin = CanvasLineJoin.Round
        };

        foreach (var stroke in _rawStrokes)
        {
            if (stroke.Count < 2) continue;

            using var builder = new CanvasPathBuilder(sender);
            builder.BeginFigure(stroke[0]);
            for (var i = 1; i < stroke.Count - 1; i++)
            {
                var mid = (stroke[i] + stroke[i + 1]) * 0.5f;
                builder.AddQuadraticBezier(stroke[i], mid);
            }
            builder.AddLine(stroke[^1]);
            builder.EndFigure(CanvasFigureLoop.Open);

            using var geo = CanvasGeometry.CreatePath(builder);
            ds.DrawGeometry(geo, color, _strokeWidth, strokeStyle);
        }
    }

    private void SavedListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedSaved = SavedListView.SelectedItem as SavedSignatureEntry;
        UpdateTabState();
    }

    private void DeleteSavedSignature_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string id)
        {
            SignatureStore.Remove(id);
            _selectedSaved = null;
            LoadSavedSignatures();
            UpdateTabState();
        }
    }

    private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_isSavedTab)
        {
            ResultSignature = _selectedSaved;
            return;
        }

        var normalized = NormalizeStrokes(_rawStrokes, out var aspectRatio);
        if (normalized.Count == 0)
        {
            args.Cancel = true;
            return;
        }

        if (SaveForReuseCheck.IsChecked == true)
        {
            ResultSignature = SignatureStore.SaveNew(SignatureNameBox.Text, normalized, _inkColorArgb, aspectRatio);
        }
        else
        {
            ResultSignature = new SavedSignatureEntry(
                Guid.NewGuid().ToString("N"),
                "Signature",
                normalized,
                _inkColorArgb,
                aspectRatio);
        }
    }

    private static List<List<NormalizedPoint>> NormalizeStrokes(List<List<Vector2>> strokes, out double aspectRatio)
    {
        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;

        foreach (var s in strokes)
        {
            foreach (var p in s)
            {
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
        }

        var w = Math.Max(12f, maxX - minX);
        var h = Math.Max(12f, maxY - minY);
        aspectRatio = w / (double)h;

        var result = new List<List<NormalizedPoint>>();
        foreach (var s in strokes)
        {
            if (s.Count < 2) continue;
            var norm = new List<NormalizedPoint>(s.Count);
            foreach (var p in s)
            {
                norm.Add(new NormalizedPoint(
                    Math.Clamp((p.X - minX) / w, 0, 1),
                    Math.Clamp((p.Y - minY) / h, 0, 1)));
            }
            result.Add(norm);
        }

        return result;
    }
}
