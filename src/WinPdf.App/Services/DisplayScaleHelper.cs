using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using WinPdf.Core.Rendering;
using WinRT.Interop;

namespace WinPdf.App.Services;

/// <summary>
/// Queries live per-monitor DPI scaling and display work areas for WinUI 3 windows, elements,
/// and arbitrary multi-monitor screen points (including before XamlRoot is realized).
/// </summary>
internal static partial class DisplayScaleHelper
{
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    /// <summary>
    /// Returns the live display scale factor (e.g. 1.0, 1.25, 1.5, 1.75, 2.0, 2.5) for a Window.
    /// Prefers XamlRoot.RasterizationScale once loaded and falls back to Win32 GetDpiForWindow
    /// during early construction before XamlRoot exists.
    /// </summary>
    public static double GetScaleForWindow(Window window)
    {
        var xamlScale = window.Content?.XamlRoot?.RasterizationScale ?? 0.0;
        if (xamlScale > 0.0)
            return DisplayScaleMath.NormalizeScale(xamlScale);

        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd != IntPtr.Zero)
            {
                var dpi = GetDpiForWindow(hwnd);
                if (dpi > 0)
                    return DisplayScaleMath.NormalizeScale(dpi / 96.0);
            }
        }
        catch
        {
        }

        return 1.0;
    }

    /// <summary>
    /// Returns the live display scale factor for a UIElement, falling back to its owning Window's
    /// Win32 DPI if called before the element enters the visual tree (prevents blurry initial renders).
    /// </summary>
    public static double GetScaleForElement(UIElement element)
    {
        var xamlScale = element.XamlRoot?.RasterizationScale ?? 0.0;
        if (xamlScale > 0.0)
            return DisplayScaleMath.NormalizeScale(xamlScale);

        var owner = App.FindWindowForContent(element);
        return owner is not null ? GetScaleForWindow(owner) : 1.0;
    }

    /// <summary>
    /// Returns the effective display scale factor for the monitor containing a physical screen point.
    /// </summary>
    public static double GetScaleForScreenPoint(int physicalX, int physicalY)
    {
        try
        {
            var monitor = MonitorFromPoint(new POINT { X = physicalX, Y = physicalY }, MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 && dpiX > 0)
            {
                return DisplayScaleMath.NormalizeScale(dpiX / 96.0);
            }
        }
        catch
        {
        }

        return 1.0;
    }

    /// <summary>
    /// Returns the physical-pixel work area (excluding taskbar) of the display hosting the window.
    /// </summary>
    public static RectInt32 GetWorkAreaForWindow(Window window)
    {
        try
        {
            var displayArea = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary);
            if (displayArea is not null)
                return displayArea.WorkArea;
        }
        catch
        {
        }

        return default;
    }

    /// <summary>
    /// Returns the physical-pixel work area (excluding taskbar) of the display containing a physical screen point.
    /// </summary>
    public static RectInt32 GetWorkAreaForScreenPoint(int physicalX, int physicalY)
    {
        try
        {
            var displayArea = DisplayArea.GetFromPoint(new PointInt32(physicalX, physicalY), DisplayAreaFallback.Primary);
            if (displayArea is not null)
                return displayArea.WorkArea;
        }
        catch
        {
        }

        return default;
    }

    /// <summary>
    /// Returns the physical-pixel work area (excluding taskbar) of the active display nearest to a
    /// saved screen rectangle. Safely falls back to the nearest connected monitor when a previously
    /// used display has been disconnected.
    /// </summary>
    public static RectInt32 GetWorkAreaForRect(RectInt32 rect)
    {
        try
        {
            var displayArea = DisplayArea.GetFromRect(rect, DisplayAreaFallback.Nearest);
            if (displayArea is not null)
                return displayArea.WorkArea;
        }
        catch
        {
        }

        return default;
    }
}
