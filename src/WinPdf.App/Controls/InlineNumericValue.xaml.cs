using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using WinPdf.Core.Rendering;

namespace WinPdf.App.Controls;

/// <summary>
/// Compact clickable numeric value badge that switches in-place to a TextBox on click/tap
/// so users can type exact custom numbers for slider-backed controls.
/// </summary>
public sealed partial class InlineNumericValue : UserControl
{
    private bool _isEditing;
    private double _value;
    private double _minValue;
    private double _maxValue = 100.0;
    private string _unit = string.Empty;
    private int _decimalPlaces;
    private string _accessibleName = "Numeric value";
    private string _toolTipText = "Click or tap to type a custom value";

    public InlineNumericValue()
    {
        InitializeComponent();
        IsEnabledChanged += InlineNumericValue_IsEnabledChanged;
        UpdateDisplayText();
        UpdateAccessibility();
    }

    public event Action<double>? ValueCommitted;

    public bool IsEditing => _isEditing;

    public double Value
    {
        get => _value;
        set
        {
            _value = value;
            if (!_isEditing)
                UpdateDisplayText();
        }
    }

    public double MinValue
    {
        get => _minValue;
        set => _minValue = value;
    }

    public double MaxValue
    {
        get => _maxValue;
        set => _maxValue = value;
    }

    public string Unit
    {
        get => _unit;
        set
        {
            _unit = value ?? string.Empty;
            if (!_isEditing)
                UpdateDisplayText();
        }
    }

    public int DecimalPlaces
    {
        get => _decimalPlaces;
        set
        {
            _decimalPlaces = Math.Clamp(value, 0, 2);
            if (!_isEditing)
                UpdateDisplayText();
        }
    }

    public double InputWidth
    {
        get => EditBox.Width;
        set => EditBox.Width = Math.Max(40.0, value);
    }

    public string AccessibleName
    {
        get => _accessibleName;
        set
        {
            _accessibleName = string.IsNullOrWhiteSpace(value) ? "Numeric value" : value;
            UpdateAccessibility();
        }
    }

    public string ToolTipText
    {
        get => _toolTipText;
        set
        {
            _toolTipText = string.IsNullOrWhiteSpace(value) ? "Click or tap to type a custom value" : value;
            UpdateAccessibility();
        }
    }

    public void BeginEdit()
    {
        if (!IsEnabled || _isEditing) return;
        _isEditing = true;
        EditBox.Text = FormatRawNumber(_value);
        DisplayButton.Visibility = Visibility.Collapsed;
        EditBox.Visibility = Visibility.Visible;
        EditBox.UpdateLayout();

        if (EditBox.Focus(FocusState.Programmatic))
        {
            EditBox.SelectAll();
        }
        else
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isEditing && EditBox.Visibility == Visibility.Visible)
                {
                    EditBox.Focus(FocusState.Programmatic);
                    EditBox.SelectAll();
                }
            });
        }
    }

    public void CancelEdit()
    {
        if (!_isEditing) return;
        _isEditing = false;
        EditBox.Visibility = Visibility.Collapsed;
        DisplayButton.Visibility = Visibility.Visible;
        UpdateDisplayText();
    }

    private void CommitEdit(bool returnFocusToButton)
    {
        if (!_isEditing) return;
        var rawText = EditBox.Text;
        _isEditing = false;
        EditBox.Visibility = Visibility.Collapsed;
        DisplayButton.Visibility = Visibility.Visible;

        if (DisplayScaleMath.TryParseNumericInput(rawText, _unit, _minValue, _maxValue, out var parsed))
        {
            var rounded = Math.Round(parsed, _decimalPlaces, MidpointRounding.AwayFromZero);
            _value = Math.Clamp(rounded, _minValue, _maxValue);
            UpdateDisplayText();
            ValueCommitted?.Invoke(_value);
        }
        else
        {
            UpdateDisplayText();
        }

        if (returnFocusToButton && IsEnabled)
        {
            DisplayButton.Focus(FocusState.Programmatic);
        }
    }

    private string FormatRawNumber(double v) => _decimalPlaces switch
    {
        1 => Math.Round(v, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture),
        2 => Math.Round(v, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture),
        _ => Math.Round(v, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)
    };

    private void UpdateDisplayText()
    {
        if (DisplayText is null) return;
        DisplayText.Text = $"{FormatRawNumber(_value)}{_unit}";
    }

    private void UpdateAccessibility()
    {
        if (DisplayButton is not null)
        {
            AutomationProperties.SetName(DisplayButton, $"{_accessibleName} (tap to type custom value)");
            ToolTipService.SetToolTip(DisplayButton, _toolTipText);
        }
        if (EditBox is not null)
        {
            AutomationProperties.SetName(EditBox, _accessibleName);
        }
    }

    private void InlineNumericValue_IsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsEnabled && _isEditing)
            CancelEdit();
    }

    private void DisplayButton_Click(object sender, RoutedEventArgs e) => BeginEdit();

    private void EditBox_GotFocus(object sender, RoutedEventArgs e) => EditBox.SelectAll();

    private void EditBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            CommitEdit(returnFocusToButton: true);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            CancelEdit();
            if (IsEnabled)
                DisplayButton.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
    }

    private void EditBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isEditing)
            CommitEdit(returnFocusToButton: false);
    }
}
