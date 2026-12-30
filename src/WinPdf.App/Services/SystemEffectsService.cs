using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System.Power;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinPdf.Core.Services;

namespace WinPdf.App.Services;

/// <summary>
/// Tracks live Windows 11 theme, transparency effects, and animation accessibility preferences
/// and synchronizes them with WinPDF's user settings across windows, flyouts, cascading submenus,
/// dropdown popups, and floating overlays.
/// </summary>
public static class SystemEffectsService
{
    private static readonly UISettings _uiSettings = new();
    private static readonly AccessibilitySettings _accessibilitySettings = new();
    private static readonly ConditionalWeakTable<MenuFlyout, MenuFlyoutBackdropWatcher> _menuWatchers = new();
    private static readonly ConditionalWeakTable<CommandBarFlyout, CommandBarFlyoutBackdropWatcher> _commandBarWatchers = new();
    private static readonly ConditionalWeakTable<ComboBox, ComboBoxBackdropHook> _comboHooks = new();
    private static readonly ConditionalWeakTable<Window, WindowBackdropTransitionState> _windowBackdropStates = new();
    private static bool _initialized;

    private const uint SPI_GETHIGHCONTRAST = 0x0042;
    private const uint HCF_HIGHCONTRASTON = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct HIGHCONTRASTW
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr lpszDefaultScheme;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref HIGHCONTRASTW pvParam, uint fWinIni);

    public static event Action? PreferencesChanged;

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        // UISettings.ColorValuesChanged also fires on Windows High Contrast transitions in unpackaged WinUI 3 apps.
        _uiSettings.ColorValuesChanged += (_, _) => RaiseChanged();
        _uiSettings.AdvancedEffectsEnabledChanged += (_, _) => RaiseChanged();
        _uiSettings.AnimationsEnabledChanged += (_, _) => RaiseChanged();
        try
        {
            // AccessibilitySettings.HighContrastChanged requires a CoreWindow and throws 0x80070490 in unpackaged WinUI 3 desktop apps.
            _accessibilitySettings.HighContrastChanged += (_, _) => RaiseChanged();
        }
        catch
        {
        }
        PowerEfficiencyService.EnsureEnergySaverMonitoring();
        try
        {
            PowerManager.EnergySaverStatusChanged += (_, _) => RaiseChanged();
        }
        catch
        {
        }
        PowerEfficiencyService.EnergySaverChanged += _ => RaiseChanged();
        AppSettingsStore.SettingsChanged += RaiseChanged;
    }

    private static void RaiseChanged() => PreferencesChanged?.Invoke();

    public static bool IsEnergySaverActive => PowerEfficiencyService.IsEnergySaverActive;

    public static bool IsHighContrast
    {
        get
        {
            try
            {
                return _accessibilitySettings.HighContrast;
            }
            catch
            {
                try
                {
                    var hc = new HIGHCONTRASTW { cbSize = (uint)Marshal.SizeOf<HIGHCONTRASTW>() };
                    return SystemParametersInfoW(SPI_GETHIGHCONTRAST, hc.cbSize, ref hc, 0) &&
                           (hc.dwFlags & HCF_HIGHCONTRASTON) != 0;
                }
                catch
                {
                    return false;
                }
            }
        }
    }
    public static bool SystemTransparencyEnabled => _uiSettings.AdvancedEffectsEnabled && !IsHighContrast;
    public static bool SystemAnimationsEnabled => _uiSettings.AnimationsEnabled;

    public static ElementTheme EffectiveTheme
    {
        get
        {
            if (IsHighContrast)
                return ElementTheme.Default;

            return AppSettingsStore.Current.AppTheme switch
            {
                AppThemePreference.Light => ElementTheme.Light,
                AppThemePreference.Dark => ElementTheme.Dark,
                _ => IsSystemDarkTheme() ? ElementTheme.Dark : ElementTheme.Light
            };
        }
    }

    public static bool EffectiveAnimationsEnabled => PowerBudgetPolicy.ShouldEnableAnimations(
        AppSettingsStore.Current.Animations,
        _uiSettings.AnimationsEnabled,
        IsEnergySaverActive);

    public static bool EffectiveTransparencyEnabled => PowerBudgetPolicy.ShouldEnableTransparency(
        IsHighContrast,
        _uiSettings.AdvancedEffectsEnabled,
        IsEnergySaverActive,
        AppSettingsStore.Current.Backdrop);

    public static TimeSpan TransitionDuration(int milliseconds) =>
        EffectiveAnimationsEnabled ? TimeSpan.FromMilliseconds(milliseconds) : TimeSpan.Zero;

    public static bool IsSystemDarkTheme()
    {
        var bg = _uiSettings.GetColorValue(UIColorType.Background);
        return (bg.R + bg.G + bg.B) < 384;
    }

    /// <summary>
    /// Creates a real DWM SystemBackdrop matching the user's current WindowBackdropPreference
    /// (Mica, Mica Alt, Desktop Acrylic, or null for Solid / transparency disabled).
    /// </summary>
    public static SystemBackdrop? CreateSystemBackdrop()
    {
        if (!EffectiveTransparencyEnabled) return null;

        var pref = AppSettingsStore.Current.Backdrop;
        return pref switch
        {
            WindowBackdropPreference.MicaAlt => MicaController.IsSupported()
                ? new MicaBackdrop { Kind = MicaKind.BaseAlt }
                : (DesktopAcrylicController.IsSupported() ? new DesktopAcrylicBackdrop() : null),
            WindowBackdropPreference.Acrylic => DesktopAcrylicController.IsSupported()
                ? new DesktopAcrylicBackdrop()
                : null,
            WindowBackdropPreference.Mica => MicaController.IsSupported()
                ? new MicaBackdrop { Kind = MicaKind.Base }
                : (DesktopAcrylicController.IsSupported() ? new DesktopAcrylicBackdrop() : null),
            _ => null
        };
    }

    private static bool BackdropMatchesCurrentPreference(SystemBackdrop? backdrop)
    {
        if (!EffectiveTransparencyEnabled)
            return backdrop is null;

        return AppSettingsStore.Current.Backdrop switch
        {
            WindowBackdropPreference.MicaAlt => MicaController.IsSupported()
                ? backdrop is MicaBackdrop m && m.Kind == MicaKind.BaseAlt
                : (DesktopAcrylicController.IsSupported() ? backdrop is DesktopAcrylicBackdrop : backdrop is null),
            WindowBackdropPreference.Acrylic => DesktopAcrylicController.IsSupported()
                ? backdrop is DesktopAcrylicBackdrop
                : backdrop is null,
            WindowBackdropPreference.Mica => MicaController.IsSupported()
                ? backdrop is MicaBackdrop m && m.Kind == MicaKind.Base
                : (DesktopAcrylicController.IsSupported() ? backdrop is DesktopAcrylicBackdrop : backdrop is null),
            _ => backdrop is null
        };
    }

    private static SolidColorBrush CreateSolidPopupBrush(bool isDark) => new(
        isDark ? Color.FromArgb(255, 44, 44, 46) : Color.FromArgb(255, 249, 249, 249));

    private static SolidColorBrush CreatePopupBorderBrush(bool isDark) => new(
        isDark ? Color.FromArgb(36, 255, 255, 255) : Color.FromArgb(28, 0, 0, 0));

    /// <summary>
    /// Builds a distinct in-app surface brush (for floating cards inside the window like the Search bar
    /// and in-window ComboBox dropdown popups) tuned cleanly for Mica, Mica Alt, Acrylic, and Solid
    /// in both Light and Dark themes.
    /// </summary>
    public static Brush CreateInAppFloatingSurfaceBrush(bool isDark)
    {
        if (!EffectiveTransparencyEnabled)
            return CreateSolidPopupBrush(isDark);

        var (tint, fallback, tintOpacity, luminosity) = AppSettingsStore.Current.Backdrop switch
        {
            WindowBackdropPreference.MicaAlt => isDark
                ? (Color.FromArgb(255, 18, 18, 22), Color.FromArgb(255, 24, 24, 28), 0.62, 0.88)
                : (Color.FromArgb(255, 226, 226, 232), Color.FromArgb(255, 234, 234, 240), 0.64, 0.90),
            WindowBackdropPreference.Acrylic => isDark
                ? (Color.FromArgb(255, 38, 38, 42), Color.FromArgb(255, 44, 44, 48), 0.32, 0.56)
                : (Color.FromArgb(255, 250, 250, 252), Color.FromArgb(255, 246, 246, 250), 0.36, 0.66),
            _ => isDark // Mica
                ? (Color.FromArgb(255, 34, 34, 38), Color.FromArgb(255, 40, 40, 44), 0.58, 0.84)
                : (Color.FromArgb(255, 244, 244, 248), Color.FromArgb(255, 248, 248, 250), 0.60, 0.88)
        };

        return new AcrylicBrush
        {
            TintColor = tint,
            FallbackColor = fallback,
            TintOpacity = tintOpacity,
            TintLuminosityOpacity = luminosity
        };
    }

    /// <summary>
    /// Applies the active theme and backdrop (Mica, Mica Alt, Acrylic, or Solid) to an in-app
    /// floating surface such as the document search card or fullscreen caption overlay.
    /// </summary>
    public static void ApplyToFloatingSurface(Border surface)
    {
        try
        {
            if (IsHighContrast)
            {
                surface.RequestedTheme = ElementTheme.Default;
                surface.ClearValue(Border.BackgroundProperty);
                surface.ClearValue(Border.BorderBrushProperty);
                return;
            }

            var theme = EffectiveTheme;
            var isDark = theme == ElementTheme.Dark;
            surface.RequestedTheme = theme;
            surface.Background = CreateInAppFloatingSurfaceBrush(isDark);
            surface.BorderBrush = CreatePopupBorderBrush(isDark);
        }
        catch
        {
        }
    }

    private static Style CreateMenuFlyoutPresenterStyle(ElementTheme theme, bool isDark, SystemBackdrop? backdrop)
    {
        var style = new Style(typeof(MenuFlyoutPresenter));
        if (Application.Current?.Resources.TryGetValue("DefaultMenuFlyoutPresenterStyle", out var baseObj) == true &&
            baseObj is Style baseStyle)
        {
            style.BasedOn = baseStyle;
        }

        Brush bg = backdrop is not null
            ? new SolidColorBrush(Colors.Transparent)
            : CreateSolidPopupBrush(isDark);

        style.Setters.Add(new Setter(MenuFlyoutPresenter.SystemBackdropProperty, backdrop));
        style.Setters.Add(new Setter(Control.BackgroundProperty, bg));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, CreatePopupBorderBrush(isDark)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
        style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, theme));
        return style;
    }

    private static Style CreateFlyoutPresenterStyle(ElementTheme theme, bool isDark, bool hasSystemBackdrop)
    {
        var style = new Style(typeof(FlyoutPresenter));
        if (Application.Current?.Resources.TryGetValue("DefaultFlyoutPresenterStyle", out var baseObj) == true &&
            baseObj is Style baseStyle)
        {
            style.BasedOn = baseStyle;
        }

        Brush bg = hasSystemBackdrop
            ? new SolidColorBrush(Colors.Transparent)
            : CreateSolidPopupBrush(isDark);

        style.Setters.Add(new Setter(Control.BackgroundProperty, bg));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, CreatePopupBorderBrush(isDark)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(14)));
        style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, theme));
        return style;
    }

    /// <summary>
    /// Updates the app-wide implicit MenuFlyoutPresenter style so every cascading MenuFlyoutSubItem
    /// submenu (and built-in context menu) automatically inherits the active Mica/MicaAlt/Acrylic/Solid backdrop.
    /// </summary>
    public static void SyncGlobalMenuPresenterStyle()
    {
        try
        {
            if (Application.Current?.Resources is null) return;
            if (IsHighContrast)
            {
                Application.Current.Resources.Remove(typeof(MenuFlyoutPresenter));
                return;
            }

            var theme = EffectiveTheme;
            var isDark = theme == ElementTheme.Dark;
            var backdrop = CreateSystemBackdrop();
            Application.Current.Resources[typeof(MenuFlyoutPresenter)] =
                CreateMenuFlyoutPresenterStyle(theme, isDark, backdrop);
        }
        catch
        {
        }
    }

    public static void ApplyToFlyout(FlyoutBase flyout)
    {
        try
        {
            SyncGlobalMenuPresenterStyle();

            if (IsHighContrast)
            {
                if (flyout is Flyout hf)
                {
                    hf.SystemBackdrop = null;
                    hf.ClearValue(Flyout.FlyoutPresenterStyleProperty);
                }
                else if (flyout is CommandBarFlyout hcbf)
                {
                    hcbf.SystemBackdrop = null;
                }
                else if (flyout is MenuFlyout hmf)
                {
                    hmf.SystemBackdrop = null;
                    hmf.ClearValue(MenuFlyout.MenuFlyoutPresenterStyleProperty);
                }
                return;
            }

            var theme = EffectiveTheme;
            var isDark = theme == ElementTheme.Dark;
            var backdrop = CreateSystemBackdrop();

            // Windowed popup host (ShouldConstrainToRootBounds = false) is required for real DWM SystemBackdrop
            flyout.ShouldConstrainToRootBounds = false;

            if (flyout is Flyout f)
            {
                f.SystemBackdrop = backdrop;
                f.FlyoutPresenterStyle = CreateFlyoutPresenterStyle(theme, isDark, backdrop is not null);
            }
            else if (flyout is CommandBarFlyout cbf)
            {
                cbf.SystemBackdrop = backdrop;
                if (!_commandBarWatchers.TryGetValue(cbf, out _))
                {
                    _commandBarWatchers.Add(cbf, new CommandBarFlyoutBackdropWatcher(cbf));
                }
            }
            else if (flyout is MenuFlyout mf)
            {
                mf.SystemBackdrop = backdrop;
                var presenterStyle = CreateMenuFlyoutPresenterStyle(theme, isDark, backdrop);
                mf.MenuFlyoutPresenterStyle = presenterStyle;

                ApplyToMenuSubItems(mf.Items, theme, isDark, presenterStyle);

                if (!_menuWatchers.TryGetValue(mf, out _))
                {
                    _menuWatchers.Add(mf, new MenuFlyoutBackdropWatcher(mf));
                }
            }
        }
        catch
        {
        }
    }

    private static void ApplyToMenuSubItems(IList<MenuFlyoutItemBase> items, ElementTheme theme, bool isDark, Style presenterStyle)
    {
        foreach (var item in items)
        {
            if (item is MenuFlyoutSubItem subItem)
            {
                subItem.RequestedTheme = theme;
                subItem.Resources[typeof(MenuFlyoutPresenter)] = presenterStyle;

                if (subItem.Items.Count > 0)
                    ApplyToMenuSubItems(subItem.Items, theme, isDark, presenterStyle);
            }
        }
    }

    /// <summary>
    /// Updates all currently open MenuFlyoutPresenter / FlyoutPresenter popups (including cached
    /// cascading MenuFlyoutSubItem submenus) to match the current backdrop and theme.
    /// </summary>
    public static void ApplyToOpenMenuPopups(XamlRoot? xamlRoot)
    {
        if (xamlRoot is null) return;
        try
        {
            if (IsHighContrast)
            {
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
                {
                    popup.SystemBackdrop = null;
                    if (popup.Child is MenuFlyoutPresenter mfp)
                    {
                        mfp.SystemBackdrop = null;
                        mfp.RequestedTheme = ElementTheme.Default;
                        mfp.ClearValue(Control.BackgroundProperty);
                        mfp.ClearValue(Control.BorderBrushProperty);
                    }
                    else if (popup.Child is FlyoutPresenter fp)
                    {
                        fp.RequestedTheme = ElementTheme.Default;
                        fp.ClearValue(Control.BackgroundProperty);
                        fp.ClearValue(Control.BorderBrushProperty);
                    }
                }
                return;
            }

            var theme = EffectiveTheme;
            var isDark = theme == ElementTheme.Dark;
            var borderBrush = CreatePopupBorderBrush(isDark);

            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
            {
                if (popup.Child is MenuFlyoutPresenter mfp)
                {
                    var wantsBackdrop = CreateSystemBackdrop() is not null;
                    if (!BackdropMatchesCurrentPreference(mfp.SystemBackdrop))
                        mfp.SystemBackdrop = CreateSystemBackdrop();
                    if (!BackdropMatchesCurrentPreference(popup.SystemBackdrop))
                        popup.SystemBackdrop = mfp.SystemBackdrop ?? CreateSystemBackdrop();

                    mfp.RequestedTheme = theme;
                    mfp.Background = wantsBackdrop
                        ? new SolidColorBrush(Colors.Transparent)
                        : CreateSolidPopupBrush(isDark);
                    mfp.BorderBrush = borderBrush;
                    mfp.BorderThickness = new Thickness(1);
                    mfp.CornerRadius = new CornerRadius(8);
                }
                else if (popup.Child is FlyoutPresenter fp)
                {
                    var wantsBackdrop = CreateSystemBackdrop() is not null && !popup.ShouldConstrainToRootBounds;
                    if (!popup.ShouldConstrainToRootBounds && !BackdropMatchesCurrentPreference(popup.SystemBackdrop))
                        popup.SystemBackdrop = CreateSystemBackdrop();

                    fp.RequestedTheme = theme;
                    fp.Background = wantsBackdrop
                        ? new SolidColorBrush(Colors.Transparent)
                        : CreateSolidPopupBrush(isDark);
                    fp.BorderBrush = borderBrush;
                    fp.BorderThickness = new Thickness(1);
                    fp.CornerRadius = new CornerRadius(8);
                }
                else if (popup.Child is FrameworkElement fe)
                {
                    var cmdBar = fe as CommandBarFlyoutCommandBar ?? FindCommandBarFlyoutPresenter(fe);
                    if (cmdBar is not null)
                    {
                        var wantsBackdrop = CreateSystemBackdrop() is not null && !popup.ShouldConstrainToRootBounds;
                        if (!popup.ShouldConstrainToRootBounds && !BackdropMatchesCurrentPreference(popup.SystemBackdrop))
                            popup.SystemBackdrop = CreateSystemBackdrop();

                        fe.RequestedTheme = theme;
                        cmdBar.RequestedTheme = theme;
                        cmdBar.Background = wantsBackdrop
                            ? new SolidColorBrush(Colors.Transparent)
                            : CreateSolidPopupBrush(isDark);
                    }
                }
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Attaches live backdrop support to a ComboBox so its dropdown popup blurs the live
    /// Mica / Mica Alt / Acrylic surface behind it (or renders solid when transparency is off)
    /// without triggering WinUI 3's raw Popup.SystemBackdrop transparency bug.
    /// </summary>
    public static void AttachComboBox(ComboBox combo)
    {
        if (_comboHooks.TryGetValue(combo, out _)) return;
        _comboHooks.Add(combo, new ComboBoxBackdropHook(combo));
    }

    public static void ApplyToComboBoxDropDown(ComboBox combo)
    {
        if (combo.XamlRoot is null) return;
        try
        {
            if (IsHighContrast)
            {
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(combo.XamlRoot))
                {
                    popup.SystemBackdrop = null;
                    if (popup.Child is FrameworkElement fe && FindNamedBorder(fe, "PopupBorder") is Border border)
                    {
                        fe.RequestedTheme = ElementTheme.Default;
                        border.ClearValue(Border.BackgroundProperty);
                        border.ClearValue(Border.BorderBrushProperty);
                    }
                }
                return;
            }

            var theme = EffectiveTheme;
            var isDark = theme == ElementTheme.Dark;
            var bg = CreateInAppFloatingSurfaceBrush(isDark);
            var borderBrush = CreatePopupBorderBrush(isDark);

            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(combo.XamlRoot))
            {
                if (popup.Child is FrameworkElement fe && FindNamedBorder(fe, "PopupBorder") is Border border)
                {
                    if (popup.SystemBackdrop is not null)
                        popup.SystemBackdrop = null;

                    fe.RequestedTheme = theme;
                    border.Background = bg;
                    border.BorderBrush = borderBrush;
                    border.BorderThickness = new Thickness(1);
                    border.CornerRadius = new CornerRadius(8);
                }
            }
        }
        catch
        {
        }
    }

    private static CommandBarFlyoutCommandBar? FindCommandBarFlyoutPresenter(DependencyObject root)
    {
        if (root is CommandBarFlyoutCommandBar cb) return cb;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindCommandBarFlyoutPresenter(VisualTreeHelper.GetChild(root, i));
            if (found is not null) return found;
        }
        return null;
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

    public static void ApplyToWindow(Window window, Panel rootElement, Border? fallbackLayer = null)
    {
        var highContrast = IsHighContrast;
        var theme = EffectiveTheme;
        if (rootElement.RequestedTheme != theme)
        {
            rootElement.RequestedTheme = theme;
        }

        SyncGlobalMenuPresenterStyle();

        var titleBar = window.AppWindow.TitleBar;

        if (highContrast)
        {
            if (_windowBackdropStates.TryGetValue(window, out var hcState))
                hcState.Cancel();

            if (fallbackLayer is not null)
            {
                fallbackLayer.Opacity = 0.0;
                fallbackLayer.ClearValue(Border.BackgroundProperty);
            }

            if (window.SystemBackdrop is not null)
                window.SystemBackdrop = null;

            rootElement.ClearValue(Panel.BackgroundProperty);
            ApplyToOpenMenuPopups(rootElement.XamlRoot);

            if (titleBar is not null)
            {
                titleBar.ButtonForegroundColor = null;
                titleBar.ButtonInactiveForegroundColor = null;
                titleBar.ButtonHoverForegroundColor = null;
                titleBar.ButtonHoverBackgroundColor = null;
                titleBar.ButtonBackgroundColor = null;
                titleBar.ButtonInactiveBackgroundColor = null;
            }
            return;
        }

        var isDark = theme == ElementTheme.Dark;
        var solidColor = isDark ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 243, 243, 243);
        var wantsTransparency = EffectiveTransparencyEnabled;

        if (fallbackLayer is not null)
        {
            ApplyWindowBackdropSmoothly(window, rootElement, fallbackLayer, solidColor, wantsTransparency);
        }
        else if (!wantsTransparency)
        {
            if (window.SystemBackdrop is not null)
                window.SystemBackdrop = null;

            if (rootElement.Background is not SolidColorBrush existingSolid || existingSolid.Color != solidColor)
                rootElement.Background = new SolidColorBrush(solidColor);
        }
        else
        {
            if (rootElement.Background is not SolidColorBrush existingBg || existingBg.Color.A != 0)
                rootElement.Background = new SolidColorBrush(Colors.Transparent);

            if (!BackdropMatchesCurrentPreference(window.SystemBackdrop))
            {
                window.SystemBackdrop = CreateSystemBackdrop();
            }
        }

        ApplyToOpenMenuPopups(rootElement.XamlRoot);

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

    private static bool ShouldAnimateBackdropCrossfade =>
        AppSettingsStore.Current.Animations != AnimationPreference.Off &&
        (AppSettingsStore.Current.Animations == AnimationPreference.AlwaysOn || _uiSettings.AnimationsEnabled);

    private static void ApplyWindowBackdropSmoothly(
        Window window,
        Panel rootElement,
        Border fallbackLayer,
        Color solidColor,
        bool wantsTransparency)
    {
        if (rootElement.Background is not SolidColorBrush existingBg || existingBg.Color.A != 0)
            rootElement.Background = new SolidColorBrush(Colors.Transparent);

        if (fallbackLayer.Background is not SolidColorBrush existingFallback || existingFallback.Color != solidColor)
            fallbackLayer.Background = new SolidColorBrush(solidColor);

        var state = _windowBackdropStates.GetOrCreateValue(window);

        // Initial window setup: apply immediately without an entrance fade.
        if (!state.Initialized)
        {
            state.Initialized = true;
            state.TargetTransparency = wantsTransparency;
            if (wantsTransparency)
            {
                fallbackLayer.Opacity = 0.0;
                if (!BackdropMatchesCurrentPreference(window.SystemBackdrop))
                    window.SystemBackdrop = CreateSystemBackdrop();
            }
            else
            {
                fallbackLayer.Opacity = 1.0;
                if (window.SystemBackdrop is not null)
                    window.SystemBackdrop = null;
            }
            return;
        }

        // Already at or animating toward the requested transparency state (e.g., duplicate OS event or theme/backdrop change).
        if (state.TargetTransparency == wantsTransparency)
        {
            if (wantsTransparency && !BackdropMatchesCurrentPreference(window.SystemBackdrop))
                window.SystemBackdrop = CreateSystemBackdrop();
            return;
        }

        state.TargetTransparency = wantsTransparency;
        var version = state.BeginNewTransition();
        var animate = ShouldAnimateBackdropCrossfade;

        if (!wantsTransparency)
        {
            // Phase 1: Smoothly fade the solid fallback layer from 0 -> 1 over the live Mica/Acrylic surface
            // (matching how Mica fades to solid on focus loss), then release SystemBackdrop once fully opaque
            // so DWM stops composing blur with zero flicker.
            if (!animate || fallbackLayer.Opacity >= 0.999)
            {
                fallbackLayer.Opacity = 1.0;
                if (window.SystemBackdrop is not null)
                    window.SystemBackdrop = null;
                return;
            }

            state.AnimateOpacity(
                fallbackLayer,
                toOpacity: 1.0,
                durationMs: 180,
                onCompleted: () =>
                {
                    if (state.Version != version || state.TargetTransparency) return;
                    fallbackLayer.Opacity = 1.0;
                    if (window.SystemBackdrop is not null)
                        window.SystemBackdrop = null;
                });
        }
        else
        {
            // Phase 2: Re-attach SystemBackdrop while the opaque fallback layer covers the window
            // (hiding DWM's initial backdrop frame), then smoothly fade the solid cover out 1 -> 0.
            if (!BackdropMatchesCurrentPreference(window.SystemBackdrop))
                window.SystemBackdrop = CreateSystemBackdrop();

            if (!animate || fallbackLayer.Opacity <= 0.001)
            {
                fallbackLayer.Opacity = 0.0;
                return;
            }

            state.ScheduleReveal(window.DispatcherQueue, delayMs: 32, () =>
            {
                if (state.Version != version || !state.TargetTransparency) return;
                state.AnimateOpacity(
                    fallbackLayer,
                    toOpacity: 0.0,
                    durationMs: 200,
                    onCompleted: () =>
                    {
                        if (state.Version != version || !state.TargetTransparency) return;
                        fallbackLayer.Opacity = 0.0;
                    });
            });
        }
    }

    private sealed class WindowBackdropTransitionState
    {
        private Storyboard? _storyboard;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _revealTimer;

        public bool Initialized { get; set; }
        public bool TargetTransparency { get; set; }
        public int Version { get; private set; }

        public int BeginNewTransition()
        {
            Cancel();
            return ++Version;
        }

        public void Cancel()
        {
            Version++;
            _revealTimer?.Stop();
            if (_storyboard is not null)
            {
                _storyboard.Stop();
                _storyboard = null;
            }
        }

        public void ScheduleReveal(Microsoft.UI.Dispatching.DispatcherQueue? dq, int delayMs, Action action)
        {
            if (dq is null)
            {
                action();
                return;
            }

            _revealTimer?.Stop();
            var timer = dq.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(delayMs);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                action();
            };
            _revealTimer = timer;
            timer.Start();
        }

        public void AnimateOpacity(Border target, double toOpacity, int durationMs, Action onCompleted)
        {
            var currentOpacity = target.Opacity;
            if (_storyboard is not null)
            {
                _storyboard.Stop();
                _storyboard = null;
            }

            target.Opacity = currentOpacity;

            var anim = new DoubleAnimation
            {
                From = currentOpacity,
                To = toOpacity,
                Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                EnableDependentAnimation = false
            };

            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, "Opacity");

            var sb = new Storyboard();
            sb.Children.Add(anim);
            sb.Completed += (_, _) =>
            {
                if (ReferenceEquals(_storyboard, sb))
                    _storyboard = null;
                onCompleted();
            };

            _storyboard = sb;
            sb.Begin();
        }
    }

    private sealed class MenuFlyoutBackdropWatcher
    {
        private readonly MenuFlyout _menuFlyout;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _subMenuPollTimer;

        public MenuFlyoutBackdropWatcher(MenuFlyout menuFlyout)
        {
            _menuFlyout = menuFlyout;
            _menuFlyout.Opened += OnOpened;
            _menuFlyout.Closed += OnClosed;
        }

        private void OnOpened(object? sender, object e)
        {
            ApplyToOpenMenuPopups(_menuFlyout.XamlRoot);

            if (!EffectiveTransparencyEnabled)
            {
                _subMenuPollTimer?.Stop();
                return;
            }

            if (_subMenuPollTimer is null && _menuFlyout.DispatcherQueue is not null)
            {
                _subMenuPollTimer = _menuFlyout.DispatcherQueue.CreateTimer();
                _subMenuPollTimer.Interval = TimeSpan.FromMilliseconds(90);
                _subMenuPollTimer.IsRepeating = true;
                _subMenuPollTimer.Tick += (_, _) =>
                {
                    if (!_menuFlyout.IsOpen || !EffectiveTransparencyEnabled)
                    {
                        _subMenuPollTimer.Stop();
                        return;
                    }
                    ApplyToOpenMenuPopups(_menuFlyout.XamlRoot);
                };
            }

            _subMenuPollTimer?.Start();
        }

        private void OnClosed(object? sender, object e)
        {
            _subMenuPollTimer?.Stop();
        }
    }

    private sealed class CommandBarFlyoutBackdropWatcher
    {
        private readonly CommandBarFlyout _flyout;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _subMenuPollTimer;

        public CommandBarFlyoutBackdropWatcher(CommandBarFlyout flyout)
        {
            _flyout = flyout;
            _flyout.Opened += OnOpened;
            _flyout.Closed += OnClosed;
        }

        private void OnOpened(object? sender, object e)
        {
            ApplyToOpenMenuPopups(_flyout.XamlRoot);

            if (!EffectiveTransparencyEnabled)
            {
                _subMenuPollTimer?.Stop();
                return;
            }

            if (_subMenuPollTimer is null && _flyout.DispatcherQueue is not null)
            {
                _subMenuPollTimer = _flyout.DispatcherQueue.CreateTimer();
                _subMenuPollTimer.Interval = TimeSpan.FromMilliseconds(90);
                _subMenuPollTimer.IsRepeating = true;
                _subMenuPollTimer.Tick += (_, _) =>
                {
                    if (!_flyout.IsOpen || !EffectiveTransparencyEnabled)
                    {
                        _subMenuPollTimer.Stop();
                        return;
                    }
                    ApplyToOpenMenuPopups(_flyout.XamlRoot);
                };
            }

            _subMenuPollTimer?.Start();
        }

        private void OnClosed(object? sender, object e)
        {
            _subMenuPollTimer?.Stop();
        }
    }

    private sealed class ComboBoxBackdropHook
    {
        private readonly ComboBox _combo;

        public ComboBoxBackdropHook(ComboBox combo)
        {
            _combo = combo;
            _combo.DropDownOpened += OnDropDownOpened;
        }

        private void OnDropDownOpened(object? sender, object e)
        {
            ApplyToComboBoxDropDown(_combo);
        }
    }
}
