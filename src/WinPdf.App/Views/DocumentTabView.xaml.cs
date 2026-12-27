using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using WinPdf.App.Controls;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Services;

namespace WinPdf.App.Views;

public sealed partial class DocumentTabView : UserControl
{
    private DocumentTabViewModel? _vm;
    private bool _syncingSelection;
    private bool _syncingControls;
    private double _leftPaneWidth = 244.0;
    private PdfPrintService? _printService;
    private bool _isFullScreenChrome;
    private bool _appliedInitialZoom;
    private bool _isSmallToolbar;

    public DocumentTabView()
    {
        InitializeComponent();
        Loaded += DocumentTabView_Loaded;
        SystemEffectsService.PreferencesChanged += OnSystemPreferencesChanged;
        SystemEffectsService.AttachComboBox(ModeDropdownCombo);
        SystemEffectsService.AttachComboBox(NavSectionCombo);
    }

    public DocumentTabViewModel? ViewModel => _vm;

    public event Action<DocumentTabViewModel>? SaveRequested;
    public event Action<DocumentTabViewModel>? SaveAsRequested;
    public event Action<DocumentTabViewModel>? FlattenRequested;
    public event Action<DocumentTabViewModel>? DeleteDraftRequested;
    public event Action? ToggleFullScreenRequested;
    public event Action? StartSlideshowRequested;
    public event Action? OpenSettingsRequested;

    private void OnSystemPreferencesChanged()
    {
        DispatcherQueue.TryEnqueue(ApplySystemAnimationAndTheme);
    }

    private void ApplySystemAnimationAndTheme()
    {
        var durFast = SystemEffectsService.TransitionDuration(180);
        var durSlide = SystemEffectsService.TransitionDuration(200);

        LeftPaneOpacityTrans.Duration = durFast;
        LeftPaneSlideTrans.Duration = durSlide;
        RightPaneOpacityTrans.Duration = durFast;
        RightPaneSlideTrans.Duration = durSlide;
        SearchOpacityTrans.Duration = durFast;
        SearchSlideTrans.Duration = durSlide;

        ViewModeFlyoutRoot.RequestedTheme = SystemEffectsService.EffectiveTheme;
        SystemEffectsService.ApplyToFlyout(ViewModeFlyout);
        SystemEffectsService.ApplyToFlyout(MoreMenuFlyout);
        SystemEffectsService.ApplyToFlyout(ShapesFlyout);
        SystemEffectsService.ApplyToFloatingSurface(SearchBarBorder);
        SyncAnnotationToolUi();
    }

    private void TopToolbarBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var w = e.NewSize.Width;
        var collapseModes = w < 1080.0;
        var smallWindow = w < 780.0;
        var ultraCompact = w < 560.0;
        _isSmallToolbar = smallWindow;

        // 1. Segmented mode control -> compact dropdown when window narrows
        ModeSegmentedBar.Visibility = collapseModes ? Visibility.Collapsed : Visibility.Visible;
        ModeDropdownCombo.Visibility = collapseModes ? Visibility.Visible : Visibility.Collapsed;

        // 2. Move Search, Print, Inspector, Fit Width/Page into 3-dot overflow menu on small windows
        var rightInlineVis = smallWindow ? Visibility.Collapsed : Visibility.Visible;
        SearchToggle.Visibility = rightInlineVis;
        PrintToolbarBtn.Visibility = rightInlineVis;
        RightPaneToggle.Visibility = rightInlineVis;
        FitWidthBtn.Visibility = rightInlineVis;
        FitPageBtn.Visibility = rightInlineVis;

        // 3. Compact window (< 660px): icon-only View Mode while keeping full Page & Zoom controls intact!
        var compactControls = w < 660.0;
        ViewModeLabel.Visibility = compactControls ? Visibility.Collapsed : Visibility.Visible;
        ViewModeChevron.Visibility = compactControls ? Visibility.Collapsed : Visibility.Visible;
        ViewModeButton.Padding = compactControls ? new Thickness(7, 0, 7, 0) : new Thickness(8, 0, 8, 0);
        ModeDropdownCombo.Width = compactControls ? 96 : 104;
        SearchQueryBox.Width = ultraCompact ? 148 : 232;

        // 4. Keep PDF viewport roomy on narrow windows by clamping left pane width
        if (_vm is not null && _vm.IsLeftPaneOpen && w > 200 && w < 700)
        {
            var maxPane = Math.Max(160.0, Math.Round(w * 0.34));
            if (_leftPaneWidth > maxPane)
            {
                LeftPaneColumn.Width = new GridLength(maxPane);
            }
        }
        else if (_vm is not null && _vm.IsLeftPaneOpen && w >= 700)
        {
            LeftPaneColumn.Width = new GridLength(_leftPaneWidth);
        }
    }

    private void ModeDropdownCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || _vm is null || ModeDropdownCombo.SelectedIndex < 0) return;
        ApplyWorkspaceMode((AppWorkspaceMode)ModeDropdownCombo.SelectedIndex);
    }

    private void ComboBox_DropDownOpened(object sender, object e)
    {
        if (sender is ComboBox combo)
            SystemEffectsService.ApplyToComboBoxDropDown(combo);
    }

    private void OverflowSearch_Click(object sender, RoutedEventArgs e) => OpenAndFocusSearch();

    private void DocumentTabView_Loaded(object sender, RoutedEventArgs e)
    {
        ApplySystemAnimationAndTheme();
        if (_vm is not null)
        {
            Viewport.ResumeIfNeeded();
            if (!_appliedInitialZoom)
            {
                _appliedInitialZoom = true;
                var pref = AppSettingsStore.Current.DefaultZoom;
                if (pref == DefaultZoomPreference.FitWidth) Viewport.FitWidth();
                else if (pref == DefaultZoomPreference.FitPage) Viewport.FitPage();
                else if (pref == DefaultZoomPreference.Zoom125) Viewport.SetZoom(1.25f);
            }
        }
    }

    public void Attach(DocumentTabViewModel viewModel)
    {
        Detach();
        _vm = viewModel;
        _vm.PropertyChanged += OnViewModelPropertyChanged;

        ThumbnailsList.ItemsSource = _vm.Thumbnails;
        OutlineTree.ItemsSource = _vm.Bookmarks;
        UserBookmarksList.ItemsSource = _vm.UserBookmarks;
        AnnotationsList.ItemsSource = _vm.Annotations;
        SearchResultsList.ItemsSource = _vm.SearchMatches;

        _vm.Bookmarks.CollectionChanged += (_, _) => UpdateOutlineEmptyState();
        _vm.UserBookmarks.CollectionChanged += (_, _) => UpdateUserBookmarksEmptyState();
        _vm.Annotations.CollectionChanged += (_, _) => UpdateAnnotationsEmptyState();
        _vm.SearchMatches.CollectionChanged += (_, _) => UpdateSearchUi();

        UpdateDocumentInfoText();
        PageCountText.Text = $"/ {_vm.PageCount}";
        PageNumberBox.Text = _vm.CurrentPageNumber.ToString();
        ZoomInputBox.Text = _vm.ZoomPercentText;

        SyncViewModeFlyoutState();
        ApplyPaneVisibility();
        ApplySearchBarVisibility();
        UpdateOutlineEmptyState();
        UpdateUserBookmarksEmptyState();
        UpdateAnnotationsEmptyState();
        UpdateSearchUi();

        Viewport.CommentSpotClicked -= Viewport_CommentSpotClicked;
        Viewport.CommentSpotClicked += Viewport_CommentSpotClicked;
        Viewport.TextBoxSpotClicked -= Viewport_TextBoxSpotClicked;
        Viewport.TextBoxSpotClicked += Viewport_TextBoxSpotClicked;
        Viewport.SignatureSpotClicked -= Viewport_SignatureSpotClicked;
        Viewport.SignatureSpotClicked += Viewport_SignatureSpotClicked;
        SyncAnnotationToolUi();
        Viewport.Attach(_vm);
    }

    public void Detach()
    {
        SystemEffectsService.PreferencesChanged -= OnSystemPreferencesChanged;
        _printService?.Dispose();
        _printService = null;
        Viewport.CommentSpotClicked -= Viewport_CommentSpotClicked;
        Viewport.TextBoxSpotClicked -= Viewport_TextBoxSpotClicked;
        Viewport.SignatureSpotClicked -= Viewport_SignatureSpotClicked;

        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm = null;
        }
        Viewport.Detach();
    }

    public void Undo() => _vm?.UndoAnnotation();
    public void Redo() => _vm?.RedoAnnotation();

    public bool TryClearActiveTool()
    {
        if (_vm is null || _vm.ActiveAnnotationTool == AnnotationToolKind.None) return false;
        _vm.SelectAnnotationTool(AnnotationToolKind.None);
        SyncAnnotationToolUi();
        return true;
    }

    public void UpdateFullScreenIndicator(bool isFullScreen)
    {
        _isFullScreenChrome = isFullScreen;
        SyncViewModeFlyoutState();
    }

    public void OpenAndFocusSearch()
    {
        if (_vm is null) return;
        _vm.IsSearchOpen = true;
        ApplySearchBarVisibility();
        SearchQueryBox.Focus(FocusState.Programmatic);
        SearchQueryBox.SelectAll();
    }

    public void ZoomIn() => Viewport.StepZoom(0.2f);
    public void ZoomOut() => Viewport.StepZoom(-0.2f);
    public void ResetZoom() => Viewport.SetZoom(1.0f);

    public async Task PrintDocumentAsync(Window ownerWindow)
    {
        if (_vm is null) return;
        try
        {
            _printService?.Dispose();
            _printService = new PdfPrintService(ownerWindow, _vm.Session);
            await _printService.ShowPrintDialogAsync();
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Print failed", ex.Message);
        }
    }

    private void UpdateDocumentInfoText()
    {
        if (_vm is null) return;
        InfoFileName.Text = _vm.DisplayTitle;
        InfoPages.Text = _vm.PageCount.ToString();
        InfoSize.Text = _vm.FileSizeDisplay;
        InfoAuthor.Text = _vm.Session.Info.Author ?? "—";
        InfoAnnotCount.Text = _vm.Annotations.Count.ToString();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;

        switch (e.PropertyName)
        {
            case nameof(DocumentTabViewModel.DisplayTitle):
            case nameof(DocumentTabViewModel.IsUnsavedDraft):
                UpdateDocumentInfoText();
                break;
            case nameof(DocumentTabViewModel.CurrentPageNumber):
                if (PageNumberBox.FocusState == FocusState.Unfocused)
                    PageNumberBox.Text = _vm.CurrentPageNumber.ToString();
                SyncThumbnailSelection(_vm.CurrentPageNumber - 1);
                break;
            case nameof(DocumentTabViewModel.ZoomPercentText):
                if (ZoomInputBox.FocusState == FocusState.Unfocused)
                    ZoomInputBox.Text = _vm.ZoomPercentText;
                break;
            case nameof(DocumentTabViewModel.IsLeftPaneOpen):
            case nameof(DocumentTabViewModel.IsRightPaneOpen):
                ApplyPaneVisibility();
                break;
            case nameof(DocumentTabViewModel.IsSearchOpen):
                ApplySearchBarVisibility();
                break;
            case nameof(DocumentTabViewModel.SearchStatusText):
            case nameof(DocumentTabViewModel.ActiveSearchMatchIndex):
                UpdateSearchUi();
                break;
            case nameof(DocumentTabViewModel.LayoutMode):
            case nameof(DocumentTabViewModel.ReadingTheme):
            case nameof(DocumentTabViewModel.IsVerticalScrolling):
                SyncViewModeFlyoutState();
                break;
            case nameof(DocumentTabViewModel.ActiveAnnotationTool):
            case nameof(DocumentTabViewModel.ActiveAnnotationColorArgb):
            case nameof(DocumentTabViewModel.CanUndo):
            case nameof(DocumentTabViewModel.CanRedo):
                SyncAnnotationToolUi();
                break;
        }
    }

    private void ApplyPaneVisibility()
    {
        if (_vm is null) return;

        LeftPaneToggle.IsChecked = _vm.IsLeftPaneOpen;
        if (_vm.IsLeftPaneOpen)
        {
            LeftPaneColumn.Width = new GridLength(_leftPaneWidth);
            LeftPaneBorder.Visibility = Visibility.Visible;
            LeftPaneSplitter.Visibility = Visibility.Visible;
            LeftPaneBorder.Opacity = 1.0;
            LeftPaneBorder.Translation = Vector3.Zero;
        }
        else
        {
            LeftPaneBorder.Opacity = 0.0;
            LeftPaneBorder.Translation = new Vector3(-18, 0, 0);
            LeftPaneBorder.Visibility = Visibility.Collapsed;
            LeftPaneSplitter.Visibility = Visibility.Collapsed;
            LeftPaneColumn.Width = new GridLength(0);
        }

        RightPaneToggle.IsChecked = _vm.IsRightPaneOpen;
        if (_vm.IsRightPaneOpen)
        {
            RightPaneColumn.Width = new GridLength(268);
            RightPaneBorder.Visibility = Visibility.Visible;
            RightPaneBorder.Opacity = 1.0;
            RightPaneBorder.Translation = Vector3.Zero;
        }
        else
        {
            RightPaneBorder.Opacity = 0.0;
            RightPaneBorder.Translation = new Vector3(18, 0, 0);
            RightPaneBorder.Visibility = Visibility.Collapsed;
            RightPaneColumn.Width = new GridLength(0);
        }
    }

    private void LeftPaneSplitter_DragDelta(double delta)
    {
        if (_vm is null || !_vm.IsLeftPaneOpen) return;
        _leftPaneWidth = Math.Clamp(_leftPaneWidth + delta, 180.0, 520.0);
        LeftPaneColumn.Width = new GridLength(_leftPaneWidth);
    }

    private void LeftPaneBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var w = e.NewSize.Width;
        var showButtons = w >= 360.0;
        NavButtonsBar.Visibility = showButtons ? Visibility.Visible : Visibility.Collapsed;
        NavSectionCombo.Visibility = showButtons ? Visibility.Collapsed : Visibility.Visible;

        // Auto-scale thumbnails smoothly so they never clip or leave wasted side margins
        if (_vm is not null && w >= 120)
        {
            foreach (var thumb in _vm.Thumbnails)
            {
                thumb.UpdateForPaneWidth(w);
            }
        }
    }

    private void NavSectionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && btn.Tag is string tag)
        {
            SwitchLeftSection(Enum.Parse<LeftPaneSection>(tag));
        }
    }

    private void ApplySearchBarVisibility()
    {
        if (_vm is null) return;
        var open = _vm.IsSearchOpen;
        if (open)
            SystemEffectsService.ApplyToFloatingSurface(SearchBarBorder);
        SearchToggle.IsChecked = open;
        SearchBarBorder.IsHitTestVisible = open;
        SearchBarBorder.Opacity = open ? 1.0 : 0.0;
        SearchBarBorder.Translation = open ? Vector3.Zero : new Vector3(0, -16, 0);
    }

    private void ViewModeFlyout_Opening(object sender, object e)
    {
        // Sync theme & Mica/Acrylic backdrop immediately so flyout never lags
        ViewModeFlyoutRoot.RequestedTheme = SystemEffectsService.EffectiveTheme;
        SystemEffectsService.ApplyToFlyout(ViewModeFlyout);
        SyncViewModeFlyoutState();
    }

    private void SyncViewModeFlyoutState()
    {
        if (_vm is null) return;
        _syncingControls = true;
        try
        {
            LayoutSingleBtn.IsChecked = _vm.LayoutMode == PageLayoutMode.Single;
            LayoutDoubleBtn.IsChecked = _vm.LayoutMode == PageLayoutMode.Double;
            LayoutCoverBtn.IsChecked = _vm.LayoutMode == PageLayoutMode.Cover;
            LayoutReflowBtn.IsChecked = _vm.LayoutMode == PageLayoutMode.Reflow;

            VerticalScrollToggle.IsOn = _vm.IsVerticalScrolling;

            var isDark = SystemEffectsService.EffectiveTheme == ElementTheme.Dark;
            var accent = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 120, 212));
            var subtle = new SolidColorBrush(isDark
                ? Windows.UI.Color.FromArgb(45, 255, 255, 255)
                : Windows.UI.Color.FromArgb(38, 0, 0, 0));

            SetSwatchSelected(ColorLightBtn, _vm.ReadingTheme == ReadingTheme.Light, accent, subtle);
            SetSwatchSelected(ColorDarkBtn, _vm.ReadingTheme == ReadingTheme.Dark, accent, subtle);
            SetSwatchSelected(ColorSepiaBtn, _vm.ReadingTheme == ReadingTheme.Sepia, accent, subtle);
            SetSwatchSelected(ColorCustomBtn, _vm.ReadingTheme == ReadingTheme.Custom, accent, subtle);
            CustomColorPanel.Visibility = _vm.ReadingTheme == ReadingTheme.Custom ? Visibility.Visible : Visibility.Collapsed;

            FullScreenMenuText.Text = _isFullScreenChrome ? "Exit Full Screen" : "Full Screen";
        }
        finally
        {
            _syncingControls = false;
        }
    }

    private static void SetSwatchSelected(Button btn, bool selected, Brush accent, Brush subtle)
    {
        btn.BorderBrush = selected ? accent : subtle;
        btn.BorderThickness = new Thickness(selected ? 2 : 1);
    }

    private void MoreMenu_Opening(object sender, object e)
    {
        SystemEffectsService.ApplyToFlyout(MoreMenuFlyout);
        if (_vm is null) return;

        var overflowVis = _isSmallToolbar ? Visibility.Visible : Visibility.Collapsed;
        OverflowSearchItem.Visibility = overflowVis;
        OverflowPrintItem.Visibility = overflowVis;
        OverflowInspectorItem.Visibility = overflowVis;
        OverflowFitWidthItem.Visibility = overflowVis;
        OverflowFitPageItem.Visibility = overflowVis;
        OverflowSeparator.Visibility = overflowVis;

        DeleteDraftMenuItem.Visibility = _vm.IsUnsavedDraft ? Visibility.Visible : Visibility.Collapsed;
        OpenLocationMenuItem.IsEnabled = !_vm.IsUnsavedDraft && File.Exists(_vm.ActiveFilePath);
    }

    private void UpdateOutlineEmptyState()
    {
        var hasOutline = _vm is not null && _vm.Bookmarks.Count > 0;
        NoOutlineText.Visibility = hasOutline ? Visibility.Collapsed : Visibility.Visible;
        OutlineTree.Visibility = hasOutline ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateUserBookmarksEmptyState()
    {
        var hasUser = _vm is not null && _vm.UserBookmarks.Count > 0;
        NoUserBookmarksText.Visibility = hasUser ? Visibility.Collapsed : Visibility.Visible;
        UserBookmarksList.Visibility = hasUser ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateAnnotationsEmptyState()
    {
        var count = _vm?.Annotations.Count ?? 0;
        InfoAnnotCount.Text = count.ToString();
        NoAnnotationsText.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AnnotationsList.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSearchUi()
    {
        if (_vm is null) return;
        SearchStatusText.Text = _vm.SearchStatusText;
        var hasMatches = _vm.SearchMatches.Count > 0;
        SearchResultsSection.Visibility = hasMatches ? Visibility.Visible : Visibility.Collapsed;
        SearchResultsHeader.Text = $"Search results ({_vm.SearchMatches.Count})";

        if (hasMatches && _vm.ActiveSearchMatchIndex >= 0 && _vm.ActiveSearchMatchIndex < _vm.SearchMatches.Count)
        {
            _syncingSelection = true;
            SearchResultsList.SelectedIndex = _vm.ActiveSearchMatchIndex;
            SearchResultsList.ScrollIntoView(_vm.SearchMatches[_vm.ActiveSearchMatchIndex]);
            _syncingSelection = false;
        }
    }

    private void SyncThumbnailSelection(int zeroBasedIndex)
    {
        if (_vm is null || zeroBasedIndex < 0 || zeroBasedIndex >= _vm.Thumbnails.Count) return;
        if (ThumbnailsList.SelectedIndex == zeroBasedIndex) return;
        _syncingSelection = true;
        ThumbnailsList.SelectedIndex = zeroBasedIndex;
        ThumbnailsList.ScrollIntoView(_vm.Thumbnails[zeroBasedIndex]);
        _syncingSelection = false;
    }

    private void ThumbnailsList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var item = args.Item as PageThumbnailItem;
        if (args.ItemContainer.ContentTemplateRoot is not FrameworkElement root) return;
        if (root.FindName("ThumbImage") is not Image img) return;

        if (args.InRecycleQueue)
        {
            img.Source = null;
            return;
        }

        if (args.Phase == 0)
        {
            img.Source = null;
            args.RegisterUpdateCallback(LoadThumbnailAsync);
            args.Handled = true;
        }

        async void LoadThumbnailAsync(ListViewBase s, ContainerContentChangingEventArgs e)
        {
            var vm = _vm;
            if (vm is null || item is null || e.InRecycleQueue) return;

            try
            {
                // Render crisp thumbnail sized cleanly for current pane width
                var renderW = Math.Clamp((int)Math.Round(item.ThumbnailWidth * 1.5), 180, 480);
                using var bmp = await vm.Session.RenderPageAsync(item.PageIndex, renderW, ReadingTheme.Light, 0);
                if (e.InRecycleQueue || _vm != vm) return;

                var wb = new WriteableBitmap(bmp.PixelWidth, bmp.PixelHeight);
                using (var stream = wb.PixelBuffer.AsStream())
                {
                    stream.Write(bmp.Pixels);
                }
                wb.Invalidate();
                img.Source = wb;
            }
            catch
            {
            }
        }
    }

    private void ThumbnailsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection || _vm is null) return;
        if (ThumbnailsList.SelectedItem is PageThumbnailItem item)
        {
            _vm.NavigateToPage(item.PageIndex + 1);
        }
    }

    private void NavSectionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || NavSectionCombo.SelectedIndex < 0) return;
        SwitchLeftSection((LeftPaneSection)NavSectionCombo.SelectedIndex);
    }

    private void SwitchLeftSection(LeftPaneSection section)
    {
        if (_vm is null) return;
        _vm.LeftSection = section;
        _vm.IsLeftPaneOpen = true;
        if (NavSectionCombo.SelectedIndex != (int)section)
            NavSectionCombo.SelectedIndex = (int)section;

        NavPagesBtn.IsChecked = section == LeftPaneSection.Thumbnails;
        NavOutlineBtn.IsChecked = section == LeftPaneSection.Outline;
        NavBookmarksBtn.IsChecked = section == LeftPaneSection.Bookmarks;
        NavAnnotationsBtn.IsChecked = section == LeftPaneSection.Annotations;

        ThumbnailsList.Visibility = section == LeftPaneSection.Thumbnails ? Visibility.Visible : Visibility.Collapsed;
        OutlinePane.Visibility = section == LeftPaneSection.Outline ? Visibility.Visible : Visibility.Collapsed;
        BookmarksPane.Visibility = section == LeftPaneSection.Bookmarks ? Visibility.Visible : Visibility.Collapsed;
        AnnotationsPane.Visibility = section == LeftPaneSection.Annotations ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OutlineTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (_vm is null) return;
        if (args.InvokedItem is PdfBookmarkNode node && node.PageIndex is int pageIdx)
        {
            _vm.NavigateToPage(pageIdx + 1);
        }
    }

    private async void AddBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;

        var box = new TextBox { Text = $"Page {_vm.CurrentPageNumber}", PlaceholderText = "Bookmark title" };
        box.SelectAll();

        var dialog = new ContentDialog
        {
            Title = "Add bookmark",
            Content = box,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            _vm.AddCurrentPageBookmark(box.Text);
        }
    }

    private void UserBookmarksList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_vm is null) return;
        if (e.ClickedItem is UserBookmarkEntry entry)
            _vm.NavigateToPage(entry.PageIndex + 1);
    }

    private void RemoveUserBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button btn || btn.Tag is not string id) return;
        _vm.RemoveUserBookmark(id);
    }

    private void AnnotationsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null) return;
        if (AnnotationsList.SelectedItem is PdfAnnotationSummary annot)
            _vm.FocusAnnotation(annot);
    }

    private void SearchResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection || _vm is null) return;
        if (SearchResultsList.SelectedItem is SearchMatch match)
            _vm.FocusSearchMatch(match);
    }

    private void LeftPaneToggle_Click(object sender, RoutedEventArgs e) => _vm?.ToggleLeftPane();
    private void RightPaneToggle_Click(object sender, RoutedEventArgs e) => _vm?.ToggleRightPane();

    private void SearchToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.ToggleSearch();
        if (_vm.IsSearchOpen)
        {
            SearchQueryBox.Focus(FocusState.Programmatic);
            SearchQueryBox.SelectAll();
        }
    }

    private void CloseSearch_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.IsSearchOpen = false;
        _vm.ClearSearch();
        ApplySearchBarVisibility();
    }

    private void ModeSegment_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingControls || _vm is null) return;
        if (sender is ToggleButton btn && btn.Tag is string tag)
        {
            ApplyWorkspaceMode(Enum.Parse<AppWorkspaceMode>(tag));
        }
    }

    private void ApplyWorkspaceMode(AppWorkspaceMode mode)
    {
        if (_vm is null) return;
        _vm.ActiveMode = mode;

        _syncingControls = true;
        ModeReadBtn.IsChecked = mode == AppWorkspaceMode.Read;
        ModeAnnotateBtn.IsChecked = mode == AppWorkspaceMode.Annotate;
        ModeEditBtn.IsChecked = mode == AppWorkspaceMode.Edit;
        ModeConvertBtn.IsChecked = mode == AppWorkspaceMode.Convert;
        ModeOrganizeBtn.IsChecked = mode == AppWorkspaceMode.Organize;

        if (ModeDropdownCombo.SelectedIndex != (int)mode)
            ModeDropdownCombo.SelectedIndex = (int)mode;
        _syncingControls = false;

        var isAnnotOrEdit = mode is AppWorkspaceMode.Annotate or AppWorkspaceMode.Edit;
        AnnotationToolbarBorder.Visibility = isAnnotOrEdit ? Visibility.Visible : Visibility.Collapsed;
        AnnotationInspectorSection.Visibility = isAnnotOrEdit ? Visibility.Visible : Visibility.Collapsed;

        if (!isAnnotOrEdit)
        {
            _vm.SelectAnnotationTool(AnnotationToolKind.None);
        }

        UpdateModeContextCopy(mode);
        SyncAnnotationToolUi();

        if (mode != AppWorkspaceMode.Read) _vm.IsRightPaneOpen = true;
    }

    private void UpdateModeContextCopy(AppWorkspaceMode mode)
    {
        if (_vm is null) return;
        (ModeContextTitle.Text, ModeContextDescription.Text) = mode switch
        {
            AppWorkspaceMode.Read => ("Read mode", "Pinch or Ctrl+Scroll to zoom, drag to pan, Ctrl+F to search."),
            AppWorkspaceMode.Annotate => ("Annotate mode", GetActiveToolHint()),
            AppWorkspaceMode.Edit => ("Edit & forms mode", _vm.FormFields.Count > 0
                ? $"{_vm.FormFields.Count} interactive form field(s) detected. Edit fields directly on the page, add text boxes, or flatten."
                : "Click Text box or Sign to edit page content, or flatten annotations permanently into the PDF."),
            AppWorkspaceMode.Convert => ("Convert & OCR mode (M4)", "Offline Office/image conversion and Windows OCR unlock in Milestone 4."),
            AppWorkspaceMode.Organize => ("Organize mode (M3)", "Merge, split, rotate, delete, reorder & compress unlock in Milestone 3."),
            _ => ("Read mode", string.Empty)
        };
    }

    private string GetActiveToolHint() => (_vm?.ActiveAnnotationTool ?? AnnotationToolKind.None) switch
    {
        AnnotationToolKind.Highlight => "Drag across text or a region to highlight.",
        AnnotationToolKind.Underline => "Drag horizontally to underline text.",
        AnnotationToolKind.Strikethrough => "Drag horizontally to strike through text.",
        AnnotationToolKind.Ink => "Draw freehand with mouse, touch, or stylus.",
        AnnotationToolKind.Eraser => "Click or drag over annotations to erase them.",
        AnnotationToolKind.TextBox => "Click anywhere on a page to insert a text box.",
        AnnotationToolKind.StickyNote => "Click anywhere on a page to pin a sticky note comment.",
        AnnotationToolKind.Rectangle => "Drag on a page to draw a rectangle.",
        AnnotationToolKind.Ellipse => "Drag on a page to draw an ellipse.",
        AnnotationToolKind.Line => "Drag on a page to draw a straight line.",
        AnnotationToolKind.Arrow => "Drag on a page to draw an arrow.",
        AnnotationToolKind.Signature => _vm?.PendingSignature is not null
            ? $"Click anywhere on a page to place \"{_vm.PendingSignature.Name}\"."
            : "Draw or choose a signature, then click a page to place it.",
        _ => "Pick a markup, ink, shape, text box, or signature tool from the bar above."
    };

    private void SyncAnnotationToolUi()
    {
        if (_vm is null) return;
        _syncingControls = true;
        try
        {
            var t = _vm.ActiveAnnotationTool;
            ToolHandBtn.IsChecked = t == AnnotationToolKind.None;
            ToolHighlightBtn.IsChecked = t == AnnotationToolKind.Highlight;
            ToolUnderlineBtn.IsChecked = t == AnnotationToolKind.Underline;
            ToolStrikeBtn.IsChecked = t == AnnotationToolKind.Strikethrough;
            ToolInkBtn.IsChecked = t == AnnotationToolKind.Ink;
            ToolEraserBtn.IsChecked = t == AnnotationToolKind.Eraser;
            ToolTextBoxBtn.IsChecked = t == AnnotationToolKind.TextBox;
            ToolStickyNoteBtn.IsChecked = t == AnnotationToolKind.StickyNote;
            ToolSignatureBtn.IsChecked = t == AnnotationToolKind.Signature;
            PlaceCommentToggle.IsChecked = t == AnnotationToolKind.StickyNote;

            (ToolShapesLabel.Text, ToolShapesIcon.Glyph) = t switch
            {
                AnnotationToolKind.Rectangle => ("Rect", "\uF158"),
                AnnotationToolKind.Ellipse => ("Ellipse", "\uEA3A"),
                AnnotationToolKind.Line => ("Line", "\uE94E"),
                AnnotationToolKind.Arrow => ("Arrow", "\uE72A"),
                _ => ("Shape", "\uF158")
            };

            UndoAnnotBtn.IsEnabled = _vm.CanUndo;
            RedoAnnotBtn.IsEnabled = _vm.CanRedo;

            SigPickerBtnText.Text = _vm.PendingSignature is not null
                ? $"Signature: {_vm.PendingSignature.Name}"
                : "Draw or pick signature...";

            var isDark = SystemEffectsService.EffectiveTheme == ElementTheme.Dark;
            var accent = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 120, 212));
            var subtle = new SolidColorBrush(isDark
                ? Windows.UI.Color.FromArgb(65, 255, 255, 255)
                : Windows.UI.Color.FromArgb(50, 0, 0, 0));

            Button[] swatches = [SwatchYellow, SwatchGreen, SwatchCyan, SwatchPink, SwatchRed, SwatchBlue, SwatchBlack];
            foreach (var btn in swatches)
            {
                if (btn.Tag is string hex && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb))
                {
                    SetSwatchSelected(btn, _vm.ActiveAnnotationColorArgb == argb, accent, subtle);
                }
            }

            if (_vm.ActiveMode is AppWorkspaceMode.Annotate or AppWorkspaceMode.Edit)
                UpdateModeContextCopy(_vm.ActiveMode);
        }
        finally
        {
            _syncingControls = false;
        }
    }

    private void AnnotationToolBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingControls || _vm is null) return;
        if (sender is ToggleButton btn && btn.Tag is string tag)
        {
            var tool = Enum.Parse<AnnotationToolKind>(tag);
            // Clicking an already-active tool toggles back to Select/Pan
            if (tool != AnnotationToolKind.None && _vm.ActiveAnnotationTool == tool && btn.IsChecked == false)
                _vm.SelectAnnotationTool(AnnotationToolKind.None);
            else
                _vm.SelectAnnotationTool(tool);
            SyncAnnotationToolUi();
        }
    }

    private void ShapesFlyout_Opening(object sender, object e)
    {
        SystemEffectsService.ApplyToFlyout(ShapesFlyout);
    }

    private void ShapeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not MenuFlyoutItem item || item.Tag is not string tag) return;
        _vm.SelectAnnotationTool(Enum.Parse<AnnotationToolKind>(tag));
        SyncAnnotationToolUi();
    }

    private async void ToolSignatureBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingControls || _vm is null) return;
        if (_vm.ActiveAnnotationTool == AnnotationToolKind.Signature && ToolSignatureBtn.IsChecked == false)
        {
            _vm.SelectAnnotationTool(AnnotationToolKind.None);
            SyncAnnotationToolUi();
            return;
        }

        if (_vm.PendingSignature is null)
        {
            var picked = await OpenSignaturePadAsync();
            if (!picked)
            {
                SyncAnnotationToolUi();
                return;
            }
        }

        _vm.SelectAnnotationTool(AnnotationToolKind.Signature);
        SyncAnnotationToolUi();
    }

    private async void OpenSignaturePad_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (await OpenSignaturePadAsync())
        {
            _vm.SelectAnnotationTool(AnnotationToolKind.Signature);
            SyncAnnotationToolUi();
        }
    }

    private async Task<bool> OpenSignaturePadAsync()
    {
        if (_vm is null || XamlRoot is null) return false;
        var dlg = new SignaturePadDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && dlg.ResultSignature is not null)
        {
            _vm.PendingSignature = dlg.ResultSignature;
            SyncAnnotationToolUi();
            return true;
        }
        return false;
    }

    private void AnnotColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button btn || btn.Tag is not string hex) return;
        if (uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb))
        {
            _vm.ActiveAnnotationColorArgb = argb;
            SyncAnnotationToolUi();
        }
    }

    private void AnnotStrokeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (StrokeWidthLabel is not null) StrokeWidthLabel.Text = $"{e.NewValue:0.0} pt";
        if (_vm is not null) _vm.ActiveStrokeWidth = e.NewValue;
    }

    private void AnnotOpacitySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (OpacityLabel is not null) OpacityLabel.Text = $"{Math.Round(e.NewValue)}%";
        if (_vm is not null) _vm.ActiveAnnotationOpacity = e.NewValue / 100.0;
    }

    private void AnnotFontSizeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (FontSizeLabel is not null) FontSizeLabel.Text = $"{Math.Round(e.NewValue)} pt";
        if (_vm is not null) _vm.ActiveFontSize = e.NewValue;
    }

    private void SigWidthSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (SigSizeLabel is not null) SigSizeLabel.Text = $"{Math.Round(e.NewValue)}%";
        if (_vm is not null) _vm.SignatureWidthFraction = e.NewValue / 100.0;
    }

    private void UndoAnnot_Click(object sender, RoutedEventArgs e) => _vm?.UndoAnnotation();
    private void RedoAnnot_Click(object sender, RoutedEventArgs e) => _vm?.RedoAnnotation();
    private void SavePdf_Click(object sender, RoutedEventArgs e) { if (_vm is not null) SaveRequested?.Invoke(_vm); }
    private void FlattenPdf_Click(object sender, RoutedEventArgs e) { if (_vm is not null) FlattenRequested?.Invoke(_vm); }

    private void PrevPage_Click(object sender, RoutedEventArgs e) => _vm?.PreviousPage();
    private void NextPage_Click(object sender, RoutedEventArgs e) => _vm?.NextPage();

    private void PageNumberBox_GotFocus(object sender, RoutedEventArgs e) => PageNumberBox.SelectAll();

    private void CommitPageNumber()
    {
        if (_vm is null) return;
        if (int.TryParse(PageNumberBox.Text, out var page))
            _vm.NavigateToPage(page);
        PageNumberBox.Text = _vm.CurrentPageNumber.ToString();
    }

    private void PageNumberBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            CommitPageNumber();
            Viewport.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
    }

    private void PageNumberBox_LostFocus(object sender, RoutedEventArgs e) => CommitPageNumber();

    private void ZoomInputBox_GotFocus(object sender, RoutedEventArgs e) => ZoomInputBox.SelectAll();

    private void CommitZoomInput(bool transferFocus)
    {
        if (_vm is null) return;
        var raw = ZoomInputBox.Text.Trim().TrimEnd('%').Trim();
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
        {
            var clampedPct = Math.Clamp(pct, 25.0, 500.0);
            var targetZoom = (float)(clampedPct / 100.0);
            // Update ViewModel & textbox immediately BEFORE async ScrollViewer.ChangeView completes!
            _vm.ZoomFactor = targetZoom;
            ZoomInputBox.Text = $"{Math.Round(clampedPct)}%";
            Viewport.SetZoom(targetZoom);
        }
        else
        {
            ZoomInputBox.Text = _vm.ZoomPercentText;
        }

        if (transferFocus)
        {
            Viewport.Focus(FocusState.Programmatic);
        }
    }

    private void ZoomInputBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            CommitZoomInput(transferFocus: true);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape && _vm is not null)
        {
            ZoomInputBox.Text = _vm.ZoomPercentText;
            Viewport.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
    }

    private void ZoomInputBox_LostFocus(object sender, RoutedEventArgs e) => CommitZoomInput(transferFocus: false);

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Viewport.StepZoom(-0.2f);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Viewport.StepZoom(0.2f);
    private void FitWidth_Click(object sender, RoutedEventArgs e) => Viewport.FitWidth();
    private void FitPage_Click(object sender, RoutedEventArgs e) => Viewport.FitPage();
    private void Rotate_Click(object sender, RoutedEventArgs e) => _vm?.RotateClockwise();

    private void LayoutModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not ToggleButton btn || btn.Tag is not string tag) return;
        _vm.LayoutMode = Enum.Parse<PageLayoutMode>(tag);
        SyncViewModeFlyoutState();
    }

    private void VerticalScrollToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingControls || _vm is null) return;
        _vm.IsVerticalScrolling = VerticalScrollToggle.IsOn;
    }

    private void ColorModeLight_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.ReadingTheme = ReadingTheme.Light;
        SyncViewModeFlyoutState();
    }

    private void ColorModeDark_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.ReadingTheme = ReadingTheme.Dark;
        SyncViewModeFlyoutState();
    }

    private void ColorModeSepia_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.ReadingTheme = ReadingTheme.Sepia;
        SyncViewModeFlyoutState();
    }

    private void ColorModeCustom_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.ReadingTheme = ReadingTheme.Custom;
        SyncViewModeFlyoutState();
    }

    private void CustomPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button btn || btn.Tag is not string tag) return;
        var parts = tag.Split(',');
        if (parts.Length == 2 &&
            uint.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bg) &&
            uint.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var fg))
        {
            _vm.CustomColorPalette = new ReadingColorPalette(bg, fg);
            _vm.ReadingTheme = ReadingTheme.Custom;
            SyncViewModeFlyoutState();
        }
    }

    private void FullScreen_Click(object sender, RoutedEventArgs e)
    {
        ViewModeFlyout.Hide();
        ToggleFullScreenRequested?.Invoke();
    }

    private void Slideshow_Click(object sender, RoutedEventArgs e)
    {
        ViewModeFlyout.Hide();
        StartSlideshowRequested?.Invoke();
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke();

    private void PlaceCommentToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.SelectAnnotationTool(PlaceCommentToggle.IsChecked == true
            ? AnnotationToolKind.StickyNote
            : AnnotationToolKind.None);
        SyncAnnotationToolUi();
    }

    private async void AddCommentDialog_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var pageIdx = Math.Clamp(_vm.CurrentPageNumber - 1, 0, Math.Max(0, _vm.PageCount - 1));
        await PromptAndAddCommentAsync(pageIdx, new PdfNormalizedRect(0.84, 0.12, 0.035, 0.035));
    }

    private async void Viewport_CommentSpotClicked(int pageIndex, PdfNormalizedRect rect)
    {
        await PromptAndAddCommentAsync(pageIndex, rect);
        if (_vm is not null && _vm.ActiveMode == AppWorkspaceMode.Read)
        {
            _vm.SelectAnnotationTool(AnnotationToolKind.None);
            SyncAnnotationToolUi();
        }
    }

    private async void Viewport_TextBoxSpotClicked(int pageIndex, PdfNormalizedRect rect)
    {
        if (_vm is null || XamlRoot is null) return;
        var input = new TextBox
        {
            Header = $"Text box on page {pageIndex + 1}",
            PlaceholderText = "Enter text to place on page...",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 96
        };

        var dlg = new ContentDialog
        {
            Title = "Add text box",
            Content = input,
            PrimaryButtonText = "Place text",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(input.Text))
        {
            _vm.AddTextBox(pageIndex, rect, input.Text);
        }
    }

    private async void Viewport_SignatureSpotClicked(int pageIndex, double normX, double normY)
    {
        if (_vm is null) return;
        if (_vm.PendingSignature is null)
        {
            if (!await OpenSignaturePadAsync()) return;
        }

        if (_vm.PendingSignature is not null)
        {
            _vm.PlaceSignature(pageIndex, normX, normY, _vm.PendingSignature);
        }
    }

    private async Task PromptAndAddCommentAsync(int pageIndex, PdfNormalizedRect rect)
    {
        if (_vm is null || XamlRoot is null) return;
        var input = new TextBox
        {
            Header = $"Comment on page {pageIndex + 1}",
            PlaceholderText = "Type your note...",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 96
        };

        var dlg = new ContentDialog
        {
            Title = "Add comment",
            Content = input,
            PrimaryButtonText = "Add",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(input.Text))
        {
            _vm.AddComment(pageIndex, rect, input.Text);
        }
    }

    private void SaveAs_Click(object sender, RoutedEventArgs e) { if (_vm is not null) SaveAsRequested?.Invoke(_vm); }
    private void DeleteDraft_Click(object sender, RoutedEventArgs e) { if (_vm is not null) DeleteDraftRequested?.Invoke(_vm); }

    private void Print_Click(object sender, RoutedEventArgs e)
    {
        var window = App.FindWindowForContent(this);
        if (window is not null) _ = PrintDocumentAsync(window);
    }

    private async void Share_Click(object sender, RoutedEventArgs e)
    {
        var window = App.FindWindowForContent(this);
        if (_vm is null || window is null) return;
        try
        {
            await WindowsShareService.ShareFileAsync(window, _vm.ActiveFilePath, _vm.DisplayTitle);
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Share unavailable", ex.Message);
        }
    }

    private void OpenFileLocation_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _vm.IsUnsavedDraft || !File.Exists(_vm.ActiveFilePath)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_vm.ActiveFilePath}\"") { UseShellExecute = true });
    }

    private void ShowInspector_Click(object sender, RoutedEventArgs e) { if (_vm is not null) _vm.IsRightPaneOpen = true; }

    private async Task ShowInfoDialogAsync(string title, string message)
    {
        if (XamlRoot is null) return;
        var dlg = new ContentDialog { Title = title, Content = message, CloseButtonText = "OK", XamlRoot = XamlRoot };
        await dlg.ShowAsync();
    }

    private void SearchQueryBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_vm is null) return;
        if (e.Key == VirtualKey.Enter)
        {
            if (string.Equals(_vm.SearchQuery, SearchQueryBox.Text, StringComparison.Ordinal) && _vm.SearchMatches.Count > 0)
                _vm.NextSearchMatch();
            else
            {
                _vm.SearchQuery = SearchQueryBox.Text;
                _ = _vm.ExecuteSearchAsync();
            }
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            CloseSearch_Click(sender, e);
            e.Handled = true;
        }
    }

    private void SearchOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.SearchMatchCase = MatchCaseToggle.IsChecked == true;
        _vm.SearchMatchWholeWord = WholeWordToggle.IsChecked == true;
        _vm.SearchQuery = SearchQueryBox.Text;
        if (!string.IsNullOrWhiteSpace(_vm.SearchQuery))
            _ = _vm.ExecuteSearchAsync();
    }

    private void PrevMatch_Click(object sender, RoutedEventArgs e) => _vm?.PreviousSearchMatch();
    private void NextMatch_Click(object sender, RoutedEventArgs e) => _vm?.NextSearchMatch();
}
