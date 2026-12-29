using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Printing;
using Windows.Graphics.Printing;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;
using WinRT.Interop;

namespace WinPdf.App.Services;

/// <summary>
/// Native Windows 11 printing service backed by PDFium high-resolution page rendering,
/// supporting custom page ranges, grayscale (<c>FPDF_GRAYSCALE</c>), orientation, and Fit / Actual Size / Shrink-to-Fit scaling.
/// </summary>
public sealed class PdfPrintService : IDisposable
{
    private readonly Window _window;
    private readonly IPdfDocumentSession _session;
    private readonly int _currentPageNumber;
    private PrintManager? _printManager;
    private PrintDocument? _printDocument;
    private IPrintDocumentSource? _printDocSource;
    private PrintTaskOptions? _printTaskOptions;
    private readonly List<UIElement> _printPages = [];

    private List<int> _baseSelectedPages = [];
    private List<int> _effectivePages = [];
    private bool _grayscale;
    private PdfPrintScalingMode _scalingMode = PdfPrintScalingMode.FitToPage;
    private PrintOrientation _preferredOrientation = PrintOrientation.Default;

    public PdfPrintService(Window window, IPdfDocumentSession session, int currentPageNumber = 1)
    {
        _window = window;
        _session = session;
        _currentPageNumber = Math.Clamp(currentPageNumber, 1, Math.Max(1, session.PageCount));
        _baseSelectedPages = Enumerable.Range(0, session.PageCount).ToList();
        _effectivePages = [.. _baseSelectedPages];
    }

    public async Task ShowPrintDialogAsync(XamlRoot? xamlRoot = null)
    {
        if (!_session.Permissions.CanPrint)
            throw new InvalidOperationException("Printing is restricted by this PDF's security settings.");

        if (_session.PageCount <= 0)
            throw new InvalidOperationException("This document has no printable pages.");

        if (xamlRoot is not null)
        {
            var confirmed = await ShowPrePrintOptionsDialogAsync(xamlRoot);
            if (!confirmed)
                return;
        }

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

    private async Task<bool> ShowPrePrintOptionsDialogAsync(XamlRoot xamlRoot)
    {
        var pageRangeModeCombo = new ComboBox
        {
            Header = "Pages to print",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0
        };
        pageRangeModeCombo.Items.Add($"All pages (1–{_session.PageCount})");
        pageRangeModeCombo.Items.Add($"Current page ({_currentPageNumber})");
        pageRangeModeCombo.Items.Add("Custom page range");
        AutomationProperties.SetName(pageRangeModeCombo, "Pages to print");

        var customRangeBox = new TextBox
        {
            Header = $"Custom range (1–{_session.PageCount})",
            PlaceholderText = "e.g. 1, 3, 5-8, odd, even",
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetName(customRangeBox, "Custom page range");

        var validationText = new TextBlock
        {
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.IndianRed),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };

        var colorCombo = new ComboBox
        {
            Header = "Color mode",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0
        };
        colorCombo.Items.Add("Color");
        colorCombo.Items.Add("Grayscale (Black & White)");
        AutomationProperties.SetName(colorCombo, "Color mode");

        var orientationCombo = new ComboBox
        {
            Header = "Orientation",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0
        };
        orientationCombo.Items.Add("Auto (Default)");
        orientationCombo.Items.Add("Portrait");
        orientationCombo.Items.Add("Landscape");
        AutomationProperties.SetName(orientationCombo, "Print orientation");

        var scalingCombo = new ComboBox
        {
            Header = "Page scaling",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0
        };
        scalingCombo.Items.Add("Fit to printable area");
        scalingCombo.Items.Add("Actual size (100%)");
        scalingCombo.Items.Add("Shrink oversized pages to fit");
        AutomationProperties.SetName(scalingCombo, "Page scaling");

        pageRangeModeCombo.SelectionChanged += (_, _) =>
        {
            var isCustom = pageRangeModeCombo.SelectedIndex == 2;
            customRangeBox.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
            validationText.Visibility = Visibility.Collapsed;
            if (isCustom)
                customRangeBox.Focus(FocusState.Programmatic);
        };

        customRangeBox.TextChanged += (_, _) =>
        {
            validationText.Visibility = Visibility.Collapsed;
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(pageRangeModeCombo);
        panel.Children.Add(customRangeBox);
        panel.Children.Add(validationText);
        panel.Children.Add(colorCombo);
        panel.Children.Add(orientationCombo);
        panel.Children.Add(scalingCombo);

        var dlg = new ContentDialog
        {
            Title = $"Print \"{_session.Info.FileName}\"",
            Content = panel,
            PrimaryButtonText = "Continue to Print",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        List<int>? resolved = null;
        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (pageRangeModeCombo.SelectedIndex == 0)
            {
                resolved = Enumerable.Range(0, _session.PageCount).ToList();
            }
            else if (pageRangeModeCombo.SelectedIndex == 1)
            {
                resolved = [_currentPageNumber - 1];
            }
            else
            {
                if (!PdfPrintOptionsHelper.TryResolvePageRange(customRangeBox.Text, _session.PageCount, out var parsed, out var err))
                {
                    args.Cancel = true;
                    validationText.Text = err ?? "Invalid page range.";
                    validationText.Visibility = Visibility.Visible;
                    return;
                }
                resolved = parsed;
            }
        };

        if (await DialogAccessibilityHelper.ShowWithFocusManagementAsync(dlg, pageRangeModeCombo) != ContentDialogResult.Primary || resolved is null)
            return false;

        _baseSelectedPages = resolved;
        _effectivePages = [.. resolved];
        _grayscale = colorCombo.SelectedIndex == 1;
        _preferredOrientation = orientationCombo.SelectedIndex switch
        {
            1 => PrintOrientation.Portrait,
            2 => PrintOrientation.Landscape,
            _ => PrintOrientation.Default
        };
        _scalingMode = scalingCombo.SelectedIndex switch
        {
            1 => PdfPrintScalingMode.ActualSize,
            2 => PdfPrintScalingMode.ShrinkToFit,
            _ => PdfPrintScalingMode.FitToPage
        };

        return true;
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

        try
        {
            var displayed = task.Options.DisplayedOptions;
            displayed.Clear();
            displayed.Add(StandardPrintTaskOptions.Copies);
            displayed.Add(StandardPrintTaskOptions.Orientation);
            displayed.Add(StandardPrintTaskOptions.MediaSize);
            displayed.Add(StandardPrintTaskOptions.ColorMode);
            displayed.Add(StandardPrintTaskOptions.Duplex);
            displayed.Add(StandardPrintTaskOptions.Collation);
            displayed.Add(StandardPrintTaskOptions.CustomPageRanges);

            task.Options.ColorMode = _grayscale ? PrintColorMode.Grayscale : PrintColorMode.Color;
            if (_preferredOrientation != PrintOrientation.Default)
                task.Options.Orientation = _preferredOrientation;
        }
        catch
        {
            // Some virtual printers restrict specific PrintTaskOptions fields; continue cleanly with supported defaults.
        }

        task.Completed += (_, _) =>
        {
            _window.DispatcherQueue.TryEnqueue(Cleanup);
        };
    }

    private void OnPaginate(object sender, PaginateEventArgs e)
    {
        _printTaskOptions = e.PrintTaskOptions;
        _effectivePages = ResolveEffectivePages(e.PrintTaskOptions);
        _printDocument?.SetPreviewPageCount(Math.Max(1, _effectivePages.Count), PreviewPageCountType.Final);
    }

    private List<int> ResolveEffectivePages(PrintTaskOptions? options)
    {
        var basePages = _baseSelectedPages.Count > 0
            ? _baseSelectedPages
            : Enumerable.Range(0, _session.PageCount).ToList();

        if (options is null)
            return [.. basePages];

        try
        {
            var customRanges = options.CustomPageRanges;
            if (customRanges is not null && customRanges.Count > 0)
            {
                var filtered = new List<int>();
                var seen = new HashSet<int>();
                foreach (var range in customRanges)
                {
                    var first = Math.Clamp(range.FirstPageNumber, 1, basePages.Count);
                    var last = Math.Clamp(range.LastPageNumber, 1, basePages.Count);
                    var step = first <= last ? 1 : -1;
                    for (var p = first; step > 0 ? p <= last : p >= last; p += step)
                    {
                        var actualIdx = basePages[p - 1];
                        if (seen.Add(actualIdx))
                            filtered.Add(actualIdx);
                    }
                }
                if (filtered.Count > 0)
                    return filtered;
            }
        }
        catch
        {
        }

        return [.. basePages];
    }

    private bool IsGrayscaleEffective(PrintTaskOptions? options)
    {
        if (_grayscale) return true;
        if (options is null) return false;
        try
        {
            return options.ColorMode is PrintColorMode.Grayscale or PrintColorMode.Monochrome;
        }
        catch
        {
            return false;
        }
    }

    private void OnGetPreviewPage(object sender, GetPreviewPageEventArgs e)
    {
        var pages = _effectivePages.Count > 0 ? _effectivePages : _baseSelectedPages;
        if (pages.Count == 0) return;

        var slotIdx = Math.Clamp(e.PageNumber - 1, 0, pages.Count - 1);
        var pageIndex = Math.Clamp(pages[slotIdx], 0, Math.Max(0, _session.PageCount - 1));
        var desc = _printTaskOptions?.GetPageDescription((uint)e.PageNumber)
            ?? new PrintPageDescription
            {
                PageSize = new Windows.Foundation.Size(816, 1056),
                ImageableRect = new Windows.Foundation.Rect(24, 24, 768, 1008)
            };

        var scale = DisplayScaleHelper.GetScaleForWindow(_window);
        var previewWidthPx = Math.Clamp((int)Math.Round(720.0 * scale), 720, 1440);
        var useGrayscale = IsGrayscaleEffective(_printTaskOptions);
        var visual = BuildPrintablePageVisual(pageIndex, desc, targetWidthPx: previewWidthPx, grayscale: useGrayscale);
        _printDocument?.SetPreviewPage(e.PageNumber, visual);
    }

    private void OnAddPages(object sender, AddPagesEventArgs e)
    {
        _printPages.Clear();
        var pages = ResolveEffectivePages(e.PrintTaskOptions);
        var useGrayscale = IsGrayscaleEffective(e.PrintTaskOptions);

        var allowHighRes = _session.Permissions.CanHighQualityPrint;
        for (var i = 0; i < pages.Count; i++)
        {
            var pageIndex = Math.Clamp(pages[i], 0, Math.Max(0, _session.PageCount - 1));
            var desc = e.PrintTaskOptions.GetPageDescription((uint)(i + 1));
            var printDpi = allowHighRes
                ? (desc.DpiX > 0 ? Math.Clamp((double)desc.DpiX, 150.0, 300.0) : 220.0)
                : 150.0;
            var maxWidthPx = allowHighRes ? 3200 : 1275;
            var minWidthPx = allowHighRes ? 1500 : 800;
            var printWidthPx = Math.Clamp((int)Math.Round((desc.PageSize.Width / 96.0) * printDpi), minWidthPx, maxWidthPx);
            var visual = BuildPrintablePageVisual(pageIndex, desc, targetWidthPx: printWidthPx, grayscale: useGrayscale);
            _printPages.Add(visual);
            _printDocument?.AddPage(visual);
        }

        _printDocument?.AddPagesComplete();
    }

    private UIElement BuildPrintablePageVisual(int pageIndex, PrintPageDescription desc, int targetWidthPx, bool grayscale)
    {
        using var bmp = _session.RenderPage(pageIndex, targetWidthPx, ReadingTheme.Light, 0, grayscale: grayscale);
        var wb = new WriteableBitmap(bmp.PixelWidth, bmp.PixelHeight);
        using (var stream = wb.PixelBuffer.AsStream())
        {
            stream.Write(bmp.Pixels);
        }
        wb.Invalidate();

        var pageW = desc.PageSize.Width > 0 ? desc.PageSize.Width : 816.0;
        var pageH = desc.PageSize.Height > 0 ? desc.PageSize.Height : 1056.0;
        var imgRectW = desc.ImageableRect.Width > 0 ? desc.ImageableRect.Width : pageW;
        var imgRectH = desc.ImageableRect.Height > 0 ? desc.ImageableRect.Height : pageH;

        var pdfInfo = _session.Pages[pageIndex];
        var (targetW, targetH) = PdfPrintOptionsHelper.ComputeScaledPageDimensions(
            pdfInfo.WidthPoints,
            pdfInfo.HeightPoints,
            imgRectW,
            imgRectH,
            _scalingMode);

        var img = new Image
        {
            Source = wb,
            Width = targetW,
            Height = targetH,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var root = new Grid
        {
            Width = pageW,
            Height = pageH,
            Background = new SolidColorBrush(Microsoft.UI.Colors.White)
        };
        root.Children.Add(img);
        return root;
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
