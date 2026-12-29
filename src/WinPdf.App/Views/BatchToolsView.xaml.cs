using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;
using WinRT.Interop;

namespace WinPdf.App.Views;

public sealed partial class BatchToolsView : UserControl
{
    private readonly Dictionary<BatchToolKind, ObservableCollection<BatchQueueItem>> _queues = [];
    private IReadOnlyList<OcrLanguageOption> _ocrLanguages = [];
    private BatchToolKind _activeTool = BatchToolKind.WordToPdf;
    private bool _isRunning;
    private bool _suppressNavChange;
    private bool _syncingProtectPreset;
    private CancellationTokenSource? _batchCts;

    public BatchToolsView()
    {
        InitializeComponent();
        InitializeOcrLanguages();
        InitializeOutputSettings();
        SelectTool(BatchToolKind.WordToPdf);
        RightTapped += BatchToolsView_RightTapped;
    }

    private void BatchToolsView_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        if (e.Handled) return;
        var mf = ContextMenuBuilder.BuildBatchBackgroundMenu(
            addFiles: () => AddFilesBtn_Click(this, new RoutedEventArgs()),
            clearQueue: () => ClearQueueBtn_Click(this, new RoutedEventArgs()),
            backToHome: () => BackToHomeRequested?.Invoke());
        mf.ShowAt(this, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(this) });
        e.Handled = true;
    }

    public event Action? BackToHomeRequested;
    public event Action<string>? OpenPdfRequested;
    public event Action? FillFormRequested;

    public void ClearHostHandlers()
    {
        BackToHomeRequested = null;
        OpenPdfRequested = null;
        FillFormRequested = null;
    }

    public bool IsRunning => _isRunning;

    public void SelectTool(BatchToolKind tool)
    {
        if (_isRunning) return;

        _activeTool = tool;
        var navItem = FindNavItemForTool(tool);
        if (navItem is not null && !ReferenceEquals(ToolsNavView.SelectedItem, navItem))
        {
            _suppressNavChange = true;
            ToolsNavView.SelectedItem = navItem;
            _suppressNavChange = false;
        }

        ApplyToolUi(tool);
    }

    public async Task AddFilesFromPathsAsync(IEnumerable<string> paths)
    {
        if (_isRunning) return;

        var descriptor = BatchToolCatalog.Get(_activeTool);
        var queue = GetOrCreateQueue(_activeTool);
        var existingPaths = new HashSet<string>(queue.Select(i => i.FilePath), StringComparer.OrdinalIgnoreCase);

        var added = new List<BatchQueueItem>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            if (!BatchToolCatalog.AcceptsFile(_activeTool, path)) continue;
            if (!existingPaths.Add(path)) continue;

            var item = new BatchQueueItem(path, descriptor);
            if (_activeTool == BatchToolKind.SplitPdf)
                item.SplitExpression = GetDefaultSplitExpression();

            queue.Add(item);
            added.Add(item);
        }

        if (added.Count == 0) return;

        RefreshQueueUiState();

        // Populate PDF page counts asynchronously off the UI thread
        if (descriptor.AcceptsPdfInput && descriptor.ShowPageCountColumn)
        {
            foreach (var item in added)
            {
                _ = LoadPdfPageCountAsync(item);
            }
        }
    }

    private async Task LoadPdfPageCountAsync(BatchQueueItem item)
    {
        try
        {
            var pageCount = await Task.Run(() =>
            {
                using var session = PdfiumDocumentSession.Open(item.FilePath);
                return session.PageCount;
            });
            DispatcherQueue.TryEnqueue(() => item.PageCount = pageCount);
        }
        catch (PdfPasswordRequiredException)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (item.Descriptor.Kind == BatchToolKind.ProtectPdf)
                {
                    item.Status = BatchItemStatus.Ready;
                    item.StatusText = "Password needed";
                    item.ErrorTooltip = "This PDF is already protected. You will be prompted for its current owner password when running.";
                }
                else
                {
                    item.Status = BatchItemStatus.Failed;
                    item.StatusText = "Password protected";
                    item.ErrorTooltip = "This PDF is password-protected and cannot be batch processed.";
                }
            });
        }
        catch
        {
        }
    }

    private void InitializeOcrLanguages()
    {
        _ocrLanguages = PdfOcrService.GetAvailableLanguages();
        OcrLanguageCombo.Items.Clear();
        foreach (var lang in _ocrLanguages)
            OcrLanguageCombo.Items.Add(lang.DisplayName);
        if (OcrLanguageCombo.Items.Count > 0)
            OcrLanguageCombo.SelectedIndex = 0;
    }

    private void InitializeOutputSettings()
    {
        var settings = AppSettingsStore.Current;
        var defaultDir = !string.IsNullOrWhiteSpace(settings.LastBatchOutputDirectory)
            ? settings.LastBatchOutputDirectory
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "WinPDF Output");
        OutputFolderBox.Text = defaultDir;
        OpenExplorerCheckBox.IsChecked = settings.OpenFolderAfterBatch;
    }

    private ObservableCollection<BatchQueueItem> GetOrCreateQueue(BatchToolKind tool)
    {
        if (!_queues.TryGetValue(tool, out var list))
        {
            list = [];
            _queues[tool] = list;
        }
        return list;
    }

    private NavigationViewItem? FindNavItemForTool(BatchToolKind tool)
    {
        var tag = tool.ToString();
        return ToolsNavView.MenuItems
            .OfType<NavigationViewItem>()
            .FirstOrDefault(i => string.Equals(i.Tag as string, tag, StringComparison.Ordinal));
    }

    private void ApplyToolUi(BatchToolKind tool)
    {
        var desc = BatchToolCatalog.Get(tool);
        var queue = GetOrCreateQueue(tool);

        ToolTitleText.Text = desc.Title;
        ToolSubtitleText.Text = desc.Subtitle;
        SupportedExtBadge.Text = desc.ExtensionsDisplay;
        EmptyQueueTitle.Text = $"Add or drop {desc.ExtensionsDisplay} files here";
        EmptyQueueHint.Text = $"Drag and drop {desc.ExtensionsDisplay} files anywhere in this window, or click Select files below.";
        RunBatchBtnText.Text = desc.PrimaryButtonLabel;

        PagesColHeader.Visibility = desc.ShowPageCountColumn ? Visibility.Visible : Visibility.Collapsed;
        RangeColHeader.Visibility = desc.ShowRangeColumn ? Visibility.Visible : Visibility.Collapsed;
        SplitColHeader.Visibility = desc.ShowSplitColumn ? Visibility.Visible : Visibility.Collapsed;
        SizeColsHeader.Visibility = desc.ShowSizeColumns ? Visibility.Visible : Visibility.Collapsed;
        ActionsColHeader.Width = desc.SupportsReorder ? 156 : 108;

        // Toggle contextual tool options panels
        MergeOptionsPanel.Visibility = tool == BatchToolKind.MergePdf ? Visibility.Visible : Visibility.Collapsed;
        SplitOptionsPanel.Visibility = tool == BatchToolKind.SplitPdf ? Visibility.Visible : Visibility.Collapsed;
        CompressOptionsPanel.Visibility = tool == BatchToolKind.CompressPdf ? Visibility.Visible : Visibility.Collapsed;
        ProtectOptionsPanel.Visibility = tool == BatchToolKind.ProtectPdf ? Visibility.Visible : Visibility.Collapsed;
        PaperSizeOptionsPanel.Visibility = tool is BatchToolKind.WordToPdf or BatchToolKind.ExcelToPdf or BatchToolKind.RtfToPdf or BatchToolKind.TextToPdf
            ? Visibility.Visible
            : Visibility.Collapsed;
        ImageToPdfOptionsPanel.Visibility = tool == BatchToolKind.ImageToPdf ? Visibility.Visible : Visibility.Collapsed;
        PdfExportTextOptionsPanel.Visibility = tool is BatchToolKind.PdfToWord or BatchToolKind.PdfToExcel or BatchToolKind.PdfToText
            or BatchToolKind.PdfToHtml or BatchToolKind.PdfToXml or BatchToolKind.PdfToRtf
            ? Visibility.Visible
            : Visibility.Collapsed;
        TextFormatPanel.Visibility = tool is BatchToolKind.PdfToText or BatchToolKind.PdfToHtml or BatchToolKind.PdfToXml or BatchToolKind.PdfToRtf
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (tool == BatchToolKind.PdfToHtml) PdfToTextFormatCombo.SelectedIndex = 3;
        else if (tool == BatchToolKind.PdfToXml) PdfToTextFormatCombo.SelectedIndex = 4;
        else if (tool == BatchToolKind.PdfToRtf) PdfToTextFormatCombo.SelectedIndex = 2;
        else if (tool == BatchToolKind.PdfToText) PdfToTextFormatCombo.SelectedIndex = 0;

        PdfToPptOptionsPanel.Visibility = tool == BatchToolKind.PdfToPpt ? Visibility.Visible : Visibility.Collapsed;
        PdfToImageOptionsPanel.Visibility = tool is BatchToolKind.PdfToImage or BatchToolKind.PdfToPng or BatchToolKind.PdfToJpeg
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (tool == BatchToolKind.PdfToPng) PdfImgFormatCombo.SelectedIndex = 0;
        else if (tool == BatchToolKind.PdfToJpeg) PdfImgFormatCombo.SelectedIndex = 1;

        // PptToPdf has no extra tool-specific options row
        OptionsDivider.Visibility = tool == BatchToolKind.PptToPdf ? Visibility.Collapsed : Visibility.Visible;

        QueueListView.ItemsSource = queue;
        BatchProgressRow.Visibility = Visibility.Collapsed;
        OpenOutputFolderShortcutBtn.Visibility = Visibility.Collapsed;
        RefreshQueueUiState();
    }

    private void RefreshQueueUiState()
    {
        var queue = GetOrCreateQueue(_activeTool);
        var hasItems = queue.Count > 0;
        var selectedCount = queue.Count(i => i.IsSelected);

        EmptyQueuePanel.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        PopulatedQueueGrid.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;

        ClearQueueBtn.IsEnabled = hasItems && !_isRunning;
        AddFilesBtn.IsEnabled = !_isRunning;
        BrowseFolderBtn.IsEnabled = !_isRunning;
        OutputFolderBox.IsEnabled = !_isRunning;
        SelectAllCheckBox.IsEnabled = !_isRunning;

        if (!hasItems)
            SelectAllCheckBox.IsChecked = false;
        else if (selectedCount == queue.Count)
            SelectAllCheckBox.IsChecked = true;
        else if (selectedCount == 0)
            SelectAllCheckBox.IsChecked = false;
        else
            SelectAllCheckBox.IsChecked = null;

        var minRequired = _activeTool == BatchToolKind.MergePdf ? 2 : 1;
        RunBatchBtn.IsEnabled = !_isRunning && selectedCount >= minRequired;
        FileNameHeaderText.Text = hasItems ? $"File name ({selectedCount}/{queue.Count} selected)" : "File name";
    }

    private void ToolsNavView_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args)
    {
        BackToHomeRequested?.Invoke();
    }

    private void ToolsNavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressNavChange) return;
        if (_isRunning)
        {
            // Keep current tool active while running
            SelectTool(_activeTool);
            return;
        }

        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            if (string.Equals(tag, "FillForm", StringComparison.Ordinal))
            {
                FillFormRequested?.Invoke();
                SelectTool(_activeTool);
                return;
            }

            if (Enum.TryParse<BatchToolKind>(tag, out var tool))
            {
                _activeTool = tool;
                ApplyToolUi(tool);
            }
        }
    }

    private async void AddFilesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var desc = BatchToolCatalog.Get(_activeTool);
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = _activeTool == BatchToolKind.ImageToPdf
                ? PickerLocationId.PicturesLibrary
                : PickerLocationId.DocumentsLibrary
        };
        foreach (var ext in desc.AcceptedExtensions)
            picker.FileTypeFilter.Add(ext);

        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0) return;

        await AddFilesFromPathsAsync(files.Select(f => f.Path));
    }

    private void ClearQueueBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        GetOrCreateQueue(_activeTool).Clear();
        BatchProgressRow.Visibility = Visibility.Collapsed;
        RefreshQueueUiState();
    }

    private void SelectAllCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        var queue = GetOrCreateQueue(_activeTool);
        var target = SelectAllCheckBox.IsChecked == true;
        foreach (var item in queue)
            item.IsSelected = target;
        RefreshQueueUiState();
    }

    private void ItemSelectCheckBox_Click(object sender, RoutedEventArgs e) => RefreshQueueUiState();

    private void MoveItemUp_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || sender is not FrameworkElement fe || fe.DataContext is not BatchQueueItem item) return;
        var queue = GetOrCreateQueue(_activeTool);
        var idx = queue.IndexOf(item);
        if (idx > 0)
            queue.Move(idx, idx - 1);
    }

    private void MoveItemDown_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || sender is not FrameworkElement fe || fe.DataContext is not BatchQueueItem item) return;
        var queue = GetOrCreateQueue(_activeTool);
        var idx = queue.IndexOf(item);
        if (idx >= 0 && idx < queue.Count - 1)
            queue.Move(idx, idx + 1);
    }

    private void RemoveItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || sender is not FrameworkElement fe || fe.DataContext is not BatchQueueItem item) return;
        GetOrCreateQueue(_activeTool).Remove(item);
        RefreshQueueUiState();
    }

    private void OpenItemOutput_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not BatchQueueItem item || string.IsNullOrWhiteSpace(item.OutputPath))
            return;

        if (item.OutputIsPdf && File.Exists(item.OutputPath))
        {
            OpenPdfRequested?.Invoke(item.OutputPath);
        }
        else if (item.IsOutputDirectory && Directory.Exists(item.OutputPath))
        {
            TryOpenInExplorer(item.OutputPath, selectFile: false);
        }
        else if (File.Exists(item.OutputPath))
        {
            try { Process.Start(new ProcessStartInfo(item.OutputPath) { UseShellExecute = true }); } catch { }
        }
    }

    private void RevealItemOutput_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not BatchQueueItem item || string.IsNullOrWhiteSpace(item.OutputPath))
            return;

        TryOpenInExplorer(item.OutputPath, selectFile: !item.IsOutputDirectory && File.Exists(item.OutputPath));
    }

    private async void BrowseFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;

        OutputFolderBox.Text = folder.Path;
        PersistOutputSettings();
    }

    private void OutputFolderBox_LostFocus(object sender, RoutedEventArgs e) => PersistOutputSettings();

    private void OpenExplorerCheckBox_Changed(object sender, RoutedEventArgs e) => PersistOutputSettings();

    private void PersistOutputSettings()
    {
        var settings = AppSettingsStore.Current;
        var dir = OutputFolderBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(dir))
            settings.LastBatchOutputDirectory = dir;
        settings.OpenFolderAfterBatch = OpenExplorerCheckBox.IsChecked == true;
        AppSettingsStore.Save(settings);
    }

    private void SplitModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SplitDefaultValueBox is null) return;
        var isCustom = SplitModeCombo.SelectedIndex == 1;
        SplitDefaultValueBox.PlaceholderText = isCustom ? "e.g. 1-2; 3-5" : "e.g. 2";
        if (isCustom && (string.IsNullOrWhiteSpace(SplitDefaultValueBox.Text) || int.TryParse(SplitDefaultValueBox.Text, out _)))
            SplitDefaultValueBox.Text = "1-2; 3-4";
        else if (!isCustom && !int.TryParse(SplitDefaultValueBox.Text, out _))
            SplitDefaultValueBox.Text = "1";
    }

    private void ApplySplitAllBtn_Click(object sender, RoutedEventArgs e)
    {
        var val = GetDefaultSplitExpression();
        foreach (var item in GetOrCreateQueue(BatchToolKind.SplitPdf))
            item.SplitExpression = val;
    }

    private string GetDefaultSplitExpression()
    {
        var raw = SplitDefaultValueBox?.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(raw)) return raw;
        return SplitModeCombo?.SelectedIndex == 1 ? "1-2; 3-4" : "1";
    }

    private void ImgCombineCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (ImgOutputNameRow is null) return;
        ImgOutputNameRow.Visibility = ImgCombineCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UseOcrCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (OcrLanguageCombo is null) return;
        OcrLanguageCombo.IsEnabled = UseOcrCheckBox.IsChecked == true;
    }

    private void QueueDropBorder_DragOver(object sender, DragEventArgs e)
    {
        if (_isRunning) return;
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = $"Add to {BatchToolCatalog.Get(_activeTool).Title}";
            if (Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var brushObj) && brushObj is Brush accentBrush)
                QueueDropBorder.BorderBrush = accentBrush;
            e.Handled = true;
        }
    }

    private void QueueDropBorder_DragLeave(object sender, DragEventArgs e)
    {
        ResetDropBorderBrush();
    }

    private async void QueueDropBorder_Drop(object sender, DragEventArgs e)
    {
        ResetDropBorderBrush();
        if (_isRunning || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;

        e.Handled = true;
        var items = await e.DataView.GetStorageItemsAsync();
        var paths = items.OfType<StorageFile>().Select(f => f.Path).ToArray();
        if (paths.Length > 0)
            await AddFilesFromPathsAsync(paths);
    }

    private void ResetDropBorderBrush()
    {
        if (Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out var brushObj) && brushObj is Brush cardStroke)
            QueueDropBorder.BorderBrush = cardStroke;
    }

    private void OpenOutputFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        var dir = ResolveOutputDirectory();
        if (Directory.Exists(dir))
            TryOpenInExplorer(dir, selectFile: false);
    }

    private void CancelBatchBtn_Click(object sender, RoutedEventArgs e)
    {
        var cts = _batchCts;
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        CancelBatchBtn.IsEnabled = false;
        BatchProgressSummaryText.Text = "Cancelling after current step...";
    }

    private async void RunBatchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;

        var queue = GetOrCreateQueue(_activeTool);
        var selected = queue.Where(i => i.IsSelected).ToList();
        var minRequired = _activeTool == BatchToolKind.MergePdf ? 2 : 1;
        if (selected.Count < minRequired) return;

        var outputDir = ResolveOutputDirectory();
        try
        {
            Directory.CreateDirectory(outputDir);
        }
        catch (Exception ex)
        {
            await ShowDialogAsync("Invalid output folder", $"Could not access or create \"{outputDir}\":\n{ex.Message}");
            return;
        }

        PersistOutputSettings();

        // Snapshot UI options on the UI thread before running background tasks
        var tool = _activeTool;
        var mergeFileName = EnsurePdfExtension(MergeOutputNameBox.Text, "Merged.pdf");
        var splitByCustomRanges = SplitModeCombo.SelectedIndex == 1;
        var compressLevel = (PdfCompressionLevel)Math.Clamp(CompressLevelCombo.SelectedIndex, 0, 2);
        var paperSize = PaperSizeCombo.SelectedIndex switch
        {
            1 => PdfPaperSizePreset.A4,
            2 => PdfPaperSizePreset.Legal,
            _ => PdfPaperSizePreset.Letter
        };
        PdfPaperSizePreset? imgPaperSize = ImgPageSizeCombo.SelectedIndex switch
        {
            1 => PdfPaperSizePreset.Letter,
            2 => PdfPaperSizePreset.A4,
            3 => PdfPaperSizePreset.Legal,
            _ => null
        };
        var imgMarginPt = ImgMarginCombo.SelectedIndex switch
        {
            1 => 18.0,
            2 => 36.0,
            _ => 0.0
        };
        var imgCombine = ImgCombineCheck.IsChecked == true;
        var imgCombinedName = EnsurePdfExtension(ImgOutputNameBox.Text, "Images.pdf");
        var useOcr = UseOcrCheckBox.IsChecked == true;
        var ocrLangTag = OcrLanguageCombo.SelectedIndex >= 0 && OcrLanguageCombo.SelectedIndex < _ocrLanguages.Count
            ? _ocrLanguages[OcrLanguageCombo.SelectedIndex].LanguageTag
            : null;
        var pptDpi = PptDpiCombo.SelectedIndex switch { 0 => 100, 2 => 200, _ => 150 };
        var pdfImgFormat = (PdfImageExportFormat)Math.Clamp(PdfImgFormatCombo.SelectedIndex, 0, 3);
        var pdfImgDpi = PdfImgDpiCombo.SelectedIndex switch { 0 => 100, 2 => 200, 3 => 300, _ => 150 };
        var pdfImgCombine = PdfImgLayoutCombo.SelectedIndex == 1;
        var pdfImgGrayscale = PdfImgColorCombo.SelectedIndex == 1;
        var pdfImgIncludeAnnots = PdfImgIncludeAnnotsCheck.IsChecked == true;
        var textFormat = (PdfTextExportFormat)Math.Clamp(PdfToTextFormatCombo.SelectedIndex, 0, 4);
        var openExplorerWhenDone = OpenExplorerCheckBox.IsChecked == true;

        PdfProtectionOptions? batchProtectOptions = null;
        if (tool == BatchToolKind.ProtectPdf)
        {
            var openPass = BatchProtectOpenPassBox.Password;
            var autoGenOwner = BatchProtectAutoGenOwnerCheck.IsChecked == true;
            var manualOwnerPass = autoGenOwner ? string.Empty : BatchProtectOwnerPassBox.Password;
            var printPerm = (PdfPrintPermission)Math.Clamp(BatchProtectPrintCombo.SelectedIndex, 0, 2);
            var allowModify = BatchProtectAllowModifyCheck.IsChecked == true;
            var allowCopy = BatchProtectAllowCopyCheck.IsChecked == true;
            var allowAnnotate = BatchProtectAllowAnnotateCheck.IsChecked == true;
            var allowAssemble = BatchProtectAllowAssembleCheck.IsChecked == true;
            var encryption = BatchProtectEncryptionCombo.SelectedIndex == 1
                ? PdfEncryptionAlgorithm.Aes128
                : PdfEncryptionAlgorithm.Aes256;

            var candidate = new PdfProtectionOptions(
                UserPassword: string.IsNullOrEmpty(openPass) ? null : openPass,
                OwnerPassword: string.IsNullOrEmpty(manualOwnerPass) ? null : manualOwnerPass,
                PrintPermission: printPerm,
                AllowModify: allowModify,
                AllowCopyOrExtract: allowCopy,
                AllowAnnotateAndFillForms: allowAnnotate,
                AllowAssemble: allowAssemble,
                Encryption: encryption);

            if (!candidate.HasAnyProtection)
            {
                await ShowDialogAsync("No protection selected", "Set an open password or enable at least one permission restriction before protecting PDFs.");
                return;
            }

            if (candidate.HasAnyRestriction
                && !string.IsNullOrEmpty(candidate.UserPassword)
                && !string.IsNullOrEmpty(candidate.OwnerPassword)
                && string.Equals(candidate.UserPassword, candidate.OwnerPassword, StringComparison.Ordinal))
            {
                await ShowDialogAsync("Invalid passwords", "The permissions password must be different from the open password when restrictions are enabled.");
                return;
            }

            batchProtectOptions = candidate;

            // Prompt per-file for any already-protected PDFs before starting the batch loop.
            foreach (var item in selected)
            {
                if (!await PdfDocumentEditService.HasOwnerAccessAsync(item.FilePath, item.InputPassword))
                {
                    var entered = await PromptForBatchFileOwnerPasswordAsync(item.FileName);
                    if (entered is not null)
                        item.InputPassword = entered;
                }
            }
        }

        var generatedPasswords = new List<(string FileName, string OutputPath, string OwnerPassword)>();

        SetRunningState(true, selected.Count);

        var oldCts = Interlocked.Exchange(ref _batchCts, new CancellationTokenSource());
        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
            oldCts.Dispose();
        }
        var ct = _batchCts.Token;

        var succeededCount = 0;
        var failedCount = 0;
        string? primaryOutputForExplorer = null;
        var cancelled = false;

        try
        {
            if (tool == BatchToolKind.MergePdf)
            {
                foreach (var item in selected)
                {
                    item.Status = BatchItemStatus.Processing;
                    item.StatusText = "Preparing...";
                    item.ErrorTooltip = null;
                }

                BatchProgressBar.IsIndeterminate = true;
                BatchProgressSummaryText.Text = $"Merging {selected.Count} PDF files...";

                var sources = new List<PdfMergeSource>(selected.Count);
                foreach (var item in selected)
                {
                    ct.ThrowIfCancellationRequested();
                    var pageCount = item.PageCount;
                    if (pageCount <= 0)
                    {
                        pageCount = await Task.Run(() =>
                        {
                            using var s = PdfiumDocumentSession.Open(item.FilePath);
                            return s.PageCount;
                        }, ct);
                        item.PageCount = pageCount;
                    }

                    var rangeText = item.PageRangeText?.Trim();
                    IReadOnlyList<int>? indices = null;
                    if (!string.IsNullOrWhiteSpace(rangeText) && !rangeText.Equals("all", StringComparison.OrdinalIgnoreCase))
                        indices = PdfPageOrganizeService.ParsePageRange(rangeText, pageCount);

                    sources.Add(new PdfMergeSource(item.FilePath, null, indices));
                }

                var outPath = GetUniquePath(outputDir, mergeFileName);
                await PdfPageOrganizeService.MergePdfsAsync(sources, outPath, ct);
                primaryOutputForExplorer = outPath;

                foreach (var item in selected)
                {
                    item.Status = BatchItemStatus.Succeeded;
                    item.StatusText = "Merged";
                    item.OutputPath = outPath;
                    item.IsOutputDirectory = false;
                    item.IsSelected = false;
                }
                succeededCount = selected.Count;
                BatchProgressBar.IsIndeterminate = false;
                BatchProgressBar.Value = 100;
            }
            else if (tool == BatchToolKind.ImageToPdf && imgCombine)
            {
                foreach (var item in selected)
                {
                    item.Status = BatchItemStatus.Processing;
                    item.StatusText = "Combining...";
                    item.ErrorTooltip = null;
                }

                BatchProgressBar.IsIndeterminate = true;
                BatchProgressSummaryText.Text = $"Combining {selected.Count} image{(selected.Count == 1 ? "" : "s")} into PDF...";

                var outPath = GetUniquePath(outputDir, imgCombinedName);
                await PdfImportService.ConvertImagesToPdfAsync(
                    selected.Select(i => i.FilePath).ToList(),
                    outPath,
                    fitToPaperSize: imgPaperSize,
                    ct: ct,
                    marginPoints: imgMarginPt);
                primaryOutputForExplorer = outPath;

                foreach (var item in selected)
                {
                    item.Status = BatchItemStatus.Succeeded;
                    item.StatusText = "Converted";
                    item.OutputPath = outPath;
                    item.IsOutputDirectory = false;
                    item.IsSelected = false;
                }
                succeededCount = selected.Count;
                BatchProgressBar.IsIndeterminate = false;
                BatchProgressBar.Value = 100;
            }
            else
            {
                BatchProgressBar.IsIndeterminate = false;
                for (var idx = 0; idx < selected.Count; idx++)
                {
                    if (ct.IsCancellationRequested)
                    {
                        cancelled = true;
                        break;
                    }

                    var item = selected[idx];
                    item.Status = BatchItemStatus.Processing;
                    item.StatusText = GetProcessingVerb(tool);
                    item.ErrorTooltip = null;
                    BatchProgressSummaryText.Text = $"Processing {idx + 1} of {selected.Count}: {item.FileName}";
                    BatchProgressBar.Value = idx * 100.0 / selected.Count;

                    var pageProgress = new Progress<(int Current, int Total)>(p =>
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (item.Status == BatchItemStatus.Processing)
                                item.StatusText = $"Page {p.Current} / {p.Total}";
                        });
                    });

                    try
                    {
                        var baseName = Path.GetFileNameWithoutExtension(item.FileName);
                        switch (tool)
                        {
                            case BatchToolKind.SplitPdf:
                            {
                                var splitSubDir = Path.Combine(outputDir, SanitizeFolderName(baseName));
                                Directory.CreateDirectory(splitSubDir);
                                var pageCount = await EnsurePdfPageCountAsync(item, ct);
                                var expr = string.IsNullOrWhiteSpace(item.SplitExpression)
                                    ? GetDefaultSplitExpression()
                                    : item.SplitExpression.Trim();

                                IReadOnlyList<string> created;
                                if (splitByCustomRanges || expr.Contains('-') || expr.Contains(';') || expr.Contains(','))
                                {
                                    var groups = PdfPageOrganizeService.ParseSplitGroups(expr, pageCount);
                                    created = await PdfPageOrganizeService.SplitByRangesAsync(item.FilePath, splitSubDir, baseName, groups, ct: ct);
                                }
                                else if (int.TryParse(expr, out var n) && n >= 1)
                                {
                                    created = await PdfPageOrganizeService.SplitByEveryNPagesAsync(item.FilePath, splitSubDir, baseName, n, ct: ct);
                                }
                                else
                                {
                                    throw new FormatException($"Invalid split value '{expr}'. Enter a number (e.g. 2) or ranges (e.g. 1-2; 3-5).");
                                }

                                item.OutputPath = created.Count == 1 ? created[0] : splitSubDir;
                                item.IsOutputDirectory = created.Count != 1;
                                item.StatusText = $"Split ({created.Count} file{(created.Count == 1 ? "" : "s")})";
                                primaryOutputForExplorer ??= item.OutputPath;
                                break;
                            }

                            case BatchToolKind.CompressPdf:
                            {
                                var outPath = GetUniquePath(outputDir, $"{baseName}_compressed.pdf");
                                var res = await PdfPageOrganizeService.CompressPdfAsync(item.FilePath, outPath, compressLevel, ct: ct);
                                item.CompressedSizeDisplay = res.SavingsPercent >= 0.5
                                    ? $"{BatchToolCatalog.FormatBytes(res.CompressedBytes)} (-{res.SavingsPercent:F0}%)"
                                    : BatchToolCatalog.FormatBytes(res.CompressedBytes);
                                item.OutputPath = res.OutputPath;
                                item.IsOutputDirectory = false;
                                item.StatusText = res.SavingsPercent >= 0.5 ? $"Saved {res.SavingsPercent:F0}%" : "Optimized";
                                primaryOutputForExplorer ??= res.OutputPath;
                                break;
                            }

                            case BatchToolKind.ProtectPdf:
                            {
                                var outPath = GetUniquePath(outputDir, $"{baseName}_protected.pdf");
                                var res = await PdfDocumentEditService.ProtectAsync(
                                    item.FilePath,
                                    outPath,
                                    batchProtectOptions!,
                                    ct: ct,
                                    currentPassword: item.InputPassword);
                                if (res.OwnerPasswordAutoGenerated)
                                    generatedPasswords.Add((Path.GetFileName(outPath), outPath, res.EffectiveOwnerPassword));
                                item.OutputPath = outPath;
                                item.IsOutputDirectory = false;
                                item.StatusText = res.AppliedEncryption == PdfEncryptionAlgorithm.Aes256
                                    ? "Protected (AES-256)"
                                    : "Protected (AES-128)";
                                primaryOutputForExplorer ??= outPath;
                                break;
                            }

                            case BatchToolKind.WordToPdf:
                            case BatchToolKind.ExcelToPdf:
                            case BatchToolKind.PptToPdf:
                            case BatchToolKind.RtfToPdf:
                            case BatchToolKind.TextToPdf:
                            {
                                var outPath = GetUniquePath(outputDir, $"{baseName}.pdf");
                                await PdfImportService.ConvertFileToPdfAsync(item.FilePath, outPath, paperSize, ct);
                                item.OutputPath = outPath;
                                item.IsOutputDirectory = false;
                                item.StatusText = "Converted";
                                primaryOutputForExplorer ??= outPath;
                                break;
                            }

                            case BatchToolKind.ImageToPdf:
                            {
                                var outPath = GetUniquePath(outputDir, $"{baseName}.pdf");
                                await PdfImportService.ConvertImagesToPdfAsync(new[] { item.FilePath }, outPath, imgPaperSize, ct, imgMarginPt);
                                item.OutputPath = outPath;
                                item.IsOutputDirectory = false;
                                item.StatusText = "Converted";
                                primaryOutputForExplorer ??= outPath;
                                break;
                            }

                            case BatchToolKind.PdfToWord:
                            {
                                var indices = await ResolveItemPageRangeAsync(item, ct);
                                var outPath = GetUniquePath(outputDir, $"{baseName}.docx");
                                await RemotePdfJobRunner.ExportDocxAsync(item.FilePath, outPath, indices, useOcr, ocrLangTag, null, pageProgress, ct);
                                item.OutputPath = outPath;
                                item.IsOutputDirectory = false;
                                item.StatusText = "Converted";
                                primaryOutputForExplorer ??= outPath;
                                break;
                            }

                            case BatchToolKind.PdfToExcel:
                            {
                                var indices = await ResolveItemPageRangeAsync(item, ct);
                                var outPath = GetUniquePath(outputDir, $"{baseName}.xlsx");
                                await RemotePdfJobRunner.ExportXlsxAsync(item.FilePath, outPath, indices, useOcr, ocrLangTag, null, pageProgress, ct);
                                item.OutputPath = outPath;
                                item.IsOutputDirectory = false;
                                item.StatusText = "Converted";
                                primaryOutputForExplorer ??= outPath;
                                break;
                            }

                            case BatchToolKind.PdfToPpt:
                            {
                                var indices = await ResolveItemPageRangeAsync(item, ct);
                                var outPath = GetUniquePath(outputDir, $"{baseName}.pptx");
                                await RemotePdfJobRunner.ExportPptxAsync(item.FilePath, outPath, indices, pptDpi, null, pageProgress, ct);
                                item.OutputPath = outPath;
                                item.IsOutputDirectory = false;
                                item.StatusText = "Converted";
                                primaryOutputForExplorer ??= outPath;
                                break;
                            }

                            case BatchToolKind.PdfToImage:
                            case BatchToolKind.PdfToPng:
                            case BatchToolKind.PdfToJpeg:
                            {
                                var effectiveFmt = tool switch
                                {
                                    BatchToolKind.PdfToPng => PdfImageExportFormat.Png,
                                    BatchToolKind.PdfToJpeg => PdfImageExportFormat.Jpeg,
                                    _ => pdfImgFormat
                                };
                                var indices = await ResolveItemPageRangeAsync(item, ct);
                                var targetDir = pdfImgCombine ? outputDir : Path.Combine(outputDir, SanitizeFolderName(baseName));
                                Directory.CreateDirectory(targetDir);
                                var files = await PdfExportService.ConvertPdfToImagesAsync(
                                    item.FilePath,
                                    targetDir,
                                    baseName,
                                    effectiveFmt,
                                    pdfImgDpi,
                                    indices,
                                    null,
                                    pageProgress,
                                    ct,
                                    grayscale: pdfImgGrayscale,
                                    includeAnnotations: pdfImgIncludeAnnots,
                                    combineIntoSingleImage: pdfImgCombine);

                                item.OutputPath = files.Count == 1 ? files[0] : targetDir;
                                item.IsOutputDirectory = files.Count != 1;
                                item.StatusText = files.Count == 1 ? "Converted" : $"Exported ({files.Count} imgs)";
                                primaryOutputForExplorer ??= item.OutputPath;
                                break;
                            }

                            case BatchToolKind.PdfToText:
                            case BatchToolKind.PdfToHtml:
                            case BatchToolKind.PdfToXml:
                            case BatchToolKind.PdfToRtf:
                            {
                                var effectiveTextFmt = tool switch
                                {
                                    BatchToolKind.PdfToHtml => PdfTextExportFormat.Html,
                                    BatchToolKind.PdfToXml => PdfTextExportFormat.Xml,
                                    BatchToolKind.PdfToRtf => PdfTextExportFormat.Rtf,
                                    _ => textFormat
                                };
                                var indices = await ResolveItemPageRangeAsync(item, ct);
                                var ext = effectiveTextFmt switch
                                {
                                    PdfTextExportFormat.Markdown => ".md",
                                    PdfTextExportFormat.Html => ".html",
                                    PdfTextExportFormat.Xml => ".xml",
                                    PdfTextExportFormat.Rtf => ".rtf",
                                    _ => ".txt"
                                };
                                var outPath = GetUniquePath(outputDir, $"{baseName}{ext}");
                                await RemotePdfJobRunner.ExportTextFileAsync(item.FilePath, outPath, effectiveTextFmt, indices, useOcr, ocrLangTag, null, pageProgress, ct);
                                item.OutputPath = outPath;
                                item.IsOutputDirectory = false;
                                item.StatusText = "Converted";
                                primaryOutputForExplorer ??= outPath;
                                break;
                            }
                        }

                        item.Status = BatchItemStatus.Succeeded;
                        item.IsSelected = false;
                        succeededCount++;
                    }
                    catch (OperationCanceledException)
                    {
                        item.Status = BatchItemStatus.Ready;
                        item.StatusText = "Cancelled";
                        cancelled = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        item.Status = BatchItemStatus.Failed;
                        item.StatusText = "Failed";
                        item.ErrorTooltip = ex.Message;
                        failedCount++;
                    }

                    BatchProgressBar.Value = (idx + 1) * 100.0 / selected.Count;
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            foreach (var item in selected.Where(i => i.Status == BatchItemStatus.Processing))
            {
                item.Status = BatchItemStatus.Ready;
                item.StatusText = "Cancelled";
            }
        }
        catch (Exception ex)
        {
            foreach (var item in selected.Where(i => i.Status == BatchItemStatus.Processing))
            {
                item.Status = BatchItemStatus.Failed;
                item.StatusText = "Failed";
                item.ErrorTooltip = ex.Message;
            }
            failedCount = selected.Count(i => i.Status == BatchItemStatus.Failed);
            await ShowDialogAsync($"{BatchToolCatalog.Get(tool).Title} failed", ex.Message);
        }
        finally
        {
            var finishCts = Interlocked.Exchange(ref _batchCts, null);
            finishCts?.Dispose();
            SetRunningState(false, selected.Count);

            if (cancelled)
            {
                BatchProgressSummaryText.Text = succeededCount > 0
                    ? $"Cancelled — {succeededCount} completed before cancelling."
                    : "Cancelled.";
            }
            else if (failedCount == 0 && succeededCount > 0)
            {
                BatchProgressSummaryText.Text = $"Completed {succeededCount} file{(succeededCount == 1 ? "" : "s")} successfully.";
                OpenOutputFolderShortcutBtn.Visibility = Visibility.Visible;
            }
            else if (succeededCount > 0 && failedCount > 0)
            {
                BatchProgressSummaryText.Text = $"Completed {succeededCount} file{(succeededCount == 1 ? "" : "s")}, {failedCount} failed (hover Failed status for details).";
                OpenOutputFolderShortcutBtn.Visibility = Visibility.Visible;
            }
            else if (failedCount > 0)
            {
                BatchProgressSummaryText.Text = $"{failedCount} file{(failedCount == 1 ? "" : "s")} failed. Hover the Failed status for error details.";
            }

            if (generatedPasswords.Count > 0)
            {
                await ShowGeneratedPasswordsSummaryDialogAsync(generatedPasswords);
            }

            if (openExplorerWhenDone && succeededCount > 0 && !cancelled)
            {
                if (!string.IsNullOrWhiteSpace(primaryOutputForExplorer) && File.Exists(primaryOutputForExplorer))
                    TryOpenInExplorer(primaryOutputForExplorer, selectFile: true);
                else if (Directory.Exists(outputDir))
                    TryOpenInExplorer(outputDir, selectFile: false);
            }
        }
    }

    private async Task<int> EnsurePdfPageCountAsync(BatchQueueItem item, CancellationToken ct)
    {
        if (item.PageCount > 0) return item.PageCount;
        var count = await Task.Run(() =>
        {
            using var session = PdfiumDocumentSession.Open(item.FilePath);
            return session.PageCount;
        }, ct);
        DispatcherQueue.TryEnqueue(() => item.PageCount = count);
        return count;
    }

    private async Task<IReadOnlyList<int>?> ResolveItemPageRangeAsync(BatchQueueItem item, CancellationToken ct)
    {
        var rangeText = item.PageRangeText?.Trim();
        if (string.IsNullOrWhiteSpace(rangeText) || rangeText.Equals("all", StringComparison.OrdinalIgnoreCase))
            return null;

        var pageCount = await EnsurePdfPageCountAsync(item, ct);
        return PdfPageOrganizeService.ParsePageRange(rangeText, pageCount);
    }

    private void SetRunningState(bool running, int totalCount)
    {
        _isRunning = running;
        ToolsNavView.IsBackEnabled = !running;
        CancelBatchBtn.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        CancelBatchBtn.IsEnabled = running;
        BatchProgressRow.Visibility = Visibility.Visible;
        if (running)
        {
            BatchProgressBar.IsIndeterminate = false;
            BatchProgressBar.Value = 0;
            OpenOutputFolderShortcutBtn.Visibility = Visibility.Collapsed;
            BatchProgressSummaryText.Text = $"Starting batch ({totalCount} file{(totalCount == 1 ? "" : "s")})...";
        }
        RefreshQueueUiState();
    }

    private string ResolveOutputDirectory()
    {
        var raw = OutputFolderBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(raw)) return raw;
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "WinPDF Output");
        OutputFolderBox.Text = fallback;
        return fallback;
    }

    private static string GetProcessingVerb(BatchToolKind tool) => tool switch
    {
        BatchToolKind.MergePdf => "Merging...",
        BatchToolKind.SplitPdf => "Splitting...",
        BatchToolKind.CompressPdf => "Compressing...",
        BatchToolKind.ProtectPdf => "Protecting...",
        _ => "Converting..."
    };

    private void BatchProtectPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingProtectPreset || BatchProtectPresetCombo is null || BatchProtectPrintCombo is null) return;
        _syncingProtectPreset = true;
        try
        {
            switch (BatchProtectPresetCombo.SelectedIndex)
            {
                case 0: // Read-only
                    BatchProtectPrintCombo.SelectedIndex = 0;
                    BatchProtectAllowModifyCheck.IsChecked = false;
                    BatchProtectAllowCopyCheck.IsChecked = false;
                    BatchProtectAllowAnnotateCheck.IsChecked = false;
                    BatchProtectAllowAssembleCheck.IsChecked = false;
                    break;
                case 1: // Allow printing only
                    BatchProtectPrintCombo.SelectedIndex = 2;
                    BatchProtectAllowModifyCheck.IsChecked = false;
                    BatchProtectAllowCopyCheck.IsChecked = false;
                    BatchProtectAllowAnnotateCheck.IsChecked = false;
                    BatchProtectAllowAssembleCheck.IsChecked = false;
                    break;
                case 2: // Allow printing & forms
                    BatchProtectPrintCombo.SelectedIndex = 2;
                    BatchProtectAllowModifyCheck.IsChecked = false;
                    BatchProtectAllowCopyCheck.IsChecked = false;
                    BatchProtectAllowAnnotateCheck.IsChecked = true;
                    BatchProtectAllowAssembleCheck.IsChecked = false;
                    break;
                case 3: // Open password only
                    BatchProtectPrintCombo.SelectedIndex = 2;
                    BatchProtectAllowModifyCheck.IsChecked = true;
                    BatchProtectAllowCopyCheck.IsChecked = true;
                    BatchProtectAllowAnnotateCheck.IsChecked = true;
                    BatchProtectAllowAssembleCheck.IsChecked = true;
                    break;
            }
        }
        finally
        {
            _syncingProtectPreset = false;
        }
    }

    private void BatchProtectPermission_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingProtectPreset || BatchProtectPresetCombo is null) return;
        _syncingProtectPreset = true;
        try
        {
            BatchProtectPresetCombo.SelectedIndex = 4; // Custom
        }
        finally
        {
            _syncingProtectPreset = false;
        }
    }

    private void BatchProtectAutoGenOwnerCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (BatchProtectOwnerPassBox is null || BatchProtectAutoGenOwnerCheck is null) return;
        BatchProtectOwnerPassBox.IsEnabled = BatchProtectAutoGenOwnerCheck.IsChecked != true;
    }

    private async Task<string?> PromptForBatchFileOwnerPasswordAsync(string fileName)
    {
        if (XamlRoot is null) return null;

        var passBox = new PasswordBox
        {
            Header = "Current permissions (owner) password",
            PlaceholderText = "Enter owner password",
            PasswordRevealMode = PasswordRevealMode.Peek
        };
        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };
        panel.Children.Add(new TextBlock
        {
            Text = $"\"{fileName}\" is already protected. Enter its current owner password to re-protect it (or Cancel to skip).",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5
        });
        panel.Children.Add(passBox);

        var dlg = new ContentDialog
        {
            Title = "Owner password required",
            Content = panel,
            PrimaryButtonText = "Continue",
            CloseButtonText = "Skip",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        var result = await DialogAccessibilityHelper.ShowWithFocusManagementAsync(dlg, passBox);
        return result == ContentDialogResult.Primary ? passBox.Password : null;
    }

    private async Task ShowGeneratedPasswordsSummaryDialogAsync(
        IReadOnlyList<(string FileName, string OutputPath, string OwnerPassword)> entries)
    {
        if (XamlRoot is null || entries.Count == 0) return;

        var summaryLines = new StringBuilder();
        var csvLines = new StringBuilder();
        csvLines.AppendLine("FileName,OutputPath,PermissionsPassword");
        foreach (var (fileName, outputPath, ownerPass) in entries)
        {
            summaryLines.AppendLine($"{fileName}  ->  {ownerPass}");
            csvLines.AppendLine($"\"{fileName.Replace("\"", "\"\"")}\",\"{outputPath.Replace("\"", "\"\"")}\",\"{ownerPass.Replace("\"", "\"\"")}\"");
        }

        var summaryText = summaryLines.ToString().TrimEnd();
        var box = new TextBox
        {
            Text = summaryText,
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            MaxHeight = 240
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);

        var copyBtn = new Button { Content = "Copy all" };
        copyBtn.Click += (_, _) =>
        {
            var dp = new DataPackage();
            dp.SetText(summaryText);
            Clipboard.SetContent(dp);
            copyBtn.Content = "Copied";
        };

        var saveCsvBtn = new Button { Content = "Save CSV..." };
        saveCsvBtn.Click += async (_, _) =>
        {
            var window = App.FindWindowForContent(this);
            if (window is null) return;
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"WinPDF_PermissionsPasswords_{DateTime.Now:yyyyMMdd_HHmm}"
            };
            picker.FileTypeChoices.Add("CSV file", [".csv"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            var file = await picker.PickSaveFileAsync();
            if (file is not null)
            {
                await File.WriteAllTextAsync(file.Path, csvLines.ToString(), Encoding.UTF8);
                saveCsvBtn.Content = "Saved CSV";
            }
        };

        var actionsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actionsRow.Children.Add(copyBtn);
        actionsRow.Children.Add(saveCsvBtn);

        var panel = new StackPanel { Spacing = 10, MinWidth = 460 };
        panel.Children.Add(new TextBlock
        {
            Text = "Save these auto-generated permissions passwords now. Without them, security restrictions cannot be removed from these PDFs later.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5
        });
        panel.Children.Add(box);
        panel.Children.Add(actionsRow);

        var dlg = new ContentDialog
        {
            Title = "Generated permissions passwords",
            Content = panel,
            CloseButtonText = "Done",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        await DialogAccessibilityHelper.ShowWithFocusManagementAsync(dlg, copyBtn);
    }

    private static string EnsurePdfExtension(string? rawName, string fallback)
    {
        var name = string.IsNullOrWhiteSpace(rawName) ? fallback : rawName.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        name = new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(name)) name = fallback;
        if (!name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            name += ".pdf";
        return name;
    }

    private static string SanitizeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string((name ?? "Output").Where(c => !invalid.Contains(c)).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(clean) ? "Output" : clean;
    }

    private static string GetUniquePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate)) return candidate;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 2; i < 10000; i++)
        {
            var next = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!File.Exists(next)) return next;
        }
        return Path.Combine(directory, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static void TryOpenInExplorer(string path, bool selectFile)
    {
        try
        {
            if (selectFile)
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private async Task ShowDialogAsync(string title, string content)
    {
        if (XamlRoot is null) return;
        var dlg = new ContentDialog
        {
            Title = title,
            Content = content,
            CloseButtonText = "OK",
            XamlRoot = XamlRoot,
            RequestedTheme = Services.SystemEffectsService.EffectiveTheme
        };
        await dlg.ShowAsync();
    }
}
