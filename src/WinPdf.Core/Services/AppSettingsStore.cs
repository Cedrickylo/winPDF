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
        try
        {
            if (File.Exists(StorePath))
            {
                var json = File.ReadAllText(StorePath);
                var parsed = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings);
                if (parsed is not null)
                {
                    _cached = parsed;
                    return parsed;
                }
            }
        }
        catch
        {
        }

        _cached = new AppSettings();
        return _cached;
    }

    public static void Save(AppSettings? settings = null)
    {
        var target = settings ?? Current;
        _cached = target;
        try
        {
            var dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(target, AppSettingsJsonContext.Default.AppSettings);
            File.WriteAllText(StorePath, json);
        }
        catch
        {
        }

        SettingsChanged?.Invoke();
    }
}
