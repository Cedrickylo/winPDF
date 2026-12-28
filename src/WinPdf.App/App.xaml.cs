using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinPdf.App;

public partial class App : Application
{
    private static readonly List<MainWindow> _windows = [];
    private static readonly Dictionary<string, (MainWindow Source, TabViewItem Tab)> _pendingTransfers = [];
    internal static bool HasCheckedStartupRecovery { get; set; }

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
        FlushAllRecoverySnapshots();
    }

    private static void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        FlushAllRecoverySnapshots();
    }

    private static void CurrentDomain_ProcessExit(object? sender, EventArgs e)
    {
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

        Services.SystemEffectsService.Initialize();
        var mainWindow = new MainWindow();
        Services.PowerEfficiencyService.Initialize(mainWindow.DispatcherQueue);
        mainWindow.Activate();

        if (cmdArgs.Length > 1)
        {
            var initialFiles = cmdArgs.Skip(1)
                .Where(p => File.Exists(p) && p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (initialFiles.Length > 0)
            {
                _ = mainWindow.OpenFilesAsync(initialFiles);
            }
        }
    }
}
