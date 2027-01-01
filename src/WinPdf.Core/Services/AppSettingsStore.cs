using System.Text.Json;
using System.Text.Json.Serialization;
using WinPdf.Core.Models;

namespace WinPdf.Core.Services;

public enum HistoryViewMode
{
    List = 0,
    Grid = 1
}

public enum AppThemePreference
{
    System = 0,
    Light = 1,
    Dark = 2
}

public enum WindowBackdropPreference
{
    Mica = 0,
    MicaAlt = 1,
    Acrylic = 2,
    None = 3
}

public enum AnimationPreference
{
    System = 0,
    AlwaysOn = 1,
    Off = 2
}

public enum DefaultZoomPreference
{
    ActualSize = 0,
    FitWidth = 1,
    FitPage = 2,
    Zoom125 = 3
}

public enum EfficiencyModePreference
{
    Auto = 0,
    AlwaysOn = 1,
    Off = 2
}

public enum ExternalPdfOpenBehavior
{
    AlwaysReuseWindow = 0,
    ReuseOnlyWhenEmpty = 1,
    AlwaysNewWindow = 2
}

public enum UpdateCheckTrigger
{
    EveryLaunch = 0,
    IntervalDays = 1
}

public sealed class AppSettings
{
    public HistoryViewMode HomeHistoryView { get; set; } = HistoryViewMode.List;
    public AppThemePreference AppTheme { get; set; } = AppThemePreference.System;
    public WindowBackdropPreference Backdrop { get; set; } = WindowBackdropPreference.Mica;
    public AnimationPreference Animations { get; set; } = AnimationPreference.System;
    public ReadingTheme DefaultReadingTheme { get; set; } = ReadingTheme.Light;
    public PageLayoutMode DefaultLayoutMode { get; set; } = PageLayoutMode.Single;
    public DefaultZoomPreference DefaultZoom { get; set; } = DefaultZoomPreference.ActualSize;
    public bool DefaultVerticalScrolling { get; set; } = true;
    public string? LastBatchOutputDirectory { get; set; }
    public bool OpenFolderAfterBatch { get; set; } = true;
    public EfficiencyModePreference EfficiencyMode { get; set; } = EfficiencyModePreference.Auto;
    public bool AutoSleepBackgroundTabs { get; set; } = true;
    public int BackgroundTabSleepSeconds { get; set; } = 60;
    public int MemoryPressureThresholdMb { get; set; } = 512;
    public bool SuspendWhenMinimized { get; set; } = true;
    public bool IsolateTabs { get; set; } = false;
    public ExternalPdfOpenBehavior ExternalPdfOpenBehavior { get; set; } = ExternalPdfOpenBehavior.AlwaysReuseWindow;

    // Navigation & Reading
    public double NavigationPaneWidth { get; set; } = 244.0;
    public bool DefaultNavPaneOpen { get; set; } = true;
    public bool DefaultHideAnnotations { get; set; } = false;
    public bool DefaultHighlightFormFields { get; set; } = true;
    public float WheelZoomStep { get; set; } = 0.15f;

    // Annotations & Editing
    public int DefaultEraserMode { get; set; } = 0; // 0 = Stroke, 1 = Brush
    public double DefaultEraserBrushSize { get; set; } = 18.0;
    public string DefaultAnnotationAuthor { get; set; } = Environment.UserName;
    public string DefaultPdfAuthor { get; set; } = Environment.UserName;
    public double DefaultFontSize { get; set; } = 13.0;

    // Updates
    public bool CheckForUpdatesOnLaunch { get; set; } = true;
    public UpdateCheckTrigger UpdateCheckTrigger { get; set; } = UpdateCheckTrigger.EveryLaunch;
    public int UpdateCheckIntervalDays { get; set; } = 7;
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }
    public string? SkippedUpdateVersion { get; set; }

    // Window placement (physical screen pixels of the normal/restored window + maximized state)
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }
    public int? WindowWidth { get; set; }
    public int? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; } = false;
}

[JsonSerializable(typeof(AppSettings))]
internal partial class AppSettingsJsonContext : JsonSerializerContext;

public static class AppSettingsStore
{
    private static string StorePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPdf", "settings.json");

    private static AppSettings? _cached;

    public static AppSettings Current => _cached ??= Load();

    public static event Action? SettingsChanged;

    public static AppSettings Load()
    {
        var loaded = LoadFrom(StorePath);
        _cached = loaded;
        return loaded;
    }

    public static AppSettings LoadFrom(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var parsed = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings);
                if (parsed is not null)
                    return parsed;
            }
        }
        catch
        {
        }

        return new AppSettings();
    }

    public static void Save(AppSettings? settings = null)
    {
        var target = settings ?? Current;
        _cached = target;
        SaveTo(target, StorePath);
        SettingsChanged?.Invoke();
    }

    public static void SaveTo(AppSettings settings, string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(settings, AppSettingsJsonContext.Default.AppSettings);
            File.WriteAllText(path, json);
        }
        catch
        {
        }
    }
}
