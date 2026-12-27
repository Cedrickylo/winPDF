using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinPdf.Core.Services;

namespace WinPdf.App.Services;

/// <summary>
/// Tracks live Windows 11 theme, transparency effects, and animation accessibility preferences
/// and synchronizes them with WinPDF's user settings across windows, flyouts, and dropdown popups.
/// </summary>
public static class SystemEffectsService
{
    private static readonly UISettings _uiSettings = new();
    private static bool _initialized;

    public static event Action? PreferencesChanged;

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        _uiSettings.ColorValuesChanged += (_, _) => RaiseChanged();
        _uiSettings.AdvancedEffectsEnabledChanged += (_, _) => RaiseChanged();
        _uiSettings.AnimationsEnabledChanged += (_, _) => RaiseChanged();
        AppSettingsStore.SettingsChanged += RaiseChanged;
    }

    private static void RaiseChanged() => PreferencesChanged?.Invoke();

    public static bool SystemTransparencyEnabled => _uiSettings.AdvancedEffectsEnabled;
    public static bool SystemAnimationsEnabled => _uiSettings.AnimationsEnabled;

    public static ElementTheme EffectiveTheme
    {
        get
        {
            return AppSettingsStore.Current.AppTheme switch
            {
                AppThemePreference.Light => ElementTheme.Light,
                AppThemePreference.Dark => ElementTheme.Dark,
                _ => IsSystemDarkTheme() ? ElementTheme.Dark : ElementTheme.Light
            };
        }
    }

    public static bool EffectiveAnimationsEnabled => AppSettingsStore.Current.Animations switch
    {
        AnimationPreference.AlwaysOn => true,
        AnimationPreference.Off => false,
        _ => _uiSettings.AnimationsEnabled
    };

    public static bool EffectiveTransparencyEnabled =>
        _uiSettings.AdvancedEffectsEnabled &&
        AppSettingsStore.Current.Backdrop != WindowBackdropPreference.None;

    public static TimeSpan TransitionDuration(int milliseconds) =>
        EffectiveAnimationsEnabled ? TimeSpan.FromMilliseconds(milliseconds) : TimeSpan.Zero;

    public static bool IsSystemDarkTheme()
    {
        var bg = _uiSettings.GetColorValue(UIColorType.Background);
        return (bg.R + bg.G + bg.B) < 384;
    }

    /// <summary>
    /// Builds a real frosted AcrylicBrush (or opaque SolidColorBrush when transparency is off)
    /// tuned distinctly for Mica, Mica Alt, Acrylic, and Solid in both Light and Dark themes.
    /// </summary>
    public static Brush CreatePopupSurfaceBrush(bool isDark)
    {
        if (!EffectiveTransparencyEnabled)
        {
            return new SolidColorBrush(isDark
                ? Color.FromArgb(255, 44, 44, 46)
                : Color.FromArgb(255, 249, 249, 249));
        }

        var (tint, fallback, tintOpacity, luminosity) = AppSettingsStore.Current.Backdrop switch
        {
            WindowBackdropPreference.MicaAlt => isDark
                ? (Color.FromArgb(255, 28, 28, 32), Color.FromArgb(255, 32, 32, 36), 0.78, 0.92)
                : (Color.FromArgb(255, 236, 236, 240), Color.FromArgb(255, 240, 240, 244), 0.78, 0.94),
            WindowBackdropPreference.Acrylic => isDark
                ? (Color.FromArgb(255, 40, 40, 44), Color.FromArgb(255, 44, 44, 48), 0.56, 0.80)
                : (Color.FromArgb(255, 250, 250, 252), Color.FromArgb(255, 248, 248, 250), 0.58, 0.84),
            _ => isDark // Mica
                ? (Color.FromArgb(255, 38, 38, 42), Color.FromArgb(255, 42, 42, 46), 0.72, 0.88)
                : (Color.FromArgb(255, 246, 246, 248), Color.FromArgb(255, 248, 248, 250), 0.72, 0.90)
        };

        return new AcrylicBrush
        {
            TintColor = tint,
            FallbackColor = fallback,
            TintOpacity = tintOpacity,
            TintLuminosityOpacity = luminosity
        };
    }

    private static SolidColorBrush CreatePopupBorderBrush(bool isDark) => new(
        isDark ? Color.FromArgb(36, 255, 255, 255) : Color.FromArgb(28, 0, 0, 0));

    public static void ApplyToFlyout(FlyoutBase flyout)
    {
        try
        {
            var theme = EffectiveTheme;
            var isDark = theme == ElementTheme.Dark;
            var bg = CreatePopupSurfaceBrush(isDark);
            var border = CreatePopupBorderBrush(isDark);

            // Clear FlyoutBase.SystemBackdrop so frosted AcrylicBrush + CornerRadius=8 renders cleanly without see-through artifacts
            flyout.SystemBackdrop = null;

            if (flyout is Flyout f)
            {
                var style = new Style(typeof(FlyoutPresenter));
                style.Setters.Add(new Setter(Control.BackgroundProperty, bg));
                style.Setters.Add(new Setter(Control.BorderBrushProperty, border));
                style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
                style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
                style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(14)));
                style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, theme));
                f.FlyoutPresenterStyle = style;
            }
            else if (flyout is MenuFlyout mf)
            {
                var style = new Style(typeof(MenuFlyoutPresenter));
                style.Setters.Add(new Setter(Control.BackgroundProperty, bg));
                style.Setters.Add(new Setter(Control.BorderBrushProperty, border));
                style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
                style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
                style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, theme));
                mf.MenuFlyoutPresenterStyle = style;
            }
        }
        catch
        {
        }
    }

    public static void ApplyToComboBoxDropDown(ComboBox combo)
    {
        if (combo.XamlRoot is null) return;
        try
        {
            var theme = EffectiveTheme;
            var isDark = theme == ElementTheme.Dark;
            var bg = CreatePopupSurfaceBrush(isDark);
            var borderBrush = CreatePopupBorderBrush(isDark);

            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(combo.XamlRoot))
            {
                if (popup.Child is FrameworkElement fe)
                {
                    fe.RequestedTheme = theme;
                    if (FindNamedBorder(fe, "PopupBorder") is Border border)
                    {
                        border.Background = bg;
                        border.BorderBrush = borderBrush;
                        border.CornerRadius = new CornerRadius(8);
                    }
                }
            }
        }
        catch
        {
        }
    }

    private static Border? FindNamedBorder(DependencyObject root, string name)
    {
        if (root is Border b && b.Name == name) return b;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindNamedBorder(VisualTreeHelper.GetChild(root, i), name);
            if (found is not null) return found;
        }
        return null;
    }

    public static void ApplyToWindow(Window window, Panel rootElement)
    {
        var theme = EffectiveTheme;
        if (rootElement.RequestedTheme != theme)
        {
            rootElement.RequestedTheme = theme;
        }

        var isDark = theme == ElementTheme.Dark;

        if (!EffectiveTransparencyEnabled)
        {
            if (window.SystemBackdrop is not null)
                window.SystemBackdrop = null;

            var solidColor = isDark ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 243, 243, 243);
            if (rootElement.Background is not SolidColorBrush existingSolid || existingSolid.Color != solidColor)
                rootElement.Background = new SolidColorBrush(solidColor);
        }
        else
        {
            if (rootElement.Background is not SolidColorBrush existingBg || existingBg.Color.A != 0)
                rootElement.Background = new SolidColorBrush(Colors.Transparent);

            var pref = AppSettingsStore.Current.Backdrop;
            var needsUpdate = pref switch
            {
                WindowBackdropPreference.MicaAlt => window.SystemBackdrop is not MicaBackdrop m || m.Kind != MicaKind.BaseAlt,
                WindowBackdropPreference.Acrylic => window.SystemBackdrop is not DesktopAcrylicBackdrop,
                _ => window.SystemBackdrop is not MicaBackdrop m2 || m2.Kind != MicaKind.Base
            };

            if (needsUpdate)
            {
                window.SystemBackdrop = pref switch
                {
                    WindowBackdropPreference.MicaAlt => new MicaBackdrop { Kind = MicaKind.BaseAlt },
                    WindowBackdropPreference.Acrylic => new DesktopAcrylicBackdrop(),
                    _ => new MicaBackdrop { Kind = MicaKind.Base }
                };
            }
        }

        var titleBar = window.AppWindow.TitleBar;
        if (titleBar is not null)
        {
            titleBar.ButtonForegroundColor = isDark ? Colors.White : Color.FromArgb(255, 24, 24, 24);
            titleBar.ButtonInactiveForegroundColor = isDark
                ? Color.FromArgb(255, 160, 160, 160)
                : Color.FromArgb(255, 110, 110, 110);
            titleBar.ButtonHoverForegroundColor = isDark ? Colors.White : Colors.Black;
            titleBar.ButtonHoverBackgroundColor = isDark
                ? Color.FromArgb(24, 255, 255, 255)
                : Color.FromArgb(16, 0, 0, 0);
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        }
    }
}
