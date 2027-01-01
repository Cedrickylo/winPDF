using WinPdf.Core.Rendering;
using WinPdf.Core.Services;
using Xunit;

namespace WinPdf.Tests;

public sealed class WindowPlacementTests : IDisposable
{
    private readonly string _tempDir;

    public WindowPlacementTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"winpdf_winplace_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void ComputeRestoredWindowBounds_PreservesExactNormalBounds()
    {
        var (x, y, w, h) = DisplayScaleMath.ComputeRestoredWindowBounds(
            savedX: 240,
            savedY: 95,
            savedWidthPx: 1280,
            savedHeightPx: 820,
            minWidthDip: 560,
            minHeightDip: 440,
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidthPx: 1920,
            workAreaHeightPx: 1040,
            scaleFactor: 1.0);

        Assert.Equal((240, 95, 1280, 820), (x, y, w, h));
    }

    [Fact]
    public void ComputeRestoredWindowBounds_PreservesWindowsSnappedDwmInvisibleBorders()
    {
        // Windows 10/11 left-half snap on 1920x1040 @ 100% DPI: X=-7, Y=0, W=974, H=1047
        var leftSnap = DisplayScaleMath.ComputeRestoredWindowBounds(
            savedX: -7,
            savedY: 0,
            savedWidthPx: 974,
            savedHeightPx: 1047,
            minWidthDip: 560,
            minHeightDip: 440,
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidthPx: 1920,
            workAreaHeightPx: 1040,
            scaleFactor: 1.0);
        Assert.Equal((-7, 0, 974, 1047), leftSnap);

        // Windows 10/11 right-half snap on 1920x1040 @ 100% DPI: X=953, Y=0, W=974, H=1047
        var rightSnap = DisplayScaleMath.ComputeRestoredWindowBounds(
            savedX: 953,
            savedY: 0,
            savedWidthPx: 974,
            savedHeightPx: 1047,
            minWidthDip: 560,
            minHeightDip: 440,
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidthPx: 1920,
            workAreaHeightPx: 1040,
            scaleFactor: 1.0);
        Assert.Equal((953, 0, 974, 1047), rightSnap);
    }

    [Fact]
    public void ComputeRestoredWindowBounds_RescuesDisconnectedMonitorAndOversizedWindow()
    {
        // Previously on disconnected Monitor 2 at X=2100; nearest monitor is primary 0..1920
        var rescued = DisplayScaleMath.ComputeRestoredWindowBounds(
            savedX: 2100,
            savedY: 120,
            savedWidthPx: 1360,
            savedHeightPx: 880,
            minWidthDip: 560,
            minHeightDip: 440,
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidthPx: 1920,
            workAreaHeightPx: 1040,
            scaleFactor: 1.0);

        Assert.Equal(560, rescued.X); // flush right inside work area (1920 - 1360)
        Assert.Equal(120, rescued.Y);
        Assert.Equal(1360, rescued.WidthPx);
        Assert.Equal(880, rescued.HeightPx);

        // Previously 2500x1600 on 4K display, now on 1920x1040 display
        var shrunk = DisplayScaleMath.ComputeRestoredWindowBounds(
            savedX: 50,
            savedY: -200,
            savedWidthPx: 2500,
            savedHeightPx: 1600,
            minWidthDip: 560,
            minHeightDip: 440,
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidthPx: 1920,
            workAreaHeightPx: 1040,
            scaleFactor: 1.0);

        Assert.Equal(0, shrunk.X);
        Assert.Equal(0, shrunk.Y);
        Assert.Equal(1920, shrunk.WidthPx);
        Assert.Equal(1040, shrunk.HeightPx);
    }

    [Fact]
    public void ComputeRestoredWindowBounds_SupportsNegativeMultiMonitorAndEnforcesMinimumSize()
    {
        // Monitor placed to the left of primary: X=-1920..0
        var negMonitor = DisplayScaleMath.ComputeRestoredWindowBounds(
            savedX: -1700,
            savedY: 100,
            savedWidthPx: 1360,
            savedHeightPx: 880,
            minWidthDip: 560,
            minHeightDip: 440,
            workAreaX: -1920,
            workAreaY: 0,
            workAreaWidthPx: 1920,
            workAreaHeightPx: 1040,
            scaleFactor: 1.0);
        Assert.Equal((-1700, 100, 1360, 880), negMonitor);

        // Tiny dimensions clamp up to DPI-scaled minimum (560*1.5=840, 440*1.5=660)
        var minClamped = DisplayScaleMath.ComputeRestoredWindowBounds(
            savedX: 100,
            savedY: 100,
            savedWidthPx: 120,
            savedHeightPx: 90,
            minWidthDip: 560,
            minHeightDip: 440,
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidthPx: 2560,
            workAreaHeightPx: 1400,
            scaleFactor: 1.5);
        Assert.Equal((100, 100, 840, 660), minClamped);
    }

    [Fact]
    public void AlignRestoredBoundsToWorkArea_KeepsSameMonitor_AndRelocatesWhenMovedToAnotherMonitor()
    {
        // Restored bounds already on Monitor 1 -> unchanged
        var same = DisplayScaleMath.AlignRestoredBoundsToWorkArea(
            restoredX: 200,
            restoredY: 100,
            restoredWidthPx: 1200,
            restoredHeightPx: 800,
            minWidthDip: 560,
            minHeightDip: 440,
            workAreaX: 0,
            workAreaY: 0,
            workAreaWidthPx: 1920,
            workAreaHeightPx: 1040,
            scaleFactor: 1.0);
        Assert.Equal((200, 100, 1200, 800), same);

        // Maximized window moved via Win+Shift+Right to Monitor 2 (1920, 0, 1920, 1040)
        var moved = DisplayScaleMath.AlignRestoredBoundsToWorkArea(
            restoredX: 200,
            restoredY: 100,
            restoredWidthPx: 1200,
            restoredHeightPx: 800,
            minWidthDip: 560,
            minHeightDip: 440,
            workAreaX: 1920,
            workAreaY: 0,
            workAreaWidthPx: 1920,
            workAreaHeightPx: 1040,
            scaleFactor: 1.0);
        Assert.Equal(1920 + (1920 - 1200) / 2, moved.X);
        Assert.Equal((1040 - 800) / 2, moved.Y);
        Assert.Equal(1200, moved.WidthPx);
        Assert.Equal(800, moved.HeightPx);
    }

    [Fact]
    public void AppSettingsStore_RoundTripsWindowPlacement_AndHandlesLegacyJson()
    {
        var path = Path.Combine(_tempDir, "settings.json");

        // 1. Round-trip saved maximized window + normal bounds
        var saved = new AppSettings
        {
            WindowX = 145,
            WindowY = 62,
            WindowWidth = 1440,
            WindowHeight = 910,
            WindowMaximized = true
        };
        AppSettingsStore.SaveTo(saved, path);

        var loaded = AppSettingsStore.LoadFrom(path);
        Assert.Equal(145, loaded.WindowX);
        Assert.Equal(62, loaded.WindowY);
        Assert.Equal(1440, loaded.WindowWidth);
        Assert.Equal(910, loaded.WindowHeight);
        Assert.True(loaded.WindowMaximized);

        // 2. Legacy settings.json without window placement properties loads defaults cleanly
        File.WriteAllText(path, """{"AppTheme":2,"DefaultVerticalScrolling":false}""");
        var legacy = AppSettingsStore.LoadFrom(path);
        Assert.Equal(AppThemePreference.Dark, legacy.AppTheme);
        Assert.False(legacy.DefaultVerticalScrolling);
        Assert.Null(legacy.WindowX);
        Assert.Null(legacy.WindowY);
        Assert.Null(legacy.WindowWidth);
        Assert.Null(legacy.WindowHeight);
        Assert.False(legacy.WindowMaximized);
    }

    [Fact]
    public void ComputeInitialPdfZoom_AutoShrinksInSmallWindow_AndPreservesBaselineForWidening()
    {
        // Opening a standard 820-DIP page in a narrow 420-DIP viewport with ActualSize (100%):
        // must auto-shrink to fit (420 - 48) / 820 ≈ 0.4537 and remember 1.0f baseline.
        var smallActual = DisplayScaleMath.ComputeInitialPdfZoom(
            viewportWidth: 420,
            viewportHeight: 620,
            pageTotalWidth: 820,
            pageLogicalHeight: 1061,
            preference: DefaultZoomPreference.ActualSize);
        Assert.Equal((float)((420.0 - 48.0) / 820.0), smallActual.TargetZoom, 4);
        Assert.Equal(1.0f, smallActual.PreferredZoomBeforeShrink);

        // Opening in a wide 1200-DIP viewport with ActualSize stays at 100% with no shrink baseline.
        var wideActual = DisplayScaleMath.ComputeInitialPdfZoom(
            viewportWidth: 1200,
            viewportHeight: 800,
            pageTotalWidth: 820,
            pageLogicalHeight: 1061,
            preference: DefaultZoomPreference.ActualSize);
        Assert.Equal(1.0f, wideActual.TargetZoom, 4);
        Assert.Null(wideActual.PreferredZoomBeforeShrink);

        // Zoom125 in a medium 900-DIP viewport (820 * 1.25 = 1025 > 852) auto-shrinks and records 1.25f baseline.
        var medium125 = DisplayScaleMath.ComputeInitialPdfZoom(
            viewportWidth: 900,
            viewportHeight: 800,
            pageTotalWidth: 820,
            pageLogicalHeight: 1061,
            preference: DefaultZoomPreference.Zoom125);
        Assert.Equal((float)((900.0 - 48.0) / 820.0), medium125.TargetZoom, 4);
        Assert.Equal(1.25f, medium125.PreferredZoomBeforeShrink);

        // Double-page spread (1132 DIP) in a 680-DIP viewport shrinks cleanly to fit both pages.
        var spreadSmall = DisplayScaleMath.ComputeInitialPdfZoom(
            viewportWidth: 680,
            viewportHeight: 700,
            pageTotalWidth: 1132,
            pageLogicalHeight: 725,
            preference: DefaultZoomPreference.ActualSize);
        Assert.Equal((float)((680.0 - 48.0) / 1132.0), spreadSmall.TargetZoom, 4);
        Assert.Equal(1.0f, spreadSmall.PreferredZoomBeforeShrink);

        // FitWidth and FitPage compute exact fit zooms without artificial baseline.
        var fitWidth = DisplayScaleMath.ComputeInitialPdfZoom(
            viewportWidth: 500,
            viewportHeight: 700,
            pageTotalWidth: 820,
            pageLogicalHeight: 1061,
            preference: DefaultZoomPreference.FitWidth);
        Assert.Equal((float)((500.0 - 56.0) / 820.0), fitWidth.TargetZoom, 4);
        Assert.Null(fitWidth.PreferredZoomBeforeShrink);

        var fitPage = DisplayScaleMath.ComputeInitialPdfZoom(
            viewportWidth: 500,
            viewportHeight: 500,
            pageTotalWidth: 820,
            pageLogicalHeight: 1061,
            preference: DefaultZoomPreference.FitPage);
        var expectedFitPage = (float)Math.Min((500.0 - 56.0) / 820.0, (500.0 - 40.0) / 1061.0);
        Assert.Equal(expectedFitPage, fitPage.TargetZoom, 4);
        Assert.Null(fitPage.PreferredZoomBeforeShrink);
    }
}
