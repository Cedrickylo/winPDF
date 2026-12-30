using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinPdf.App;

public partial class App : Application
{
    private static readonly List<MainWindow> _windows = [];
    private static readonly Dictionary<string, (MainWindow Source, TabViewItem Tab)> _pendingTransfers = [];
    private static Microsoft.UI.Dispatching.DispatcherQueue? _uiDispatcherQueue;
    internal static bool HasCheckedStartupRecovery { get; set; }
    internal static bool HasCheckedForUpdates { get; set; }
    internal static WinPdf.Core.Services.AppUpdateInfo? AvailableUpdate { get; private set; }
    internal static event Action<WinPdf.Core.Services.AppUpdateInfo?>? AvailableUpdateChanged;

    internal static void SetAvailableUpdate(WinPdf.Core.Services.AppUpdateInfo? update)
    {
        AvailableUpdate = update;
        AvailableUpdateChanged?.Invoke(update);
    }

    internal static async Task<bool> ConfirmAllWindowsCanCloseForUpdateAsync()
    {
        foreach (var win in _windows.ToArray())
        {
            var ok = await win.ConfirmUnsavedTabsForUpdateAsync();
            if (!ok)
                return false;
        }
        return true;
    }

    internal static void ExitForUpdate()
    {
        Services.SingleInstanceService.StopServer();
        foreach (var win in _windows.ToArray())
        {
            try { win.ForceCloseForUpdate(); } catch { }
        }
        try { Current.Exit(); } catch { }
    }

    public App()
    {
        InitializeComponent();
        UnhandledException += App_UnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        AppDomain.CurrentDomain.ProcessExit += CurrentDomain_ProcessExit;
    }

    public static IReadOnlyList<MainWindow> ActiveWindows => _windows;
    public static MainWindow? CurrentMainWindow => _windows.FirstOrDefault();

    public static async Task OpenInNewWindowAsync(string filePath)
    {
        var win = new MainWindow();
        win.Activate();
        if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            await win.OpenFileAsync(filePath);
    }

    public static IReadOnlyList<string> GetAllActiveRecoveryIds()
    {
        var ids = new List<string>();
        foreach (var w in _windows.ToArray())
        {
            ids.AddRange(w.GetActiveRecoveryIds());
        }
        return ids;
    }

    public static void FlushAllRecoverySnapshots()
    {
        foreach (var w in _windows.ToArray())
        {
            try { w.FlushAllRecoverySnapshots(); } catch { }
        }
    }

    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        TryLogCrash("App_UnhandledException", e.Exception, e.Message);
        FlushAllRecoverySnapshots();
    }

    private static void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        TryLogCrash("CurrentDomain_UnhandledException", e.ExceptionObject as Exception, e.ExceptionObject?.ToString());
        FlushAllRecoverySnapshots();
    }

    private static void TryLogCrash(string source, Exception? ex, string? message)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPdf");
            Directory.CreateDirectory(dir);
            var text = $"[{DateTimeOffset.Now:O}] {source}\nMessage: {message}\nException: {ex}\n";
            File.WriteAllText(Path.Combine(dir, "last_crash.txt"), text);
        }
        catch
        {
        }
    }

    private static void CurrentDomain_ProcessExit(object? sender, EventArgs e)
    {
        Services.SingleInstanceService.StopServer();
        FlushAllRecoverySnapshots();
    }

    internal static void RegisterWindow(MainWindow window)
    {
        if (!_windows.Contains(window))
            _windows.Add(window);
    }

    internal static void UnregisterWindow(MainWindow window)
    {
        _windows.Remove(window);
        if (_windows.Count == 0)
            Services.SingleInstanceService.StopServer();
    }

    public static MainWindow? FindWindowForContent(UIElement element)
    {
        var root = element.XamlRoot;
        if (root is not null)
        {
            foreach (var w in _windows)
            {
                if (w.Content?.XamlRoot == root)
                    return w;
            }
        }
        return _windows.FirstOrDefault();
    }

    internal static string RegisterTabTransfer(MainWindow source, TabViewItem tab)
    {
        var token = Guid.NewGuid().ToString("N");
        _pendingTransfers[token] = (source, tab);
        return token;
    }

    internal static bool TryConsumeTabTransfer(string token, out MainWindow source, out TabViewItem tab)
    {
        if (_pendingTransfers.Remove(token, out var entry))
        {
            source = entry.Source;
            tab = entry.Tab;
            return true;
        }
        source = null!;
        tab = null!;
        return false;
    }

    internal static void ClearTabTransfer(TabViewItem tab)
    {
        var key = _pendingTransfers.FirstOrDefault(kv => ReferenceEquals(kv.Value.Tab, tab)).Key;
        if (key is not null) _pendingTransfers.Remove(key);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmdArgs = Environment.GetCommandLineArgs();
        if (cmdArgs.Any(a => string.Equals(a, "--choose-default-pdf", StringComparison.OrdinalIgnoreCase)))
        {
            Services.DefaultAppService.ShowDefaultPdfDialog();
            Exit();
            return;
        }

        var initialFiles = cmdArgs.Skip(1)
            .Where(p => File.Exists(p) && p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFullPath)
            .ToArray();

        var openBehavior = WinPdf.Core.Services.AppSettingsStore.Current.ExternalPdfOpenBehavior;
        if (initialFiles.Length > 0 &&
            Services.SingleInstanceService.TryForwardToRunningInstance(initialFiles, openBehavior))
        {
            Exit();
            return;
        }

        _uiDispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        Services.SystemEffectsService.Initialize();
        var mainWindow = new MainWindow();
        Services.PowerEfficiencyService.Initialize(mainWindow.DispatcherQueue);
        mainWindow.Activate();

        Services.SingleInstanceService.StartServer(HandleExternalOpenRequestAsync);

        if (initialFiles.Length > 0)
        {
            _ = mainWindow.OpenFilesAsync(initialFiles);
        }
    }

    private static Task<bool> HandleExternalOpenRequestAsync(Services.ExternalOpenRequest request)
    {
        var validFiles = request.FilePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) && p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (validFiles.Length == 0)
            return Task.FromResult(false);

        var dq = _uiDispatcherQueue ?? CurrentMainWindow?.DispatcherQueue;
        if (dq is null)
            return Task.FromResult(false);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dq.TryEnqueue(() =>
        {
            var windows = _windows.ToArray();
            if (windows.Length == 0)
            {
                tcs.TrySetResult(false);
                return;
            }

            MainWindow? target = request.Behavior switch
            {
                WinPdf.Core.Services.ExternalPdfOpenBehavior.ReuseOnlyWhenEmpty =>
                    windows
                        .Where(w => !w.HasOpenDocuments)
                        .OrderByDescending(w => w.IsWindowActivated)
                        .ThenByDescending(w => w.LastActivatedUtc)
                        .FirstOrDefault(),
                WinPdf.Core.Services.ExternalPdfOpenBehavior.AlwaysReuseWindow =>
                    windows
                        .OrderByDescending(w => w.IsWindowActivated)
                        .ThenByDescending(w => w.LastActivatedUtc)
                        .FirstOrDefault(),
                _ => null
            };

            if (target is null)
            {
                tcs.TrySetResult(false);
                return;
            }

            tcs.TrySetResult(true);
            target.BringToForeground();
            _ = target.OpenFilesAsync(validFiles);
        }))
        {
            tcs.TrySetResult(false);
        }

        return tcs.Task;
    }
}
