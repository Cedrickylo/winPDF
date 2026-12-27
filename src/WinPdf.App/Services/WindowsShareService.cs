using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinRT.Interop;

namespace WinPdf.App.Services;

/// <summary>
/// Triggers the native Windows 11 Share sheet for an open PDF file via IDataTransferManagerInterop.
/// </summary>
public static class WindowsShareService
{
    private static readonly Guid IDataTransferManagerIid = new("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");

    [ComImport]
    [Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDataTransferManagerInterop
    {
        IntPtr GetForWindow([In] IntPtr appWindow, [In] ref Guid riid);
        void ShowShareUIForWindow(IntPtr appWindow);
    }

    public static async Task ShareFileAsync(Window window, string filePath, string? title = null)
    {
        if (!File.Exists(filePath)) return;

        var storageFile = await StorageFile.GetFileFromPathAsync(filePath);
        var hwnd = WindowNative.GetWindowHandle(window);

        var interop = DataTransferManager.As<IDataTransferManagerInterop>();
        var iid = IDataTransferManagerIid;
        var ptr = interop.GetForWindow(hwnd, ref iid);
        var dtm = WinRT.MarshalInterface<DataTransferManager>.FromAbi(ptr);

        void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
        {
            sender.DataRequested -= OnDataRequested;
            var request = args.Request;
            request.Data.Properties.Title = string.IsNullOrWhiteSpace(title) ? storageFile.Name : title;
            request.Data.Properties.Description = $"Share {storageFile.Name}";
            request.Data.SetStorageItems(new IStorageItem[] { storageFile });
        }

        dtm.DataRequested += OnDataRequested;
        interop.ShowShareUIForWindow(hwnd);
    }
}
