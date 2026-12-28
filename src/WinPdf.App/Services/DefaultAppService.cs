using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WinPdf.App.Services;

/// <summary>
/// Helpers for checking/changing the default .pdf viewer and toggling the
/// File Explorer PDF thumbnail preview shell extension.
/// </summary>
public static class DefaultAppService
{
    public const string ProgId = "WinPDF.Document";
    public const string ThumbnailClsid = "{E5B4C2A1-7D3F-4B9E-8F6A-2C4D9E1A3B5F}";
    private const string ThumbnailHandlerGuid = "{E357FCCD-A995-4576-B01F-234630154E96}";
    private const uint OAIF_ALLOW_REGISTRATION = 0x00000001;
    private const uint OAIF_REGISTER_EXT = 0x00000002;
    private const uint OAIF_FORCE_REGISTRATION = 0x00000020;
    private const int SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENASINFO
    {
        public string pcszFile;
        public string? pcszClass;
        public uint oaifInFlags;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHOpenWithDialog(IntPtr hwndParent, ref OPENASINFO oai);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    public static bool IsDefaultPdfViewer()
    {
        try
        {
            string[] subKeys =
            [
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf\UserChoiceLatest\ProgId",
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf\UserChoice"
            ];

            foreach (var subKey in subKeys)
            {
                using var key = Registry.CurrentUser.OpenSubKey(subKey);
                var progId = key?.GetValue("ProgId") as string;
                if (!string.IsNullOrEmpty(progId))
                {
                    return string.Equals(progId, ProgId, StringComparison.OrdinalIgnoreCase)
                        || progId.Contains("WinPdf", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch { }
        return false;
    }

    public static void ShowDefaultPdfDialog()
    {
        try
        {
            var isPerMachine = false;
            using (var key = Registry.LocalMachine.OpenSubKey(@"Software\RegisteredApplications"))
            {
                isPerMachine = key?.GetValue("WinPDF") is string;
            }

            var uri = isPerMachine
                ? "ms-settings:defaultapps?registeredAppMachine=WinPDF"
                : "ms-settings:defaultapps?registeredAppUser=WinPDF";

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:defaultapps")
                {
                    UseShellExecute = true
                });
            }
            catch { }
        }
    }

    public static string ShellExtComHostPath =>
        Path.Combine(AppContext.BaseDirectory, "WinPdf.ShellExt.comhost.dll");

    public static bool IsExplorerThumbnailAvailable => File.Exists(ShellExtComHostPath);

    public static bool IsExplorerThumbnailEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"Software\Classes\.pdf\ShellEx\{ThumbnailHandlerGuid}");
            var clsid = key?.GetValue(null) as string;
            return string.Equals(clsid, ThumbnailClsid, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetExplorerThumbnailEnabled(bool enable, out string? error)
    {
        error = null;
        try
        {
            if (enable)
            {
                var dllPath = ShellExtComHostPath;
                if (!File.Exists(dllPath))
                {
                    error = "WinPdf.ShellExt.comhost.dll was not found beside the application.";
                    return false;
                }

                var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "winpdf.ico");

                using (var clsidKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\CLSID\{ThumbnailClsid}"))
                {
                    clsidKey.SetValue(null, "WinPDF Thumbnail Provider");
                    clsidKey.SetValue("DisableProcessIsolation", 0, RegistryValueKind.DWord);
                    // TypeOverlay tells File Explorer to display the small WinPDF icon in the bottom-right corner
                    if (File.Exists(iconPath))
                        clsidKey.SetValue("TypeOverlay", $"{iconPath},0");
                }

                using (var inproc = Registry.CurrentUser.CreateSubKey($@"Software\Classes\CLSID\{ThumbnailClsid}\InprocServer32"))
                {
                    inproc.SetValue(null, dllPath);
                    inproc.SetValue("ThreadingModel", "Apartment");
                }

                using (var shellEx = Registry.CurrentUser.CreateSubKey($@"Software\Classes\.pdf\ShellEx\{ThumbnailHandlerGuid}"))
                {
                    shellEx.SetValue(null, ThumbnailClsid);
                }
            }
            else
            {
                using (var shellEx = Registry.CurrentUser.OpenSubKey($@"Software\Classes\.pdf\ShellEx\{ThumbnailHandlerGuid}", writable: true))
                {
                    if (shellEx is not null && string.Equals(shellEx.GetValue(null) as string, ThumbnailClsid, StringComparison.OrdinalIgnoreCase))
                    {
                        shellEx.DeleteValue(string.Empty, throwOnMissingValue: false);
                    }
                }
                Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\CLSID\{ThumbnailClsid}", throwOnMissingSubKey: false);
            }

            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
