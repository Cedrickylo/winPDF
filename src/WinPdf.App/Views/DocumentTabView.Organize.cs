using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.Core.Services;
using WinRT.Interop;

namespace WinPdf.App.Views;

public sealed partial class DocumentTabView
{
    private bool _wasLeftPaneOpenBeforeOrganize = true;

    public event Action<string, string>? OpenDraftRequested;
    public event Action<string>? OpenFileRequested;

    public void SwitchToMode(AppWorkspaceMode mode) => ApplyWorkspaceMode(mode);

    private void WireOrganizeEvents()
    {
        OrganizePagesGrid.SelectionChanged -= OrganizePagesGrid_SelectionChanged;
        OrganizePagesGrid.SelectionChanged += OrganizePagesGrid_SelectionChanged;
        OrganizePagesGrid.ReorderRequested -= OrganizePagesGrid_ReorderRequested;
        OrganizePagesGrid.ReorderRequested += OrganizePagesGrid_ReorderRequested;
        OrganizePagesGrid.RotateRequested -= OrganizePagesGrid_RotateRequested;
        OrganizePagesGrid.RotateRequested += OrganizePagesGrid_RotateRequested;
        OrganizePagesGrid.DuplicateRequested -= OrganizePagesGrid_DuplicateRequested;
        OrganizePagesGrid.DuplicateRequested += OrganizePagesGrid_DuplicateRequested;
        OrganizePagesGrid.DeleteRequested -= OrganizePagesGrid_DeleteRequested;
        OrganizePagesGrid.DeleteRequested += OrganizePagesGrid_DeleteRequested;
        OrganizePagesGrid.InsertBlankAtRequested -= OrganizePagesGrid_InsertBlankAtRequested;
        OrganizePagesGrid.InsertBlankAtRequested += OrganizePagesGrid_InsertBlankAtRequested;
        OrganizePagesGrid.ExtractRequested -= OrganizePagesGrid_ExtractRequested;
        OrganizePagesGrid.ExtractRequested += OrganizePagesGrid_ExtractRequested;
        OrganizePagesGrid.OpenPageInReadModeRequested -= OrganizePagesGrid_OpenPageInReadModeRequested;
        OrganizePagesGrid.OpenPageInReadModeRequested += OrganizePagesGrid_OpenPageInReadModeRequested;
        OrganizePagesGrid.InsertPdfRequested -= OrganizePagesGrid_InsertPdfRequested;
        OrganizePagesGrid.InsertPdfRequested += OrganizePagesGrid_InsertPdfRequested;
        OrganizePagesGrid.CropRequested -= OrganizePagesGrid_CropRequested;
        OrganizePagesGrid.CropRequested += OrganizePagesGrid_CropRequested;
        OrganizePagesGrid.ResizeRequested -= OrganizePagesGrid_ResizeRequested;
        OrganizePagesGrid.ResizeRequested += OrganizePagesGrid_ResizeRequested;
        OrganizePagesGrid.CompressRequested -= OrganizePagesGrid_CompressRequested;
        OrganizePagesGrid.CompressRequested += OrganizePagesGrid_CompressRequested;
        OrganizePagesGrid.MergeRequested -= OrganizePagesGrid_MergeRequested;
        OrganizePagesGrid.MergeRequested += OrganizePagesGrid_MergeRequested;
        OrganizePagesGrid.UndoRequested -= OrganizePagesGrid_UndoRequested;
        OrganizePagesGrid.UndoRequested += OrganizePagesGrid_UndoRequested;
        OrganizePagesGrid.RedoRequested -= OrganizePagesGrid_RedoRequested;
        OrganizePagesGrid.RedoRequested += OrganizePagesGrid_RedoRequested;
        OrganizePagesGrid.PrintRequested -= OrganizePagesGrid_PrintRequested;
        OrganizePagesGrid.PrintRequested += OrganizePagesGrid_PrintRequested;
    }

    private void UnwireOrganizeEvents()
    {
        OrganizePagesGrid.SelectionChanged -= OrganizePagesGrid_SelectionChanged;
        OrganizePagesGrid.ReorderRequested -= OrganizePagesGrid_ReorderRequested;
        OrganizePagesGrid.RotateRequested -= OrganizePagesGrid_RotateRequested;
        OrganizePagesGrid.DuplicateRequested -= OrganizePagesGrid_DuplicateRequested;
        OrganizePagesGrid.DeleteRequested -= OrganizePagesGrid_DeleteRequested;
        OrganizePagesGrid.InsertBlankAtRequested -= OrganizePagesGrid_InsertBlankAtRequested;
        OrganizePagesGrid.ExtractRequested -= OrganizePagesGrid_ExtractRequested;
        OrganizePagesGrid.OpenPageInReadModeRequested -= OrganizePagesGrid_OpenPageInReadModeRequested;
        OrganizePagesGrid.InsertPdfRequested -= OrganizePagesGrid_InsertPdfRequested;
        OrganizePagesGrid.CropRequested -= OrganizePagesGrid_CropRequested;
        OrganizePagesGrid.ResizeRequested -= OrganizePagesGrid_ResizeRequested;
        OrganizePagesGrid.CompressRequested -= OrganizePagesGrid_CompressRequested;
        OrganizePagesGrid.MergeRequested -= OrganizePagesGrid_MergeRequested;
        OrganizePagesGrid.UndoRequested -= OrganizePagesGrid_UndoRequested;
        OrganizePagesGrid.RedoRequested -= OrganizePagesGrid_RedoRequested;
        OrganizePagesGrid.PrintRequested -= OrganizePagesGrid_PrintRequested;
    }

    private void OrganizePagesGrid_InsertPdfRequested() => OrganizeInsertPdf_Click(this, new RoutedEventArgs());
    private void OrganizePagesGrid_CropRequested() => OrganizeCrop_Click(this, new RoutedEventArgs());
    private void OrganizePagesGrid_ResizeRequested() => OrganizeResize_Click(this, new RoutedEventArgs());
    private void OrganizePagesGrid_CompressRequested() => OrganizeCompress_Click(this, new RoutedEventArgs());
    private void OrganizePagesGrid_MergeRequested() => OrganizeMerge_Click(this, new RoutedEventArgs());
    private void OrganizePagesGrid_UndoRequested() => Undo();
    private void OrganizePagesGrid_RedoRequested() => Redo();
    private void OrganizePagesGrid_PrintRequested() => Print_Click(this, new RoutedEventArgs());

    private void OrganizePagesGrid_SelectionChanged() => UpdateOrganizeUiState();

    private void UpdateOrganizeUiState()
    {
        if (_vm is null) return;
        var sel = OrganizePagesGrid.SelectedCount;
        var total = _vm.PageCount;
        OrganizeSelectionBadge.Text = sel == 0 ? $"All ({total})" : $"{sel} of {total}";

        var showSelectionPopup = _vm.ActiveMode == AppWorkspaceMode.Organize && sel > 0;
        OrganizeSelectionPopup.Opacity = showSelectionPopup ? 1.0 : 0.0;
        OrganizeSelectionPopup.Translation = showSelectionPopup
            ? System.Numerics.Vector3.Zero
            : new System.Numerics.Vector3(0, -14, 0);
        OrganizeSelectionPopup.IsHitTestVisible = showSelectionPopup;
        if (showSelectionPopup)
        {
            OrganizePopupCountText.Text = $"{sel} of {total} selected";
            OrganizePopupSelectAllBtn.IsEnabled = sel < total;
        }

        if (_vm.ActiveMode == AppWorkspaceMode.Organize)
        {
            UndoAnnotBtn.IsEnabled = _vm.CanUndoDocument;
            RedoAnnotBtn.IsEnabled = _vm.CanRedoDocument;
        }
    }

    private IReadOnlyList<int> GetTargetOrganizePages(bool fallbackToAll)
    {
        if (_vm is null || _vm.PageCount == 0) return Array.Empty<int>();
        var selected = OrganizePagesGrid.GetSelectedPageIndices();
        if (selected.Count > 0) return selected;
        if (fallbackToAll) return Enumerable.Range(0, _vm.PageCount).ToList();
        return new[] { Math.Clamp(_vm.CurrentPageNumber - 1, 0, _vm.PageCount - 1) };
    }

    private static string FormatPagesExpression(IReadOnlyList<int> zeroBasedIndices)
    {
        if (zeroBasedIndices.Count == 0) return string.Empty;
        var sorted = zeroBasedIndices.Distinct().OrderBy(i => i).ToList();
        var parts = new List<string>();
        var start = sorted[0];
        var prev = start;
        for (var i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] == prev + 1)
            {
                prev = sorted[i];
            }
            else
            {
                parts.Add(start == prev ? $"{start + 1}" : $"{start + 1}-{prev + 1}");
                start = prev = sorted[i];
            }
        }
        parts.Add(start == prev ? $"{start + 1}" : $"{start + 1}-{prev + 1}");
        return string.Join(", ", parts);
    }

    private void OrganizeSelectAll_Click(object sender, RoutedEventArgs e) => OrganizePagesGrid.SelectAll();
    private void OrganizeSelectOdd_Click(object sender, RoutedEventArgs e) => OrganizePagesGrid.SelectOddPages();
    private void OrganizeSelectEven_Click(object sender, RoutedEventArgs e) => OrganizePagesGrid.SelectEvenPages();
    private void OrganizeSelectInvert_Click(object sender, RoutedEventArgs e) => OrganizePagesGrid.InvertSelection();
    private void OrganizeClearSelection_Click(object sender, RoutedEventArgs e) => OrganizePagesGrid.ClearSelection();

    private void OrganizePagesGrid_OpenPageInReadModeRequested(int pageIndex)
    {
        if (_vm is null) return;
        ApplyWorkspaceMode(AppWorkspaceMode.Read);
        _vm.NavigateToPage(pageIndex + 1);
    }

    private async void OrganizePagesGrid_ReorderRequested(IReadOnlyList<int> newOrder)
    {
        if (_vm is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAssemble, "Reordering pages is restricted by this PDF's security settings."))
        {
            OrganizePagesGrid.RefreshCards();
            return;
        }
        try
        {
            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfPageOrganizeService.ReorderPagesAsync(src, dst, newOrder, _vm.DocumentPassword));
            UpdateOrganizeUiState();
        }
        catch (Exception ex)
        {
            OrganizePagesGrid.RefreshCards();
            await ShowInfoDialogAsync("Reorder failed", ex.Message);
        }
    }

    private async void OrganizePagesGrid_RotateRequested(IReadOnlyList<int> pages, int degrees)
    {
        await ExecuteRotatePagesAsync(pages, degrees);
    }

    private async void OrganizeRotateLeft_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteRotatePagesAsync(GetTargetOrganizePages(fallbackToAll: true), -90);
    }

    private async void OrganizeRotateRight_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteRotatePagesAsync(GetTargetOrganizePages(fallbackToAll: true), 90);
    }

    private async Task ExecuteRotatePagesAsync(IReadOnlyList<int> pages, int degrees)
    {
        if (_vm is null || pages.Count == 0) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAssemble, "Rotating pages is restricted by this PDF's security settings."))
            return;
        try
        {
            var restoreSel = OrganizePagesGrid.GetSelectedPageIndices();
            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfPageOrganizeService.RotatePagesAsync(src, dst, pages, degrees, _vm.DocumentPassword));
            if (restoreSel.Count > 0) OrganizePagesGrid.RefreshCards(restoreSel);
            UpdateOrganizeUiState();
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Rotate failed", ex.Message);
        }
    }

    private async void OrganizeMoveLeft_Click(object sender, RoutedEventArgs e) => await ShiftSelectedPagesAsync(-1);
    private async void OrganizeMoveRight_Click(object sender, RoutedEventArgs e) => await ShiftSelectedPagesAsync(+1);

    private async Task ShiftSelectedPagesAsync(int delta)
    {
        if (_vm is null || _vm.PageCount < 2) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAssemble, "Reordering pages is restricted by this PDF's security settings."))
            return;
        var selected = OrganizePagesGrid.GetSelectedPageIndices();
        if (selected.Count == 0) return;

        var order = Enumerable.Range(0, _vm.PageCount).ToList();
        var newSelection = new List<int>();

        if (delta < 0)
        {
            if (selected[0] == 0) return;
            foreach (var idx in selected)
            {
                (order[idx - 1], order[idx]) = (order[idx], order[idx - 1]);
                newSelection.Add(idx - 1);
            }
        }
        else
        {
            if (selected[^1] >= _vm.PageCount - 1) return;
            for (var k = selected.Count - 1; k >= 0; k--)
            {
                var idx = selected[k];
                (order[idx + 1], order[idx]) = (order[idx], order[idx + 1]);
                newSelection.Add(idx + 1);
            }
            newSelection.Sort();
        }

        try
        {
            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfPageOrganizeService.ReorderPagesAsync(src, dst, order, _vm.DocumentPassword));
            OrganizePagesGrid.RefreshCards(newSelection);
            UpdateOrganizeUiState();
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Move failed", ex.Message);
        }
    }

    private async void OrganizeReverse_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _vm.PageCount < 2) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAssemble, "Reordering pages is restricted by this PDF's security settings."))
            return;
        try
        {
            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfPageOrganizeService.ReversePagesAsync(src, dst, _vm.DocumentPassword));
            UpdateOrganizeUiState();
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Reverse order failed", ex.Message);
        }
    }

    private async void OrganizePagesGrid_DuplicateRequested(IReadOnlyList<int> pages) => await ExecuteDuplicatePagesAsync(pages);

    private async void OrganizeDuplicate_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteDuplicatePagesAsync(GetTargetOrganizePages(fallbackToAll: false));
    }

    private async Task ExecuteDuplicatePagesAsync(IReadOnlyList<int> pages)
    {
        if (_vm is null || pages.Count == 0) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAssemble, "Duplicating pages is restricted by this PDF's security settings."))
            return;
        try
        {
            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfPageOrganizeService.DuplicatePagesAsync(src, dst, pages, _vm.DocumentPassword));
            UpdateOrganizeUiState();
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Duplicate failed", ex.Message);
        }
    }

    private async void OrganizePagesGrid_DeleteRequested(IReadOnlyList<int> pages) => await ExecuteDeletePagesAsync(pages);

    private async void OrganizeDelete_Click(object sender, RoutedEventArgs e)
    {
        var selected = OrganizePagesGrid.GetSelectedPageIndices();
        if (selected.Count == 0)
        {
            await ShowInfoDialogAsync("No pages selected", "Select one or more pages to delete.");
            return;
        }
        await ExecuteDeletePagesAsync(selected);
    }

    private async Task ExecuteDeletePagesAsync(IReadOnlyList<int> pages)
    {
        if (_vm is null || XamlRoot is null || pages.Count == 0) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAssemble, "Deleting pages is restricted by this PDF's security settings."))
            return;
        if (pages.Count >= _vm.PageCount)
        {
            await ShowInfoDialogAsync("Cannot delete all pages", "A PDF must have at least one page remaining.");
            return;
        }

        var dlg = new ContentDialog
        {
            Title = pages.Count == 1 ? $"Delete page {pages[0] + 1}?" : $"Delete {pages.Count} selected pages?",
            Content = "You can undo this action before saving.",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfPageOrganizeService.DeletePagesAsync(src, dst, pages, _vm.DocumentPassword));
            UpdateOrganizeUiState();
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Delete failed", ex.Message);
        }
    }

    private async void OrganizePagesGrid_InsertBlankAtRequested(int insertIndex)
    {
        if (_vm is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAssemble, "Inserting pages is restricted by this PDF's security settings."))
            return;
        try
        {
            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfPageOrganizeService.InsertBlankPagesAsync(src, dst, insertIndex, count: 1, password: _vm.DocumentPassword));
            UpdateOrganizeUiState();
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Insert blank page failed", ex.Message);
        }
    }

    private async void OrganizeInsertBlank_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAssemble, "Inserting pages is restricted by this PDF's security settings."))
            return;

        var selected = OrganizePagesGrid.GetSelectedPageIndices();
        var defaultAfterIdx = selected.Count > 0 ? selected[^1] + 1 : _vm.PageCount;

        var posCombo = new ComboBox { Header = "Insert position", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        posCombo.Items.Add(selected.Count > 0 ? $"After page {selected[^1] + 1}" : "At the end");
        posCombo.Items.Add(selected.Count > 0 ? $"Before page {selected[0] + 1}" : "At the beginning");
        posCombo.Items.Add("At the beginning");
        posCombo.Items.Add("At the end");

        var paperCombo = new ComboBox { Header = "Paper style", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        paperCombo.Items.Add("Blank");
        paperCombo.Items.Add("Lined");
        paperCombo.Items.Add("Grid");
        paperCombo.Items.Add("Dotted");
        paperCombo.Items.Add("Graph");
        paperCombo.Items.Add("Isometric");
        paperCombo.Items.Add("Music staff");

        var sizeCombo = new ComboBox { Header = "Page size", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        sizeCombo.Items.Add("Match document page size");
        sizeCombo.Items.Add("Letter (8.5 × 11 in)");
        sizeCombo.Items.Add("A4 (210 × 297 mm)");
        sizeCombo.Items.Add("Legal (8.5 × 14 in)");
        sizeCombo.Items.Add("A3 (297 × 420 mm)");
        sizeCombo.Items.Add("A5 (148 × 210 mm)");

        var countBox = new NumberBox
        {
            Header = "Number of pages",
            Value = 1,
            Minimum = 1,
            Maximum = 50,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(posCombo);
        panel.Children.Add(paperCombo);
        panel.Children.Add(sizeCombo);
        panel.Children.Add(countBox);

        var dlg = new ContentDialog
        {
            Title = "Insert blank pages",
            Content = panel,
            PrimaryButtonText = "Insert",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var insertIndex = posCombo.SelectedIndex switch
        {
            0 => defaultAfterIdx,
            1 => selected.Count > 0 ? selected[0] : 0,
            2 => 0,
            _ => _vm.PageCount
        };
        var paperType = (BlankPaperType)Math.Clamp(paperCombo.SelectedIndex, 0, 6);
        PdfPaperSizePreset? customSize = sizeCombo.SelectedIndex switch
        {
            1 => PdfPaperSizePreset.Letter,
            2 => PdfPaperSizePreset.A4,
            3 => PdfPaperSizePreset.Legal,
            4 => PdfPaperSizePreset.A3,
            5 => PdfPaperSizePreset.A5,
            _ => null
        };
        var count = Math.Clamp((int)Math.Round(double.IsNaN(countBox.Value) ? 1 : countBox.Value), 1, 50);

        try
        {
            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfPageOrganizeService.InsertBlankPagesAsync(src, dst, insertIndex, count, paperType, customSize, password: _vm.DocumentPassword));
            UpdateOrganizeUiState();
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Insert blank pages failed", ex.Message);
        }
    }

    private async void OrganizeInsertPdf_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAssemble, "Inserting pages is restricted by this PDF's security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add(".pdf");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        var selected = OrganizePagesGrid.GetSelectedPageIndices();
        var posCombo = new ComboBox { Header = "Insert position", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        posCombo.Items.Add(selected.Count > 0 ? $"After page {selected[^1] + 1}" : "At the end");
        posCombo.Items.Add(selected.Count > 0 ? $"Before page {selected[0] + 1}" : "At the beginning");
        posCombo.Items.Add("At the beginning");
        posCombo.Items.Add("At the end");

        var rangeBox = new TextBox
        {
            Header = $"Pages from \"{file.Name}\" (leave blank for all)",
            PlaceholderText = "e.g. 1-3, 5"
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(posCombo);
        panel.Children.Add(rangeBox);

        var dlg = new ContentDialog
        {
            Title = "Insert pages from PDF",
            Content = panel,
            PrimaryButtonText = "Insert pages",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var insertIdx = posCombo.SelectedIndex switch
        {
            0 => selected.Count > 0 ? selected[^1] + 1 : _vm.PageCount,
            1 => selected.Count > 0 ? selected[0] : 0,
            2 => 0,
            _ => _vm.PageCount
        };

        try
        {
            IReadOnlyList<int>? subPages = null;
            if (!string.IsNullOrWhiteSpace(rangeBox.Text))
            {
                using var probe = await Core.Rendering.PdfiumDocumentSession.OpenAsync(file.Path);
                subPages = PdfPageOrganizeService.ParsePageRange(rangeBox.Text, probe.PageCount);
            }

            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfPageOrganizeService.InsertPagesFromPdfAsync(src, dst, file.Path, insertIdx, subPages, sourcePassword: _vm.DocumentPassword));
            UpdateOrganizeUiState();
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Insert PDF failed", ex.Message);
        }
    }

    private async void OrganizeReplacePages_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAssemble, "Replacing pages is restricted by this PDF's security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var selected = GetTargetOrganizePages(fallbackToAll: false);
        if (selected.Count == 0) return;

        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add(".pdf");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        try
        {
            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfPageOrganizeService.ReplacePagesFromPdfAsync(src, dst, selected, file.Path, sourcePassword: _vm.DocumentPassword));
            UpdateOrganizeUiState();
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Replace pages failed", ex.Message);
        }
    }

    private async void OrganizePagesGrid_ExtractRequested(IReadOnlyList<int> pages) => await ShowExtractDialogAsync(pages);

    private async void OrganizeExtract_Click(object sender, RoutedEventArgs e)
    {
        await ShowExtractDialogAsync(GetTargetOrganizePages(fallbackToAll: false));
    }

    private async Task ShowExtractDialogAsync(IReadOnlyList<int> initialPages)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanCopyOrExtract, "Extracting pages is restricted by this PDF's security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var rangeBox = new TextBox
        {
            Header = $"Pages to extract (1–{_vm.PageCount})",
            Text = FormatPagesExpression(initialPages),
            PlaceholderText = "e.g. 1, 3-5, odd, even"
        };
        var openAsTabCheck = new CheckBox
        {
            Content = "Open extracted pages in a new draft tab (instead of saving immediately)",
            IsChecked = true
        };
        var deleteFromSourceCheck = new CheckBox
        {
            Content = "Delete extracted pages from this document",
            IsChecked = false
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 350 };
        panel.Children.Add(rangeBox);
        panel.Children.Add(openAsTabCheck);
        panel.Children.Add(deleteFromSourceCheck);

        var dlg = new ContentDialog
        {
            Title = "Extract pages",
            Content = panel,
            PrimaryButtonText = "Extract",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            var indices = PdfPageOrganizeService.ParsePageRange(rangeBox.Text, _vm.PageCount);
            if (indices.Count == 0)
            {
                await ShowInfoDialogAsync("No pages specified", "Enter at least one valid page number or range.");
                return;
            }

            if (deleteFromSourceCheck.IsChecked == true && indices.Count >= _vm.PageCount)
            {
                await ShowInfoDialogAsync("Cannot delete all pages", "Uncheck 'Delete extracted pages' when extracting every page.");
                return;
            }

            var effectiveSrc = await _vm.PrepareCurrentPdfForExportAsync();
            var baseName = Path.GetFileNameWithoutExtension(_vm.DisplayTitle);

            if (openAsTabCheck.IsChecked == true)
            {
                var draftPath = Path.Combine(PdfCreatorService.DraftCacheDirectory, $"extract_{Guid.NewGuid():N}.pdf");
                await PdfPageOrganizeService.ExtractPagesAsync(effectiveSrc, draftPath, indices, _vm.DocumentPassword);
                OpenDraftRequested?.Invoke(draftPath, $"{baseName}_extracted.pdf");
            }
            else
            {
                var savePicker = new FileSavePicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = $"{baseName}_extracted"
                };
                savePicker.FileTypeChoices.Add("PDF Document", [".pdf"]);
                InitializeWithWindow.Initialize(savePicker, WindowNative.GetWindowHandle(window));
                var dest = await savePicker.PickSaveFileAsync();
                if (dest is null) return;

                await PdfPageOrganizeService.ExtractPagesAsync(effectiveSrc, dest.Path, indices, _vm.DocumentPassword);
                OpenFileRequested?.Invoke(dest.Path);
            }

            if (deleteFromSourceCheck.IsChecked == true)
            {
                await _vm.ApplyDocumentTransformAsync((src, dst) =>
                    PdfPageOrganizeService.DeletePagesAsync(src, dst, indices, _vm.DocumentPassword));
                UpdateOrganizeUiState();
            }
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Extract pages failed", ex.Message);
        }
    }

    private async void OrganizeSplit_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanCopyOrExtract, "Splitting or extracting pages is restricted by this PDF's security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        if (_vm.PageCount < 2)
        {
            await ShowInfoDialogAsync("Nothing to split", "This PDF only has 1 page.");
            return;
        }

        var modeCombo = new ComboBox { Header = "Split mode", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        modeCombo.Items.Add("Every N pages");
        modeCombo.Items.Add("Individual single-page PDFs");
        modeCombo.Items.Add("Custom page ranges (e.g. 1-2; 3-5; 6)");

        var everyNBox = new NumberBox
        {
            Header = "Pages per split PDF",
            Value = Math.Max(1, _vm.PageCount / 2),
            Minimum = 1,
            Maximum = Math.Max(1, _vm.PageCount - 1),
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
        };

        var rangesBox = new TextBox
        {
            Header = $"Custom ranges separated by semicolons (1–{_vm.PageCount})",
            PlaceholderText = $"e.g. 1-{Math.Max(1, _vm.PageCount / 2)}; {Math.Min(_vm.PageCount, Math.Max(1, _vm.PageCount / 2) + 1)}-{_vm.PageCount}",
            Visibility = Visibility.Collapsed
        };

        modeCombo.SelectionChanged += (_, _) =>
        {
            everyNBox.Visibility = modeCombo.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            rangesBox.Visibility = modeCombo.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 350 };
        panel.Children.Add(modeCombo);
        panel.Children.Add(everyNBox);
        panel.Children.Add(rangesBox);

        var dlg = new ContentDialog
        {
            Title = "Split PDF",
            Content = panel,
            PrimaryButtonText = "Choose output folder...",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var folderPicker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        folderPicker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(folderPicker, WindowNative.GetWindowHandle(window));
        var folder = await folderPicker.PickSingleFolderAsync();
        if (folder is null) return;

        try
        {
            var effectiveSrc = await _vm.PrepareCurrentPdfForExportAsync();
            var baseName = Path.GetFileNameWithoutExtension(_vm.DisplayTitle);
            IReadOnlyList<string> createdFiles;

            if (modeCombo.SelectedIndex == 1)
            {
                createdFiles = await PdfPageOrganizeService.SplitByEveryNPagesAsync(effectiveSrc, folder.Path, baseName, 1, _vm.DocumentPassword);
            }
            else if (modeCombo.SelectedIndex == 2)
            {
                var groups = PdfPageOrganizeService.ParseSplitGroups(rangesBox.Text, _vm.PageCount);
                if (groups.Count == 0)
                {
                    await ShowInfoDialogAsync("Invalid ranges", "Enter at least one valid page range (e.g. 1-2; 3-4).");
                    return;
                }
                createdFiles = await PdfPageOrganizeService.SplitByRangesAsync(effectiveSrc, folder.Path, baseName, groups, _vm.DocumentPassword);
            }
            else
            {
                var n = Math.Clamp((int)Math.Round(double.IsNaN(everyNBox.Value) ? 1 : everyNBox.Value), 1, _vm.PageCount);
                createdFiles = await PdfPageOrganizeService.SplitByEveryNPagesAsync(effectiveSrc, folder.Path, baseName, n, _vm.DocumentPassword);
            }

            var doneDlg = new ContentDialog
            {
                Title = "PDF split complete",
                Content = $"Created {createdFiles.Count} PDF {(createdFiles.Count == 1 ? "file" : "files")} in:\n{folder.Path}",
                PrimaryButtonText = "Open folder",
                CloseButtonText = "Done",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };
            if (await doneDlg.ShowAsync() == ContentDialogResult.Primary)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder.Path}\"") { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Split PDF failed", ex.Message);
        }
    }

    private async void OrganizeMerge_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAssemble, "Merging or assembling pages is restricted by this PDF's security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var currentEffective = await _vm.PrepareCurrentPdfForExportAsync();
        var queue = new List<(string Label, string FilePath, string? Password)>
        {
            ($"{_vm.DisplayTitle} (current document)", currentEffective, _vm.DocumentPassword)
        };

        while (true)
        {
            var listPanel = new StackPanel { Spacing = 6 };
            int moveUpIdx = -1;
            int moveDownIdx = -1;
            int removeIdx = -1;
            ContentDialog? activeDlg = null;

            for (var i = 0; i < queue.Count; i++)
            {
                var idx = i;
                var entry = queue[i];
                var row = new Grid { ColumnSpacing = 6, Padding = new Thickness(10, 7, 10, 7) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var textBlock = new TextBlock
                {
                    Text = $"{i + 1}. {entry.Label}",
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(textBlock, 0);
                row.Children.Add(textBlock);

                var upBtn = new Button { Width = 26, Height = 26, Padding = new Thickness(0), IsEnabled = i > 0, Content = new FontIcon { Glyph = "\uE70E", FontSize = 10 } };
                AutomationProperties.SetName(upBtn, $"Move {entry.Label} up");
                upBtn.Click += (_, _) => { moveUpIdx = idx; activeDlg?.Hide(); };
                Grid.SetColumn(upBtn, 1);
                row.Children.Add(upBtn);

                var downBtn = new Button { Width = 26, Height = 26, Padding = new Thickness(0), IsEnabled = i < queue.Count - 1, Content = new FontIcon { Glyph = "\uE70D", FontSize = 10 } };
                AutomationProperties.SetName(downBtn, $"Move {entry.Label} down");
                downBtn.Click += (_, _) => { moveDownIdx = idx; activeDlg?.Hide(); };
                Grid.SetColumn(downBtn, 2);
                row.Children.Add(downBtn);

                var delBtn = new Button { Width = 26, Height = 26, Padding = new Thickness(0), IsEnabled = queue.Count > 1, Content = new FontIcon { Glyph = "\uE74D", FontSize = 10 } };
                AutomationProperties.SetName(delBtn, $"Remove {entry.Label}");
                delBtn.Click += (_, _) => { removeIdx = idx; activeDlg?.Hide(); };
                Grid.SetColumn(delBtn, 3);
                row.Children.Add(delBtn);

                listPanel.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 128, 128, 128)),
                    Child = row
                });
            }

            var applyToCurrentCheck = new CheckBox
            {
                Content = "Replace current document in this tab (undoable)",
                IsChecked = true
            };

            var panel = new StackPanel { Spacing = 10, MinWidth = 420, MaxWidth = 480 };
            panel.Children.Add(new TextBlock
            {
                Text = "Add PDFs and arrange their order to combine them into a single document.",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.78
            });
            panel.Children.Add(new ScrollViewer { MaxHeight = 230, Content = listPanel });
            panel.Children.Add(applyToCurrentCheck);

            activeDlg = new ContentDialog
            {
                Title = $"Merge PDFs ({queue.Count} {(queue.Count == 1 ? "file" : "files")})",
                Content = panel,
                PrimaryButtonText = "Merge",
                IsPrimaryButtonEnabled = queue.Count >= 2,
                SecondaryButtonText = "Add PDFs...",
                CloseButtonText = "Cancel",
                DefaultButton = queue.Count >= 2 ? ContentDialogButton.Primary : ContentDialogButton.Secondary,
                XamlRoot = XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };

            var res = await activeDlg.ShowAsync();

            if (moveUpIdx > 0)
            {
                (queue[moveUpIdx - 1], queue[moveUpIdx]) = (queue[moveUpIdx], queue[moveUpIdx - 1]);
                continue;
            }
            if (moveDownIdx >= 0 && moveDownIdx < queue.Count - 1)
            {
                (queue[moveDownIdx + 1], queue[moveDownIdx]) = (queue[moveDownIdx], queue[moveDownIdx + 1]);
                continue;
            }
            if (removeIdx >= 0 && queue.Count > 1)
            {
                queue.RemoveAt(removeIdx);
                continue;
            }
            if (res == ContentDialogResult.Secondary)
            {
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                picker.FileTypeFilter.Add(".pdf");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
                var picked = await picker.PickMultipleFilesAsync();
                if (picked is not null)
                {
                    foreach (var f in picked)
                        queue.Add((f.Name, f.Path, null));
                }
                continue;
            }
            if (res != ContentDialogResult.Primary || queue.Count < 2)
                return;

            var sources = queue.Select(q => new PdfMergeSource(q.FilePath, q.Password)).ToList();
            try
            {
                if (applyToCurrentCheck.IsChecked == true)
                {
                    await _vm.ApplyDocumentTransformAsync((_, dst) =>
                        PdfPageOrganizeService.MergePdfsAsync(sources, dst));
                    UpdateOrganizeUiState();
                }
                else
                {
                    var mergedDraft = Path.Combine(PdfCreatorService.DraftCacheDirectory, $"merged_{Guid.NewGuid():N}.pdf");
                    await PdfPageOrganizeService.MergePdfsAsync(sources, mergedDraft);
                    OpenDraftRequested?.Invoke(mergedDraft, $"{Path.GetFileNameWithoutExtension(_vm.DisplayTitle)}_merged.pdf");
                }
            }
            catch (Exception ex)
            {
                await ShowInfoDialogAsync("Merge PDFs failed", ex.Message);
            }
            return;
        }
    }

    private async void OrganizeCrop_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanModify, "Cropping pages is restricted by this PDF's security settings."))
            return;
        var selected = OrganizePagesGrid.GetSelectedPageIndices();

        var unitCombo = new ComboBox { Header = "Unit", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        unitCombo.Items.Add("Inches (in)");
        unitCombo.Items.Add("Millimeters (mm)");
        unitCombo.Items.Add("Points (pt)");

        var topBox = new NumberBox { Header = "Top", Value = 0.5, Minimum = 0, Maximum = 500, SmallChange = 0.1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var bottomBox = new NumberBox { Header = "Bottom", Value = 0.5, Minimum = 0, Maximum = 500, SmallChange = 0.1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var leftBox = new NumberBox { Header = "Left", Value = 0.5, Minimum = 0, Maximum = 500, SmallChange = 0.1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var rightBox = new NumberBox { Header = "Right", Value = 0.5, Minimum = 0, Maximum = 500, SmallChange = 0.1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };

        var marginsGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        marginsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        marginsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        marginsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        marginsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(topBox, 0); Grid.SetColumn(topBox, 0);
        Grid.SetRow(bottomBox, 0); Grid.SetColumn(bottomBox, 1);
        Grid.SetRow(leftBox, 1); Grid.SetColumn(leftBox, 0);
        Grid.SetRow(rightBox, 1); Grid.SetColumn(rightBox, 1);
        marginsGrid.Children.Add(topBox); marginsGrid.Children.Add(bottomBox);
        marginsGrid.Children.Add(leftBox); marginsGrid.Children.Add(rightBox);

        var scopeBox = new TextBox
        {
            Header = $"Apply to pages (blank = all 1–{_vm.PageCount})",
            Text = selected.Count > 0 ? FormatPagesExpression(selected) : string.Empty,
            PlaceholderText = "All pages, or e.g. 1-3, 5"
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(unitCombo);
        panel.Children.Add(marginsGrid);
        panel.Children.Add(scopeBox);

        var dlg = new ContentDialog
        {
            Title = "Crop pages",
            Content = panel,
            PrimaryButtonText = "Apply crop",
            SecondaryButtonText = "Reset crop",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        var res = await dlg.ShowAsync();
        if (res is not (ContentDialogResult.Primary or ContentDialogResult.Secondary)) return;

        try
        {
            var targets = PdfPageOrganizeService.ParsePageRange(scopeBox.Text, _vm.PageCount);
            var isReset = res == ContentDialogResult.Secondary;

            var factor = unitCombo.SelectedIndex switch
            {
                0 => 72.0,          // inches -> pt
                1 => 72.0 / 25.4,   // mm -> pt
                _ => 1.0            // pt
            };

            double Val(NumberBox nb) => double.IsNaN(nb.Value) ? 0.0 : Math.Max(0.0, nb.Value) * factor;
            var margins = new PageCropMargins(Val(leftBox), Val(topBox), Val(rightBox), Val(bottomBox));

            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfPageOrganizeService.CropPagesAsync(src, dst, targets, margins, resetToFullMediaBox: isReset, password: _vm.DocumentPassword));
            UpdateOrganizeUiState();
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Crop pages failed", ex.Message);
        }
    }

    private async void OrganizeResize_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanModify, "Resizing pages is restricted by this PDF's security settings."))
            return;
        var selected = OrganizePagesGrid.GetSelectedPageIndices();

        var sizeCombo = new ComboBox { Header = "Target paper size", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        (string Label, PdfPaperSizePreset Preset)[] presets =
        [
            ("A4 (210 × 297 mm)", PdfPaperSizePreset.A4),
            ("Letter (8.5 × 11 in)", PdfPaperSizePreset.Letter),
            ("Legal (8.5 × 14 in)", PdfPaperSizePreset.Legal),
            ("A3 (297 × 420 mm)", PdfPaperSizePreset.A3),
            ("A5 (148 × 210 mm)", PdfPaperSizePreset.A5),
            ("Tabloid (11 × 17 in)", PdfPaperSizePreset.Tabloid),
            ("Folio (8.5 × 13 in)", PdfPaperSizePreset.Folio),
            ("B5 (176 × 250 mm)", PdfPaperSizePreset.B5)
        ];
        foreach (var p in presets) sizeCombo.Items.Add(p.Label);

        var orientCombo = new ComboBox { Header = "Orientation", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        orientCombo.Items.Add("Auto-match each page");
        orientCombo.Items.Add("Portrait");
        orientCombo.Items.Add("Landscape");

        var aspectCheck = new CheckBox { Content = "Preserve aspect ratio (fit & center)", IsChecked = true };
        var scopeBox = new TextBox
        {
            Header = $"Apply to pages (blank = all 1–{_vm.PageCount})",
            Text = selected.Count > 0 ? FormatPagesExpression(selected) : string.Empty,
            PlaceholderText = "All pages, or e.g. 1-3, 5"
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(sizeCombo);
        panel.Children.Add(orientCombo);
        panel.Children.Add(aspectCheck);
        panel.Children.Add(scopeBox);

        var dlg = new ContentDialog
        {
            Title = "Resize pages",
            Content = panel,
            PrimaryButtonText = "Resize",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            var targets = PdfPageOrganizeService.ParsePageRange(scopeBox.Text, _vm.PageCount);
            var preset = presets[Math.Clamp(sizeCombo.SelectedIndex, 0, presets.Length - 1)].Preset;
            var opts = new PageResizeOptions(
                preset,
                Landscape: orientCombo.SelectedIndex == 2,
                AutoMatchOrientation: orientCombo.SelectedIndex == 0,
                PreserveAspectRatio: aspectCheck.IsChecked == true);

            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfPageOrganizeService.ResizePagesAsync(src, dst, targets, opts, _vm.DocumentPassword));
            UpdateOrganizeUiState();
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Resize pages failed", ex.Message);
        }
    }

    private async void OrganizeCompress_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanModify, "Compressing or modifying this PDF is restricted by the document's security settings."))
            return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var levelCombo = new ComboBox { Header = "Compression preset", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 1 };
        levelCombo.Items.Add("Low — Lossless (keeps crisp text & vectors)");
        levelCombo.Items.Add("Medium — Balanced (good quality, smaller file)");
        levelCombo.Items.Add("High — Maximum compression (smallest size)");

        var applyInPlaceCheck = new CheckBox
        {
            Content = "Apply to current document in this tab (undoable)",
            IsChecked = true
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = $"Current size: {_vm.FileSizeDisplay}. WinPDF guarantees the output is never larger than the original.",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.78
        });
        panel.Children.Add(levelCombo);
        panel.Children.Add(applyInPlaceCheck);

        var dlg = new ContentDialog
        {
            Title = "Compress PDF",
            Content = panel,
            PrimaryButtonText = "Compress",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var level = (PdfCompressionLevel)Math.Clamp(levelCombo.SelectedIndex, 0, 2);

        try
        {
            PdfCompressionResult? result = null;
            if (applyInPlaceCheck.IsChecked == true)
            {
                await _vm.ApplyDocumentTransformAsync(async (src, dst) =>
                {
                    result = await PdfPageOrganizeService.CompressPdfAsync(src, dst, level, _vm.DocumentPassword);
                });
                UpdateOrganizeUiState();
            }
            else
            {
                var savePicker = new FileSavePicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = $"{Path.GetFileNameWithoutExtension(_vm.DisplayTitle)}_compressed"
                };
                savePicker.FileTypeChoices.Add("PDF Document", [".pdf"]);
                InitializeWithWindow.Initialize(savePicker, WindowNative.GetWindowHandle(window));
                var dest = await savePicker.PickSaveFileAsync();
                if (dest is null) return;

                var effectiveSrc = await _vm.PrepareCurrentPdfForExportAsync();
                result = await PdfPageOrganizeService.CompressPdfAsync(effectiveSrc, dest.Path, level, _vm.DocumentPassword);
            }

            if (result is not null)
            {
                var msg = result.SavedBytes > 0
                    ? $"Reduced size from {FormatBytes(result.OriginalBytes)} to {FormatBytes(result.CompressedBytes)} ({result.SavingsPercent:0.0}% smaller)."
                    : $"This PDF is already tightly optimized ({FormatBytes(result.OriginalBytes)}). Original quality preserved.";
                await ShowInfoDialogAsync("Compression complete", msg);
            }
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Compress PDF failed", ex.Message);
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }
}
