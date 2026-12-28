using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Printing;
using Windows.Graphics.Printing;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinRT.Interop;

namespace WinPdf.App.Services;

/// <summary>
/// Native Windows 11 printing service backed by PDFium high-resolution page rendering.
/// </summary>
public sealed class PdfPrintService : IDisposable
{
    private readonly Window _window;
    private readonly PdfiumDocumentSession _session;
    private PrintManager? _printManager;
    private PrintDocument? _printDocument;
    private IPrintDocumentSource? _printDocSource;
    private PrintTaskOptions? _printTaskOptions;
    private readonly List<UIElement> _printPages = [];

    public PdfPrintService(Window window, PdfiumDocumentSession session)
    {
        _window = window;
        _session = session;
    }

    public async Task ShowPrintDialogAsync()
    {
        var hwnd = WindowNative.GetWindowHandle(_window);
        _printManager = PrintManagerInterop.GetForWindow(hwnd);
        _printManager.PrintTaskRequested += OnPrintTaskRequested;

        _printDocument = new PrintDocument();
        _printDocSource = _printDocument.DocumentSource;
        _printDocument.Paginate += OnPaginate;
        _printDocument.GetPreviewPage += OnGetPreviewPage;
        _printDocument.AddPages += OnAddPages;

        try
        {
            await PrintManagerInterop.ShowPrintUIForWindowAsync(hwnd);
        }
        catch
        {
            Cleanup();
            throw;
        }
    }

    private void OnPrintTaskRequested(PrintManager sender, PrintTaskRequestedEventArgs args)
    {
        var task = args.Request.CreatePrintTask(_session.Info.FileName, sourceRequested =>
        {
            if (_printDocSource is not null)
            {
                sourceRequested.SetSource(_printDocSource);
            }
        });

        task.Completed += (_, _) =>
        {
            _window.DispatcherQueue.TryEnqueue(Cleanup);
        };
    }

    private void OnPaginate(object sender, PaginateEventArgs e)
    {
        _printTaskOptions = e.PrintTaskOptions;
        _printDocument?.SetPreviewPageCount(_session.PageCount, PreviewPageCountType.Final);
    }

    private void OnGetPreviewPage(object sender, GetPreviewPageEventArgs e)
    {
        var pageIndex = Math.Clamp(e.PageNumber - 1, 0, Math.Max(0, _session.PageCount - 1));
        var pageSize = _printTaskOptions?.GetPageDescription((uint)e.PageNumber).PageSize
            ?? new Windows.Foundation.Size(816, 1056);
        var scale = DisplayScaleHelper.GetScaleForWindow(_window);
        var previewWidthPx = Math.Clamp((int)Math.Round(720.0 * scale), 720, 1440);
        var visual = BuildPrintablePageVisual(pageIndex, pageSize.Width, pageSize.Height, targetWidthPx: previewWidthPx);
        _printDocument?.SetPreviewPage(e.PageNumber, visual);
    }

    private void OnAddPages(object sender, AddPagesEventArgs e)
    {
        _printPages.Clear();
        for (var i = 0; i < _session.PageCount; i++)
        {
            var desc = e.PrintTaskOptions.GetPageDescription((uint)(i + 1));
            var printDpi = desc.DpiX > 0 ? Math.Clamp((double)desc.DpiX, 150.0, 300.0) : 220.0;
            var printWidthPx = Math.Clamp((int)Math.Round((desc.PageSize.Width / 96.0) * printDpi), 1500, 3200);
            var visual = BuildPrintablePageVisual(i, desc.PageSize.Width, desc.PageSize.Height, targetWidthPx: printWidthPx);
            _printPages.Add(visual);
            _printDocument?.AddPage(visual);
        }

        _printDocument?.AddPagesComplete();
    }

    private UIElement BuildPrintablePageVisual(int pageIndex, double pageW, double pageH, int targetWidthPx)
    {
        using var bmp = _session.RenderPage(pageIndex, targetWidthPx, ReadingTheme.Light, 0);
        var wb = new WriteableBitmap(bmp.PixelWidth, bmp.PixelHeight);
        using (var stream = wb.PixelBuffer.AsStream())
        {
            stream.Write(bmp.Pixels);
        }
        wb.Invalidate();

        return new Border
        {
            Width = pageW,
            Height = pageH,
            Background = new SolidColorBrush(Microsoft.UI.Colors.White),
            Child = new Image
            {
                Source = wb,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private void Cleanup()
    {
        if (_printManager is not null)
        {
            _printManager.PrintTaskRequested -= OnPrintTaskRequested;
            _printManager = null;
        }
        if (_printDocument is not null)
        {
            _printDocument.Paginate -= OnPaginate;
            _printDocument.GetPreviewPage -= OnGetPreviewPage;
            _printDocument.AddPages -= OnAddPages;
            _printDocument = null;
        }
        _printDocSource = null;
        _printPages.Clear();
    }

    public void Dispose() => Cleanup();
}
