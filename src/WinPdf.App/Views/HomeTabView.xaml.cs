using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.Core.Services;

namespace WinPdf.App.Views;

public sealed partial class HomeTabView : UserControl
{
    private HomeTabViewModel? _viewModel;

    public HomeTabView()
    {
        InitializeComponent();
    }

    public event Action? OpenFileRequested;
    public event Action? CreatePdfRequested;
    public event Action<BatchToolKind>? BatchToolRequested;
    public event Action? FillFormRequested;
    public event Action? OrganizePagesRequested;
    public event Action? ConvertOcrRequested;
    public event Action? OpenSettingsRequested;
    public event Action<string>? OpenPathRequested;
    public event Action<string>? RecoverEntryRequested;
    public event Action? RecoverAllRequested;
    public event Action<string>? DiscardRecoveryEntryRequested;
    public event Action? DiscardAllRecoveryRequested;

    public void Attach(HomeTabViewModel viewModel)
    {
        _viewModel = viewModel;
        RecentListView.ItemsSource = viewModel.RecentFiles;
        RecentGridView.ItemsSource = viewModel.RecentFiles;
        RecoveryListView.ItemsSource = viewModel.RecoverableEntries;
        viewModel.RecentFiles.CollectionChanged += (_, _) => UpdateHistoryUi();
        viewModel.RecoverableEntries.CollectionChanged += (_, _) => UpdateRecoveryUi();
        UpdateHistoryUi();
        UpdateRecoveryUi();
        UpdateDefaultPdfBanner();
        Loaded += (_, _) => UpdateDefaultPdfBanner();
        RightTapped += HomeTabView_RightTapped;
    }

    private bool _defaultPdfBannerDismissed;

    public void UpdateDefaultPdfBanner()
    {
        if (DefaultPdfBanner is null) return;
        DefaultPdfBanner.Visibility = !_defaultPdfBannerDismissed && !DefaultAppService.IsDefaultPdfViewer()
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SetDefaultPdfBanner_Click(object sender, RoutedEventArgs e)
    {
        DefaultAppService.ShowDefaultPdfDialog();
        UpdateDefaultPdfBanner();
    }

    private void DismissDefaultPdfBanner_Click(object sender, RoutedEventArgs e)
    {
        _defaultPdfBannerDismissed = true;
        DefaultPdfBanner.Visibility = Visibility.Collapsed;
    }

    private void HomeTabView_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        if (e.Handled) return;
        var mf = ContextMenuBuilder.BuildHomeBackgroundMenu(
            openPdf: () => OpenFileRequested?.Invoke(),
            createPdf: () => CreatePdfRequested?.Invoke(),
            openBatch: () => BatchToolRequested?.Invoke(BatchToolKind.MergePdf),
            clearRecent: () => _viewModel?.ClearRecent(),
            openSettings: () => OpenSettingsRequested?.Invoke());
        mf.ShowAt(this, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(this) });
        e.Handled = true;
    }

    private void RecentItem_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string path) return;
        var mf = ContextMenuBuilder.BuildRecentFileMenu(
            open: () => OpenPathRequested?.Invoke(path),
            openInNewWindow: () => _ = App.OpenInNewWindowAsync(path),
            showInExplorer: () =>
            {
                if (File.Exists(path))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            },
            copyPath: () =>
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(path);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            },
            remove: () => _viewModel?.RemoveRecent(path));
        mf.ShowAt(fe, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(fe) });
        e.Handled = true;
    }

    private void RecoveryItem_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string id) return;
        var mf = ContextMenuBuilder.BuildRecoveryItemMenu(
            recover: () => RecoverEntryRequested?.Invoke(id),
            discard: () => DiscardRecoveryEntryRequested?.Invoke(id));
        mf.ShowAt(fe, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(fe) });
        e.Handled = true;
    }

    private void UpdateRecoveryUi()
    {
        var count = _viewModel?.RecoverableEntries.Count ?? 0;
        RecoveryCardBorder.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RecoveryHeaderText.Text = count == 1
            ? "1 unsaved file available to recover"
            : $"{count} unsaved files available to recover";
    }

    private void UpdateHistoryUi()
    {
        var count = _viewModel?.RecentFiles.Count ?? 0;
        var empty = count == 0;
        var isGrid = _viewModel?.HistoryViewMode == HistoryViewMode.Grid;

        ListViewToggle.IsChecked = !isGrid;
        GridViewToggle.IsChecked = isGrid;
        ClearHistoryBtn.IsEnabled = !empty;

        EmptyRecentPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        RecentListView.Visibility = !empty && !isGrid ? Visibility.Visible : Visibility.Collapsed;
        RecentGridView.Visibility = !empty && isGrid ? Visibility.Visible : Visibility.Collapsed;
        RecentCountBadge.Text = count == 1 ? "1 file" : $"{count} files";
    }

    private void OpenPdfButton_Click(object sender, RoutedEventArgs e) => OpenFileRequested?.Invoke();

    private void HomeScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var w = e.NewSize.Width;
        var narrow = w < 720.0;
        var compactHero = w < 580.0;

        var padX = compactHero ? 16.0 : 28.0;
        HomeScroll.Padding = new Thickness(0);
        HomeContainerGrid.Margin = compactHero ? new Thickness(16, 20, 16, 32) : new Thickness(28, 32, 28, 44);
        HomeContainerGrid.Width = Math.Clamp(w - padX * 2, 280.0, 920.0);
        HeroEmblemGrid.Visibility = compactHero ? Visibility.Collapsed : Visibility.Visible;

        if (narrow)
        {
            RightWorkspaceColumn.Width = new GridLength(0);
            WorkspaceColumnsGrid.ColumnSpacing = 0;
            Grid.SetRow(SideWorkspacePanel, 1);
            Grid.SetColumn(SideWorkspacePanel, 0);

            // Switch quick batch tools grid from 3x2 to 2x3 cleanly on narrow windows
            BatchQuickCol3.Width = new GridLength(0);
            Grid.SetRow(QuickPdfToImageBtn, 1);
            Grid.SetColumn(QuickPdfToImageBtn, 0);
            Grid.SetRow(QuickMergePdfBtn, 1);
            Grid.SetColumn(QuickMergePdfBtn, 1);
            Grid.SetRow(QuickSplitPdfBtn, 2);
            Grid.SetColumn(QuickSplitPdfBtn, 0);
            Grid.SetRow(QuickCompressPdfBtn, 2);
            Grid.SetColumn(QuickCompressPdfBtn, 1);
        }
        else
        {
            RightWorkspaceColumn.Width = new GridLength(1, GridUnitType.Star);
            WorkspaceColumnsGrid.ColumnSpacing = 20;
            Grid.SetRow(SideWorkspacePanel, 0);
            Grid.SetColumn(SideWorkspacePanel, 1);

            BatchQuickCol3.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(QuickPdfToImageBtn, 0);
            Grid.SetColumn(QuickPdfToImageBtn, 2);
            Grid.SetRow(QuickMergePdfBtn, 1);
            Grid.SetColumn(QuickMergePdfBtn, 0);
            Grid.SetRow(QuickSplitPdfBtn, 1);
            Grid.SetColumn(QuickSplitPdfBtn, 1);
            Grid.SetRow(QuickCompressPdfBtn, 1);
            Grid.SetColumn(QuickCompressPdfBtn, 2);
        }
    }

    private void CreatePdfButton_Click(object sender, RoutedEventArgs e) => CreatePdfRequested?.Invoke();

    private void BatchToolsButton_Click(object sender, RoutedEventArgs e) => BatchToolRequested?.Invoke(BatchToolKind.WordToPdf);

    private void QuickBatchTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe &&
            fe.Tag is string tag &&
            Enum.TryParse<BatchToolKind>(tag, out var tool))
        {
            BatchToolRequested?.Invoke(tool);
        }
    }

    private void FillFormButton_Click(object sender, RoutedEventArgs e) => FillFormRequested?.Invoke();

    private void OrganizePagesButton_Click(object sender, RoutedEventArgs e) => OrganizePagesRequested?.Invoke();

    private void ConvertOcrButton_Click(object sender, RoutedEventArgs e) => ConvertOcrRequested?.Invoke();

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke();

    private void RecentListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is RecentFileEntry entry)
        {
            OpenPathRequested?.Invoke(entry.FilePath);
        }
    }

    private void ListViewToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null) return;
        _viewModel.HistoryViewMode = HistoryViewMode.List;
        UpdateHistoryUi();
    }

    private void GridViewToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null) return;
        _viewModel.HistoryViewMode = HistoryViewMode.Grid;
        UpdateHistoryUi();
    }

    private void RemoveRecentItem_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not Button btn || btn.Tag is not string path) return;
        _viewModel.RemoveRecent(path);
    }

    private void RecoverSingleItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string recoveryId)
            RecoverEntryRequested?.Invoke(recoveryId);
    }

    private void DiscardSingleRecoveryItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string recoveryId)
            DiscardRecoveryEntryRequested?.Invoke(recoveryId);
    }

    private void RecoverAllBtn_Click(object sender, RoutedEventArgs e) => RecoverAllRequested?.Invoke();
    private void DiscardAllRecoveryBtn_Click(object sender, RoutedEventArgs e) => DiscardAllRecoveryRequested?.Invoke();

    private async void ClearHistoryBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || _viewModel.RecentFiles.Count == 0 || XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            Title = "Clear recent history?",
            Content = "This clears the list of recent documents in WinPDF. Your PDF files on disk will not be deleted.",
            PrimaryButtonText = "Clear history",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            _viewModel.ClearRecent();
        }
    }
}
