using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinPdf.App.Services;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;
using WinRT.Interop;

namespace WinPdf.App.Views;

public sealed partial class DocumentTabView
{
    private IReadOnlyList<OcrLanguageOption> _ocrLanguages = [];
    private bool _convertBusy;

    private void InitializeConvertControls()
    {
        if (_ocrLanguages.Count > 0) return;
        _ocrLanguages = PdfOcrService.GetAvailableLanguages();
        OcrLanguageCombo.Items.Clear();
        foreach (var lang in _ocrLanguages)
            OcrLanguageCombo.Items.Add(lang.DisplayName);
        if (OcrLanguageCombo.Items.Count > 0)
            OcrLanguageCombo.SelectedIndex = 0;
    }

    private string? SelectedOcrLanguageTag =>
        OcrLanguageCombo.SelectedIndex >= 0 && OcrLanguageCombo.SelectedIndex < _ocrLanguages.Count
            ? _ocrLanguages[OcrLanguageCombo.SelectedIndex].LanguageTag
            : null;

    private bool UseOcrFallback => OcrFallbackToggle.IsOn;

    private void SetConvertBusy(bool busy, string? status = null)
    {
        _convertBusy = busy;
        ConvertProgressBanner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ConvertProgressRing.IsActive = busy;
        if (!string.IsNullOrWhiteSpace(status))
            ConvertProgressText.Text = status;
    }

    private IProgress<(int Current, int Total)> CreateConvertProgress(string actionLabel)
    {
        return new Progress<(int Current, int Total)>(p =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                ConvertProgressText.Text = $"{actionLabel} ({p.Current} / {p.Total})...";
            });
        });
    }

    private async Task ShowFileExportDoneDialogAsync(string title, string filePath)
    {
        if (XamlRoot is null) return;
        var dlg = new ContentDialog
        {
            Title = title,
            Content = $"Saved to:\n{filePath}",
            PrimaryButtonText = "Open file",
            SecondaryButtonText = "Open folder",
            CloseButtonText = "Done",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        var res = await dlg.ShowAsync();
        if (res == ContentDialogResult.Primary)
        {
            try { Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true }); } catch { }
        }
        else if (res == ContentDialogResult.Secondary)
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true }); } catch { }
        }
    }

    private async void ConvertToWord_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null || _convertBusy) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanCopyOrExtract, "Exporting content from this PDF is restricted by its security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var rangeBox = new TextBox
        {
            Header = $"Pages (blank = all 1–{_vm.PageCount})",
            PlaceholderText = "All pages, or e.g. 1, 3-5"
        };
        var ocrCheck = new CheckBox
        {
            Content = "Use Windows OCR for scanned pages",
            IsChecked = UseOcrFallback
        };
        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(rangeBox);
        panel.Children.Add(ocrCheck);
        var optDlg = new ContentDialog
        {
            Title = "Convert PDF to Word",
            Content = panel,
            PrimaryButtonText = "Save as...",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };
        if (await optDlg.ShowAsync() != ContentDialogResult.Primary) return;

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = Path.GetFileNameWithoutExtension(_vm.DisplayTitle)
        };
        picker.FileTypeChoices.Add("Word Document", [".docx"]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
        var dest = await picker.PickSaveFileAsync();
        if (dest is null) return;

        SetConvertBusy(true, "Converting to Word (.docx)...");
        try
        {
            var indices = PdfPageOrganizeService.ParsePageRange(rangeBox.Text, _vm.PageCount);
            var effectiveSrc = await _vm.PrepareCurrentPdfForExportAsync();
            await RemotePdfJobRunner.ExportDocxAsync(
                effectiveSrc,
                dest.Path,
                pageIndices: indices,
                useOcrFallback: ocrCheck.IsChecked == true,
                ocrLanguageTag: SelectedOcrLanguageTag,
                password: _vm.DocumentPassword,
                progress: CreateConvertProgress("Converting to Word"));
            SetConvertBusy(false);
            await ShowFileExportDoneDialogAsync("Word document saved", dest.Path);
        }
        catch (Exception ex)
        {
            SetConvertBusy(false);
            await ShowInfoDialogAsync("Convert to Word failed", ex.Message);
        }
    }

    private async void ConvertToExcel_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null || _convertBusy) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanCopyOrExtract, "Exporting content from this PDF is restricted by its security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var rangeBox = new TextBox
        {
            Header = $"Pages (blank = all 1–{_vm.PageCount})",
            PlaceholderText = "All pages, or e.g. 1, 3-5"
        };
        var ocrCheck = new CheckBox
        {
            Content = "Use Windows OCR for scanned pages",
            IsChecked = UseOcrFallback
        };
        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(rangeBox);
        panel.Children.Add(ocrCheck);
        var optDlg = new ContentDialog
        {
            Title = "Convert PDF to Excel",
            Content = panel,
            PrimaryButtonText = "Save as...",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };
        if (await optDlg.ShowAsync() != ContentDialogResult.Primary) return;

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = Path.GetFileNameWithoutExtension(_vm.DisplayTitle)
        };
        picker.FileTypeChoices.Add("Excel Workbook", [".xlsx"]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
        var dest = await picker.PickSaveFileAsync();
        if (dest is null) return;

        SetConvertBusy(true, "Converting to Excel (.xlsx)...");
        try
        {
            var indices = PdfPageOrganizeService.ParsePageRange(rangeBox.Text, _vm.PageCount);
            var effectiveSrc = await _vm.PrepareCurrentPdfForExportAsync();
            await RemotePdfJobRunner.ExportXlsxAsync(
                effectiveSrc,
                dest.Path,
                pageIndices: indices,
                useOcrFallback: ocrCheck.IsChecked == true,
                ocrLanguageTag: SelectedOcrLanguageTag,
                password: _vm.DocumentPassword,
                progress: CreateConvertProgress("Converting to Excel"));
            SetConvertBusy(false);
            await ShowFileExportDoneDialogAsync("Excel workbook saved", dest.Path);
        }
        catch (Exception ex)
        {
            SetConvertBusy(false);
            await ShowInfoDialogAsync("Convert to Excel failed", ex.Message);
        }
    }

    private async void ConvertToPowerPoint_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null || _convertBusy) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanCopyOrExtract, "Exporting content from this PDF is restricted by its security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var dpiCombo = new ComboBox { Header = "Slide resolution", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 1 };
        dpiCombo.Items.Add("100 DPI (Smaller)");
        dpiCombo.Items.Add("150 DPI (Standard)");
        dpiCombo.Items.Add("200 DPI (High quality)");
        var rangeBox = new TextBox
        {
            Header = $"Pages (blank = all 1–{_vm.PageCount})",
            PlaceholderText = "All pages, or e.g. 1, 3-5"
        };
        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(dpiCombo);
        panel.Children.Add(rangeBox);
        var optDlg = new ContentDialog
        {
            Title = "Convert PDF to PowerPoint",
            Content = panel,
            PrimaryButtonText = "Save as...",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };
        if (await optDlg.ShowAsync() != ContentDialogResult.Primary) return;

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = Path.GetFileNameWithoutExtension(_vm.DisplayTitle)
        };
        picker.FileTypeChoices.Add("PowerPoint Presentation", [".pptx"]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
        var dest = await picker.PickSaveFileAsync();
        if (dest is null) return;

        var dpi = dpiCombo.SelectedIndex switch { 0 => 100, 2 => 200, _ => 150 };
        SetConvertBusy(true, "Converting to PowerPoint (.pptx)...");
        try
        {
            var indices = PdfPageOrganizeService.ParsePageRange(rangeBox.Text, _vm.PageCount);
            var effectiveSrc = await _vm.PrepareCurrentPdfForExportAsync();
            await RemotePdfJobRunner.ExportPptxAsync(
                effectiveSrc,
                dest.Path,
                pageIndices: indices,
                dpi: dpi,
                password: _vm.DocumentPassword,
                progress: CreateConvertProgress("Rendering slides"));
            SetConvertBusy(false);
            await ShowFileExportDoneDialogAsync("PowerPoint presentation saved", dest.Path);
        }
        catch (Exception ex)
        {
            SetConvertBusy(false);
            await ShowInfoDialogAsync("Convert to PowerPoint failed", ex.Message);
        }
    }

    private async void ConvertToPng_Click(object sender, RoutedEventArgs e) =>
        await ConvertToImagesWithPresetAsync(PdfImageExportFormat.Png);

    private async void ConvertToJpeg_Click(object sender, RoutedEventArgs e) =>
        await ConvertToImagesWithPresetAsync(PdfImageExportFormat.Jpeg);

    private async void ConvertToImages_Click(object sender, RoutedEventArgs e) =>
        await ConvertToImagesWithPresetAsync(PdfImageExportFormat.Png);

    private async Task ConvertToImagesWithPresetAsync(PdfImageExportFormat defaultFormat)
    {
        if (_vm is null || XamlRoot is null || _convertBusy) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanCopyOrExtract, "Exporting pages as images is restricted by this PDF's security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var fmtCombo = new ComboBox { Header = "Image format", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = (int)defaultFormat };
        fmtCombo.Items.Add("PNG (Lossless)");
        fmtCombo.Items.Add("JPEG (Smaller size)");
        fmtCombo.Items.Add("BMP");
        fmtCombo.Items.Add("TIFF");

        var dpiCombo = new ComboBox { Header = "Resolution (DPI)", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 1 };
        dpiCombo.Items.Add("100 DPI (Web)");
        dpiCombo.Items.Add("150 DPI (Standard)");
        dpiCombo.Items.Add("200 DPI (High)");
        dpiCombo.Items.Add("300 DPI (Print quality)");

        var layoutCombo = new ComboBox { Header = "Layout", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        layoutCombo.Items.Add("One image per page");
        layoutCombo.Items.Add("All pages in one image");

        var colorCombo = new ComboBox { Header = "Color", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        colorCombo.Items.Add("Color");
        colorCombo.Items.Add("Grayscale");

        var includeAnnotsCheck = new CheckBox
        {
            Content = "Include annotations & comments",
            IsChecked = true
        };

        var rangeBox = new TextBox
        {
            Header = $"Pages (blank = all 1–{_vm.PageCount})",
            PlaceholderText = "All pages, or e.g. 1, 3-5"
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(fmtCombo);
        panel.Children.Add(dpiCombo);
        panel.Children.Add(layoutCombo);
        panel.Children.Add(colorCombo);
        panel.Children.Add(includeAnnotsCheck);
        panel.Children.Add(rangeBox);

        var dlg = new ContentDialog
        {
            Title = "Export PDF to images",
            Content = panel,
            PrimaryButtonText = "Choose folder...",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var folderPicker = new FolderPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        folderPicker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(folderPicker, WindowNative.GetWindowHandle(window));
        var folder = await folderPicker.PickSingleFolderAsync();
        if (folder is null) return;

        var format = (PdfImageExportFormat)Math.Clamp(fmtCombo.SelectedIndex, 0, 3);
        var dpi = dpiCombo.SelectedIndex switch { 0 => 100, 2 => 200, 3 => 300, _ => 150 };
        var combineIntoSingle = layoutCombo.SelectedIndex == 1;
        var grayscale = colorCombo.SelectedIndex == 1;
        var includeAnnots = includeAnnotsCheck.IsChecked == true;

        SetConvertBusy(true, "Exporting images...");
        try
        {
            var indices = PdfPageOrganizeService.ParsePageRange(rangeBox.Text, _vm.PageCount);
            var effectiveSrc = await _vm.PrepareCurrentPdfForExportAsync();
            var files = await PdfExportService.ConvertPdfToImagesAsync(
                effectiveSrc,
                folder.Path,
                Path.GetFileNameWithoutExtension(_vm.DisplayTitle),
                format,
                dpi,
                indices,
                _vm.DocumentPassword,
                CreateConvertProgress("Exporting images"),
                grayscale: grayscale,
                includeAnnotations: includeAnnots,
                combineIntoSingleImage: combineIntoSingle);
            SetConvertBusy(false);

            var done = new ContentDialog
            {
                Title = "Images exported",
                Content = $"Exported {files.Count} image {(files.Count == 1 ? "file" : "files")} to:\n{folder.Path}",
                PrimaryButtonText = "Open folder",
                CloseButtonText = "Done",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };
            if (await done.ShowAsync() == ContentDialogResult.Primary)
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder.Path}\"") { UseShellExecute = true }); } catch { }
            }
        }
        catch (Exception ex)
        {
            SetConvertBusy(false);
            await ShowInfoDialogAsync("Export images failed", ex.Message);
        }
    }

    private async void ConvertToRtf_Click(object sender, RoutedEventArgs e)
    {
        await ExportTextFormatDirectAsync(PdfTextExportFormat.Rtf, "Rich Text Format", ".rtf", "Converting to RTF (.rtf)...", "RTF document saved");
    }

    private async void ConvertToXml_Click(object sender, RoutedEventArgs e)
    {
        await ExportTextFormatDirectAsync(PdfTextExportFormat.Xml, "XML Document", ".xml", "Converting to XML (.xml)...", "XML document saved");
    }

    private async void ConvertToHtml_Click(object sender, RoutedEventArgs e)
    {
        await ExportTextFormatDirectAsync(PdfTextExportFormat.Html, "Web Page (HTML)", ".html", "Converting to Web Page (.html)...", "Web page saved");
    }

    private async Task ExportTextFormatDirectAsync(
        PdfTextExportFormat format,
        string fileTypeLabel,
        string extension,
        string busyText,
        string doneTitle)
    {
        if (_vm is null || XamlRoot is null || _convertBusy) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanCopyOrExtract, "Exporting text from this PDF is restricted by its security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var rangeBox = new TextBox
        {
            Header = $"Pages (blank = all 1–{_vm.PageCount})",
            PlaceholderText = "All pages, or e.g. 1, 3-5"
        };
        var ocrCheck = new CheckBox
        {
            Content = "Use Windows OCR for scanned pages",
            IsChecked = UseOcrFallback
        };
        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(rangeBox);
        panel.Children.Add(ocrCheck);
        var optDlg = new ContentDialog
        {
            Title = $"Export PDF to {extension.TrimStart('.').ToUpperInvariant()}",
            Content = panel,
            PrimaryButtonText = "Save as...",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };
        if (await optDlg.ShowAsync() != ContentDialogResult.Primary) return;

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = Path.GetFileNameWithoutExtension(_vm.DisplayTitle)
        };
        picker.FileTypeChoices.Add(fileTypeLabel, [extension]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
        var dest = await picker.PickSaveFileAsync();
        if (dest is null) return;

        SetConvertBusy(true, busyText);
        try
        {
            var indices = PdfPageOrganizeService.ParsePageRange(rangeBox.Text, _vm.PageCount);
            var effectiveSrc = await _vm.PrepareCurrentPdfForExportAsync();
            await RemotePdfJobRunner.ExportTextFileAsync(
                effectiveSrc,
                dest.Path,
                format,
                pageIndices: indices,
                useOcrFallback: ocrCheck.IsChecked == true,
                ocrLanguageTag: SelectedOcrLanguageTag,
                password: _vm.DocumentPassword,
                progress: CreateConvertProgress($"Exporting {extension}"));
            SetConvertBusy(false);
            await ShowFileExportDoneDialogAsync(doneTitle, dest.Path);
        }
        catch (Exception ex)
        {
            SetConvertBusy(false);
            await ShowInfoDialogAsync($"Export to {extension} failed", ex.Message);
        }
    }

    private async void ConvertToText_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null || _convertBusy) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanCopyOrExtract, "Exporting text from this PDF is restricted by its security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var fmtCombo = new ComboBox { Header = "Output format", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        fmtCombo.Items.Add("Plain Text (.txt)");
        fmtCombo.Items.Add("Markdown (.md)");
        fmtCombo.Items.Add("Web Page / HTML (.html)");
        fmtCombo.Items.Add("XML Document (.xml)");
        fmtCombo.Items.Add("Rich Text Format (.rtf)");

        var rangeBox = new TextBox
        {
            Header = $"Pages (blank = all 1–{_vm.PageCount})",
            PlaceholderText = "All pages, or e.g. 1-3"
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 330 };
        panel.Children.Add(fmtCombo);
        panel.Children.Add(rangeBox);

        var dlg = new ContentDialog
        {
            Title = "Export PDF to text / markup",
            Content = panel,
            PrimaryButtonText = "Save as...",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var format = (PdfTextExportFormat)Math.Clamp(fmtCombo.SelectedIndex, 0, 4);
        var (choiceLabel, ext) = format switch
        {
            PdfTextExportFormat.Markdown => ("Markdown Document", ".md"),
            PdfTextExportFormat.Html => ("Web Page (HTML)", ".html"),
            PdfTextExportFormat.Xml => ("XML Document", ".xml"),
            PdfTextExportFormat.Rtf => ("Rich Text Format", ".rtf"),
            _ => ("Plain Text", ".txt")
        };

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = Path.GetFileNameWithoutExtension(_vm.DisplayTitle)
        };
        picker.FileTypeChoices.Add(choiceLabel, [ext]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
        var dest = await picker.PickSaveFileAsync();
        if (dest is null) return;

        SetConvertBusy(true, $"Exporting {ext}...");
        try
        {
            var indices = PdfPageOrganizeService.ParsePageRange(rangeBox.Text, _vm.PageCount);
            var effectiveSrc = await _vm.PrepareCurrentPdfForExportAsync();
            await RemotePdfJobRunner.ExportTextFileAsync(
                effectiveSrc,
                dest.Path,
                format,
                indices,
                useOcrFallback: UseOcrFallback,
                ocrLanguageTag: SelectedOcrLanguageTag,
                password: _vm.DocumentPassword,
                progress: CreateConvertProgress("Extracting text"));
            SetConvertBusy(false);
            await ShowFileExportDoneDialogAsync("File exported", dest.Path);
        }
        catch (Exception ex)
        {
            SetConvertBusy(false);
            await ShowInfoDialogAsync("Export failed", ex.Message);
        }
    }

    private async void ConvertOcrExtract_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null || _convertBusy) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanCopyOrExtract, "Extracting text from this PDF is restricted by its security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var scopeCombo = new ComboBox { Header = "OCR scope", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        scopeCombo.Items.Add($"Current page (Page {_vm.CurrentPageNumber})");
        scopeCombo.Items.Add($"All pages (1–{_vm.PageCount})");
        scopeCombo.Items.Add("Custom page range");

        var rangeBox = new TextBox
        {
            Header = $"Page range (1–{_vm.PageCount})",
            PlaceholderText = "e.g. 1-3, 5",
            Visibility = Visibility.Collapsed
        };
        scopeCombo.SelectionChanged += (_, _) =>
        {
            rangeBox.Visibility = scopeCombo.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(new TextBlock
        {
            Text = "Runs 100% offline using Windows OCR on your device.",
            FontSize = 12,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(scopeCombo);
        panel.Children.Add(rangeBox);

        var dlg = new ContentDialog
        {
            Title = "Recognize text (Windows OCR)",
            Content = panel,
            PrimaryButtonText = "Run OCR",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        IReadOnlyList<int> targets;
        try
        {
            targets = scopeCombo.SelectedIndex switch
            {
                0 => new[] { Math.Clamp(_vm.CurrentPageNumber - 1, 0, Math.Max(0, _vm.PageCount - 1)) },
                2 => PdfPageOrganizeService.ParsePageRange(rangeBox.Text, _vm.PageCount),
                _ => Enumerable.Range(0, _vm.PageCount).ToList()
            };
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Invalid page range", ex.Message);
            return;
        }

        SetConvertBusy(true, "Running Windows OCR...");
        try
        {
            var effectiveSrc = await _vm.PrepareCurrentPdfForExportAsync();
            var result = await PdfOcrService.RecognizeDocumentAsync(
                effectiveSrc,
                targets,
                SelectedOcrLanguageTag,
                dpi: 220,
                password: _vm.DocumentPassword,
                progress: CreateConvertProgress("Recognizing text"));
            SetConvertBusy(false);

            var resultBox = new TextBox
            {
                Text = string.IsNullOrWhiteSpace(result.CombinedText) ? "(No text recognized)" : result.CombinedText,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 280,
                MinWidth = 440,
                IsReadOnly = false
            };

            var resPanel = new StackPanel { Spacing = 8 };
            resPanel.Children.Add(new TextBlock
            {
                Text = $"Recognized {result.TotalWords} {(result.TotalWords == 1 ? "word" : "words")} across {result.Pages.Count} {(result.Pages.Count == 1 ? "page" : "pages")}.",
                FontSize = 12,
                Opacity = 0.75
            });
            resPanel.Children.Add(resultBox);

            var outDlg = new ContentDialog
            {
                Title = "OCR Result",
                Content = resPanel,
                PrimaryButtonText = "Copy all",
                SecondaryButtonText = "Save as .txt...",
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };

            var outRes = await outDlg.ShowAsync();
            if (outRes == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(resultBox.Text))
            {
                var dp = new DataPackage();
                dp.SetText(resultBox.Text);
                Clipboard.SetContent(dp);
            }
            else if (outRes == ContentDialogResult.Secondary)
            {
                var savePicker = new FileSavePicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = $"{Path.GetFileNameWithoutExtension(_vm.DisplayTitle)}_ocr"
                };
                savePicker.FileTypeChoices.Add("Plain Text", [".txt"]);
                InitializeWithWindow.Initialize(savePicker, WindowNative.GetWindowHandle(window));
                var dest = await savePicker.PickSaveFileAsync();
                if (dest is not null)
                    await File.WriteAllTextAsync(dest.Path, resultBox.Text);
            }
        }
        catch (Exception ex)
        {
            SetConvertBusy(false);
            await ShowInfoDialogAsync("Windows OCR failed", ex.Message);
        }
    }

    private async void ConvertMakeSearchable_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null || _convertBusy) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanModify, "Modifying this PDF with an OCR layer is restricted by its security settings."))
            return;

        var scopeCombo = new ComboBox { Header = "Pages to make searchable", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        scopeCombo.Items.Add($"All pages (1–{_vm.PageCount})");
        scopeCombo.Items.Add($"Current page (Page {_vm.CurrentPageNumber})");
        scopeCombo.Items.Add("Custom page range");

        var rangeBox = new TextBox
        {
            Header = $"Page range (1–{_vm.PageCount})",
            PlaceholderText = "e.g. 1-3, 5",
            Visibility = Visibility.Collapsed
        };
        scopeCombo.SelectionChanged += (_, _) =>
        {
            rangeBox.Visibility = scopeCombo.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        };

        var skipExistingCheck = new CheckBox
        {
            Content = "Skip pages that already have selectable text",
            IsChecked = true
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 350 };
        panel.Children.Add(new TextBlock
        {
            Text = "Embeds an invisible selectable & searchable Windows OCR text layer directly into this PDF (undoable with Ctrl+Z).",
            FontSize = 12,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(scopeCombo);
        panel.Children.Add(rangeBox);
        panel.Children.Add(skipExistingCheck);

        var dlg = new ContentDialog
        {
            Title = "Make PDF searchable (OCR)",
            Content = panel,
            PrimaryButtonText = "Apply OCR layer",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        IReadOnlyList<int> targets;
        try
        {
            targets = scopeCombo.SelectedIndex switch
            {
                1 => new[] { Math.Clamp(_vm.CurrentPageNumber - 1, 0, Math.Max(0, _vm.PageCount - 1)) },
                2 => PdfPageOrganizeService.ParsePageRange(rangeBox.Text, _vm.PageCount),
                _ => Enumerable.Range(0, _vm.PageCount).ToList()
            };
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Invalid page range", ex.Message);
            return;
        }

        SetConvertBusy(true, "Embedding searchable OCR text...");
        try
        {
            SearchablePdfOcrResult? ocrRes = null;
            var langTag = SelectedOcrLanguageTag;
            var skipExisting = skipExistingCheck.IsChecked == true;
            var progress = CreateConvertProgress("OCR layer");

            await _vm.ApplyDocumentTransformAsync(async (src, dst) =>
            {
                ocrRes = await RemotePdfJobRunner.MakeSearchablePdfAsync(
                    src,
                    dst,
                    targets,
                    langTag,
                    dpi: 220,
                    skipPagesWithExistingText: skipExisting,
                    password: _vm.DocumentPassword,
                    progress: progress);
            });

            SetConvertBusy(false);
            SyncAnnotationToolUi();

            if (ocrRes is not null)
            {
                var msg = ocrRes.TotalWordsEmbedded > 0
                    ? $"Embedded {ocrRes.TotalWordsEmbedded} searchable words across {ocrRes.PagesProcessed} {(ocrRes.PagesProcessed == 1 ? "page" : "pages")}. You can now use Ctrl+F to search this PDF and Save to keep the OCR layer."
                    : (skipExisting
                        ? "All selected pages already contain selectable text (or no new text was recognized)."
                        : "No text was recognized on the selected pages.");
                await ShowInfoDialogAsync("Searchable PDF ready", msg);
            }
        }
        catch (Exception ex)
        {
            SetConvertBusy(false);
            await ShowInfoDialogAsync("Make Searchable PDF failed", ex.Message);
        }
    }

    private async void ConvertFilesToPdf_Click(object sender, RoutedEventArgs e)
    {
        if (_convertBusy || XamlRoot is null) return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary
        };
        foreach (var ext in PdfImportService.SupportedImportExtensions)
            picker.FileTypeFilter.Add(ext);

        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0) return;

        var imagePaths = files.Where(f => PdfImportService.IsImageExtension(Path.GetExtension(f.Path))).Select(f => f.Path).ToList();
        var docPaths = files.Where(f => !PdfImportService.IsImageExtension(Path.GetExtension(f.Path))).Select(f => f.Path).ToList();

        var sizeCombo = new ComboBox { Header = "Page size", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = imagePaths.Count > 0 ? 0 : 1 };
        sizeCombo.Items.Add("Match source (images)");
        sizeCombo.Items.Add("Letter (8.5 × 11 in)");
        sizeCombo.Items.Add("A4 (210 × 297 mm)");
        sizeCombo.Items.Add("Legal (8.5 × 14 in)");

        var marginCombo = new ComboBox { Header = "Image margin", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0, Visibility = imagePaths.Count > 0 ? Visibility.Visible : Visibility.Collapsed };
        marginCombo.Items.Add("No margin");
        marginCombo.Items.Add("Small margin");
        marginCombo.Items.Add("Normal margin");

        var combineImagesCheck = new CheckBox
        {
            Content = "Combine images into one PDF",
            IsChecked = true,
            Visibility = imagePaths.Count > 1 ? Visibility.Visible : Visibility.Collapsed
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(sizeCombo);
        panel.Children.Add(marginCombo);
        panel.Children.Add(combineImagesCheck);

        var optDlg = new ContentDialog
        {
            Title = "Convert files to PDF",
            Content = panel,
            PrimaryButtonText = "Convert",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };
        if (await optDlg.ShowAsync() != ContentDialogResult.Primary) return;

        PdfPaperSizePreset? imgPaperSize = sizeCombo.SelectedIndex switch
        {
            1 => PdfPaperSizePreset.Letter,
            2 => PdfPaperSizePreset.A4,
            3 => PdfPaperSizePreset.Legal,
            _ => null
        };
        var docPaperSize = imgPaperSize ?? PdfPaperSizePreset.Letter;
        var marginPt = marginCombo.SelectedIndex switch { 1 => 18.0, 2 => 36.0, _ => 0.0 };

        SetConvertBusy(true, "Converting to PDF...");
        try
        {
            if (imagePaths.Count > 0)
            {
                if (combineImagesCheck.IsChecked == true || imagePaths.Count == 1)
                {
                    var outDraft = Path.Combine(PdfCreatorService.DraftCacheDirectory, $"imgpdf_{Guid.NewGuid():N}.pdf");
                    await PdfImportService.ConvertImagesToPdfAsync(imagePaths, outDraft, imgPaperSize, marginPoints: marginPt);
                    var title = imagePaths.Count == 1
                        ? $"{Path.GetFileNameWithoutExtension(imagePaths[0])}.pdf"
                        : $"{Path.GetFileNameWithoutExtension(imagePaths[0])}_images.pdf";
                    OpenDraftRequested?.Invoke(outDraft, title);
                }
                else
                {
                    foreach (var imgPath in imagePaths)
                    {
                        var outDraft = Path.Combine(PdfCreatorService.DraftCacheDirectory, $"imgpdf_{Guid.NewGuid():N}.pdf");
                        await PdfImportService.ConvertImagesToPdfAsync(new[] { imgPath }, outDraft, imgPaperSize, marginPoints: marginPt);
                        OpenDraftRequested?.Invoke(outDraft, $"{Path.GetFileNameWithoutExtension(imgPath)}.pdf");
                    }
                }
            }

            foreach (var docPath in docPaths)
            {
                var outDraft = Path.Combine(PdfCreatorService.DraftCacheDirectory, $"imp_{Guid.NewGuid():N}.pdf");
                await PdfImportService.ConvertFileToPdfAsync(docPath, outDraft, docPaperSize);
                OpenDraftRequested?.Invoke(outDraft, $"{Path.GetFileNameWithoutExtension(docPath)}.pdf");
            }

            SetConvertBusy(false);
        }
        catch (Exception ex)
        {
            SetConvertBusy(false);
            await ShowInfoDialogAsync("Convert to PDF failed", ex.Message);
        }
    }
}
