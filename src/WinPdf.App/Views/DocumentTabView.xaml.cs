using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using Windows.System;
using WinPdf.App.Controls;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;
using WinRT.Interop;

namespace WinPdf.App.Views;

public sealed partial class DocumentTabView : UserControl
{
    private DocumentTabViewModel? _vm;
    private bool _formBannerDismissed;
    private bool _pendingFocusFormOnLoad;
    private bool _syncingSelection;
    private bool _syncingControls;
    private double _leftPaneWidth = Math.Clamp(AppSettingsStore.Current.NavigationPaneWidth, 180.0, 520.0);
    private PdfPrintService? _printService;
    private bool _isFullScreenChrome;
    private bool _appliedInitialZoom;
    private bool _isSmallToolbar;
    private XamlRoot? _subscribedXamlRoot;
    private double _lastRasterizationScale;
    private long _thumbRefreshEpoch;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _saveFeedbackTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _thumbRefreshTimer;

    public DocumentTabView()
    {
        InitializeComponent();
        Loaded += DocumentTabView_Loaded;
        Unloaded += DocumentTabView_Unloaded;
        SystemEffectsService.PreferencesChanged += OnSystemPreferencesChanged;
        SystemEffectsService.AttachComboBox(ModeDropdownCombo);
        SystemEffectsService.AttachComboBox(NavSectionCombo);
        SystemEffectsService.AttachComboBox(OcrLanguageCombo);

        _saveFeedbackTimer = DispatcherQueue.CreateTimer();
        _saveFeedbackTimer.Interval = TimeSpan.FromMilliseconds(1800);
        _saveFeedbackTimer.IsRepeating = false;
        _saveFeedbackTimer.Tick += (_, _) => ResetSaveFeedbackUi();

        _thumbRefreshTimer = DispatcherQueue.CreateTimer();
        _thumbRefreshTimer.Interval = TimeSpan.FromMilliseconds(140);
        _thumbRefreshTimer.IsRepeating = false;
        _thumbRefreshTimer.Tick += (_, _) => _ = RefreshRealizedThumbnailsAsync();
    }

    public DocumentTabViewModel? ViewModel => _vm;
    public double NavigationPaneWidth => _leftPaneWidth;

    public void PersistNavigationPaneWidth()
    {
        var clamped = Math.Clamp(_leftPaneWidth, 180.0, 520.0);
        if (Math.Abs(AppSettingsStore.Current.NavigationPaneWidth - clamped) >= 0.5)
        {
            AppSettingsStore.Current.NavigationPaneWidth = clamped;
            AppSettingsStore.Save();
        }
    }

    public event Action<DocumentTabViewModel>? SaveRequested;
    public event Action<DocumentTabViewModel>? SaveAsRequested;
    public event Action<DocumentTabViewModel>? FlattenRequested;
    public event Action<DocumentTabViewModel>? DeleteDraftRequested;
    public event Action? ToggleFullScreenRequested;
    public event Action? StartSlideshowRequested;
    public event Action? OpenSettingsRequested;
    public event Action? LayoutConstraintsChanged;

    /// <summary>
    /// Computes the minimum window width so that when the Document Inspector is open,
    /// the PDF viewport still fits at least a 25%-zoomed page beside the open pane(s).
    /// </summary>
    public int GetRequiredMinimumWindowWidth()
    {
        const int baseToolbarMin = 560;
        if (_vm is null) return baseToolbarMin;

        // 25% zoom of 820px base page = 205px + viewport margins (~55px) = 260px
        const int pdfAt25PercentMin = 260;
        var rightW = _vm.IsRightPaneOpen ? (int)Math.Round(_isSmallToolbar ? 238.0 : 276.0) : 0;
        var leftW = _vm.IsLeftPaneOpen ? (int)Math.Round(Math.Min(_leftPaneWidth, 180.0)) : 0;

        if (!_vm.IsRightPaneOpen)
            return baseToolbarMin;

        return Math.Max(baseToolbarMin, pdfAt25PercentMin + rightW + leftW + 16);
    }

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
        OrganizePopupOpacityTrans.Duration = durFast;
        OrganizePopupSlideTrans.Duration = durSlide;

        ViewModeFlyoutRoot.RequestedTheme = SystemEffectsService.EffectiveTheme;
        SystemEffectsService.ApplyToFlyout(ViewModeFlyout);
        SystemEffectsService.ApplyToFlyout(MoreMenuFlyout);
        SystemEffectsService.ApplyToFlyout(ShapesFlyout);
        SystemEffectsService.ApplyToFlyout(StampFlyout);
        SystemEffectsService.ApplyToFlyout(AnnotateOverflowFlyout);
        SystemEffectsService.ApplyToFlyout(FormMarksFlyout);
        SystemEffectsService.ApplyToFlyout(InsertElementsFlyout);
        SystemEffectsService.ApplyToFlyout(ProtectFlyout);
        SystemEffectsService.ApplyToFlyout(EditOverflowFlyout);
        SystemEffectsService.ApplyToFlyout(OrganizeInsertFlyout);
        SystemEffectsService.ApplyToFlyout(OrganizeOverflowFlyout);
        SystemEffectsService.ApplyToFlyout(ConvertOverflowFlyout);
        SystemEffectsService.ApplyToFlyout(CustomColorFlyout);
        SystemEffectsService.ApplyToFloatingSurface(SearchBarBorder);
        SystemEffectsService.ApplyToFloatingSurface(OrganizeSelectionPopup);
        SystemEffectsService.ApplyToFloatingSurface(FormDetectedBanner);
        SystemEffectsService.ApplyToFloatingSurface(OcrHintBanner);
        SyncAnnotationToolUi();
    }

    private void SubToolbarBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var w = e.NewSize.Width;

        // 1. Annotate toolbar responsive overflow
        var narrowAnnotate = w < 720.0;
        var compactLabels = w < 640.0;
        AnnotateSecondaryGroup.Visibility = narrowAnnotate ? Visibility.Collapsed : Visibility.Visible;
        AnnotateOverflowBtn.Visibility = narrowAnnotate ? Visibility.Visible : Visibility.Collapsed;
        ToolShapesLabel.Visibility = compactLabels ? Visibility.Collapsed : Visibility.Visible;
        StampBtnLabel.Visibility = w < 800.0 ? Visibility.Collapsed : Visibility.Visible;

        // 2. Edit toolbar responsive overflow: keep full text on Link/Insert/Redact/Protect whenever visible,
        // and fold cleanly into overflow before anything can ever get cropped
        var narrowEdit = w < 890.0;
        var compactEditLabels = w < 640.0;
        EditSecondaryGroup.Visibility = narrowEdit ? Visibility.Collapsed : Visibility.Visible;
        EditOverflowBtn.Visibility = narrowEdit ? Visibility.Visible : Visibility.Collapsed;

        var labelVis = compactEditLabels ? Visibility.Collapsed : Visibility.Visible;
        EditAddTextLabel.Visibility = labelVis;
        EditAddImageLabel.Visibility = labelVis;
        FormMarksLabel.Visibility = labelVis;
        EditSignLabel.Visibility = labelVis;

        EditLinkLabel.Visibility = Visibility.Visible;
        EditInsertLabel.Visibility = Visibility.Visible;
        EditRedactLabel.Visibility = Visibility.Visible;
        EditProtectLabel.Visibility = Visibility.Visible;

        // 3. Organize toolbar responsive overflow
        var narrowOrganize = w < 940.0;
        var compactOrgLabels = w < 660.0;
        OrganizeSecondaryGroup.Visibility = narrowOrganize ? Visibility.Collapsed : Visibility.Visible;
        OrganizeOverflowBtn.Visibility = narrowOrganize ? Visibility.Visible : Visibility.Collapsed;
        var orgLabelVis = compactOrgLabels ? Visibility.Collapsed : Visibility.Visible;
        OrgRotateLeftLabel.Visibility = orgLabelVis;
        OrgRotateRightLabel.Visibility = orgLabelVis;
        OrgInsertLabel.Visibility = orgLabelVis;
        OrgDuplicateLabel.Visibility = orgLabelVis;
        OrgDeleteLabel.Visibility = orgLabelVis;

        // 4. Convert toolbar responsive overflow
        var narrowConvert = w < 920.0;
        var compactConvLabels = w < 660.0;
        ConvertSecondaryGroup.Visibility = narrowConvert ? Visibility.Collapsed : Visibility.Visible;
        ConvertOverflowBtn.Visibility = narrowConvert ? Visibility.Visible : Visibility.Collapsed;
        var convLabelVis = compactConvLabels ? Visibility.Collapsed : Visibility.Visible;
        ConvWordLabel.Visibility = convLabelVis;
        ConvExcelLabel.Visibility = convLabelVis;
        ConvPptLabel.Visibility = convLabelVis;
        ConvImagesLabel.Visibility = convLabelVis;
        ConvTextLabel.Visibility = convLabelVis;

        // 5. Shared Save button label hides cleanly on very small windows
        SubToolbarSaveLabel.Visibility = w < 600.0 ? Visibility.Collapsed : Visibility.Visible;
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
        ModeDropdownCombo.Width = 112;
        SearchQueryBox.Width = ultraCompact ? 148 : 232;
        UpdateSecurityBadgeLayout(w);

        // 4. Auto-hide nav panel when in Edit/Annotate mode on small windows so minimum window size stays small
        if (_vm is not null && w > 200 && w < 960.0 &&
            (_vm.ActiveMode is AppWorkspaceMode.Annotate or AppWorkspaceMode.Edit) &&
            _vm.IsLeftPaneOpen)
        {
            _vm.IsLeftPaneOpen = false;
        }
        else if (_vm is not null && _vm.IsLeftPaneOpen && w > 200 && w < 700)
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
        SubscribeToXamlRoot();
        var scale = DisplayScaleHelper.GetScaleForElement(this);
        if (Math.Abs(scale - _lastRasterizationScale) > 0.01)
        {
            _lastRasterizationScale = scale;
            _ = RefreshRealizedThumbnailsAsync();
            LayoutConstraintsChanged?.Invoke();
        }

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

    private void DocumentTabView_Unloaded(object sender, RoutedEventArgs e)
    {
        UnsubscribeFromXamlRoot();
        _thumbRefreshTimer.Stop();
    }

    private void SubscribeToXamlRoot()
    {
        if (ReferenceEquals(_subscribedXamlRoot, XamlRoot)) return;
        UnsubscribeFromXamlRoot();
        if (XamlRoot is not null)
        {
            _subscribedXamlRoot = XamlRoot;
            _subscribedXamlRoot.Changed += XamlRoot_Changed;
        }
    }

    private void UnsubscribeFromXamlRoot()
    {
        if (_subscribedXamlRoot is not null)
        {
            _subscribedXamlRoot.Changed -= XamlRoot_Changed;
            _subscribedXamlRoot = null;
        }
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        var newScale = DisplayScaleMath.NormalizeScale(sender.RasterizationScale);
        if (Math.Abs(newScale - _lastRasterizationScale) > 0.01)
        {
            _lastRasterizationScale = newScale;
            LayoutConstraintsChanged?.Invoke();
            _ = RefreshRealizedThumbnailsAsync();
        }
    }

    public void Attach(DocumentTabViewModel viewModel)
    {
        Detach();
        SystemEffectsService.PreferencesChanged += OnSystemPreferencesChanged;
        _vm = viewModel;
        _formBannerDismissed = false;
        _pendingFocusFormOnLoad = false;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.SavedSuccessfully += OnViewModelSavedSuccessfully;
        _vm.FormFieldsLoaded += OnViewModelFormFieldsLoaded;

        ThumbnailsList.ItemsSource = _vm.Thumbnails;
        OutlineTree.ItemsSource = _vm.Bookmarks;
        UserBookmarksList.ItemsSource = _vm.UserBookmarks;
        AnnotationsList.ItemsSource = _vm.Annotations;
        SearchResultsList.ItemsSource = _vm.SearchMatches;

        _vm.Bookmarks.CollectionChanged += (_, _) => UpdateOutlineEmptyState();
        _vm.UserBookmarks.CollectionChanged += (_, _) => UpdateUserBookmarksEmptyState();
        _vm.Annotations.CollectionChanged += (_, _) => UpdateAnnotationsEmptyState();
        _vm.SearchMatches.CollectionChanged += (_, _) => UpdateSearchUi();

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
        UpdateFormUiState();
        UpdateSecurityBadge();
        ApplyPermissionUiState();

        Viewport.CommentSpotClicked -= Viewport_CommentSpotClicked;
        Viewport.CommentSpotClicked += Viewport_CommentSpotClicked;
        Viewport.TextBoxSpotClicked -= Viewport_TextBoxSpotClicked;
        Viewport.TextBoxSpotClicked += Viewport_TextBoxSpotClicked;
        Viewport.AddTextSpotClicked -= Viewport_AddTextSpotClicked;
        Viewport.AddTextSpotClicked += Viewport_AddTextSpotClicked;
        Viewport.ExistingTextLineClicked -= Viewport_ExistingTextLineClicked;
        Viewport.ExistingTextLineClicked += Viewport_ExistingTextLineClicked;
        Viewport.ImageRectDragged -= Viewport_ImageRectDragged;
        Viewport.ImageRectDragged += Viewport_ImageRectDragged;
        Viewport.LinkRectDragged -= Viewport_LinkRectDragged;
        Viewport.LinkRectDragged += Viewport_LinkRectDragged;
        Viewport.StampSpotClicked -= Viewport_StampSpotClicked;
        Viewport.StampSpotClicked += Viewport_StampSpotClicked;
        Viewport.FormMarkSpotClicked -= Viewport_FormMarkSpotClicked;
        Viewport.FormMarkSpotClicked += Viewport_FormMarkSpotClicked;
        Viewport.SignatureSpotClicked -= Viewport_SignatureSpotClicked;
        Viewport.SignatureSpotClicked += Viewport_SignatureSpotClicked;
        Viewport.AttachmentSpotClicked -= Viewport_AttachmentSpotClicked;
        Viewport.AttachmentSpotClicked += Viewport_AttachmentSpotClicked;
        Viewport.AnnotationDoubleClicked -= Viewport_AnnotationDoubleClicked;
        Viewport.AnnotationDoubleClicked += Viewport_AnnotationDoubleClicked;
        Viewport.LinkActivated -= Viewport_LinkActivated;
        Viewport.LinkActivated += Viewport_LinkActivated;
        Viewport.StickyNoteActivated -= Viewport_StickyNoteActivated;
        Viewport.StickyNoteActivated += Viewport_StickyNoteActivated;
        Viewport.AttachmentPinClicked -= Viewport_AttachmentPinClicked;
        Viewport.AttachmentPinClicked += Viewport_AttachmentPinClicked;
        Viewport.AttachmentPinMoved -= Viewport_AttachmentPinMoved;
        Viewport.AttachmentPinMoved += Viewport_AttachmentPinMoved;
        Viewport.AttachmentPinDeleteRequested -= Viewport_AttachmentPinDeleteRequested;
        Viewport.AttachmentPinDeleteRequested += Viewport_AttachmentPinDeleteRequested;
        Viewport.PageContextMenuRequested -= Viewport_PageContextMenuRequested;
        Viewport.PageContextMenuRequested += Viewport_PageContextMenuRequested;
        Viewport.TextSelectionContextMenuRequested -= Viewport_TextSelectionContextMenuRequested;
        Viewport.TextSelectionContextMenuRequested += Viewport_TextSelectionContextMenuRequested;
        Viewport.TextSelectionContextMenuDismissRequested -= Viewport_TextSelectionContextMenuDismissRequested;
        Viewport.TextSelectionContextMenuDismissRequested += Viewport_TextSelectionContextMenuDismissRequested;
        Viewport.AnnotationContextMenuRequested -= Viewport_AnnotationContextMenuRequested;
        Viewport.AnnotationContextMenuRequested += Viewport_AnnotationContextMenuRequested;
        Viewport.CopyRestricted -= Viewport_CopyRestricted;
        Viewport.CopyRestricted += Viewport_CopyRestricted;
        Viewport.SuspectTextEncodingCopied -= Viewport_SuspectTextEncodingCopied;
        Viewport.SuspectTextEncodingCopied += Viewport_SuspectTextEncodingCopied;
        SyncAnnotationToolUi();
        WireOrganizeEvents();
        OrganizePagesGrid.Attach(_vm);
        Viewport.Attach(_vm);
        _vm.Sleeping -= OnViewModelSleeping;
        _vm.Sleeping += OnViewModelSleeping;
        _vm.WokeUp -= OnViewModelWokeUp;
        _vm.WokeUp += OnViewModelWokeUp;
        _vm.WakeFailed -= OnViewModelWakeFailed;
        _vm.WakeFailed += OnViewModelWakeFailed;
        _vm.SessionCrashed -= OnViewModelSessionCrashed;
        _vm.SessionCrashed += OnViewModelSessionCrashed;
    }

    private void OnViewModelSleeping()
    {
        if (_vm is null) return;
        _thumbRefreshTimer.Stop();
        _vm.SavedScrollState = Viewport.CaptureScrollState();
        Viewport.ReleaseAllBitmaps();
    }

    private void OnViewModelWokeUp()
    {
        if (_vm is null) return;
        Viewport.ResumeIfNeeded();
        if (_vm.SavedScrollState is { } saved)
            Viewport.RestoreScrollState(saved);
        _thumbRefreshTimer.Start();
    }

    private void OnViewModelWakeFailed(string message)
    {
        _ = DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var dlg = new ContentDialog
                {
                    Title = "Could not wake tab",
                    Content = message,
                    CloseButtonText = "OK",
                    XamlRoot = this.XamlRoot
                };
                await dlg.ShowAsync();
            }
            catch { }
        });
    }

    private void OnViewModelSessionCrashed(string reason)
    {
        if (_vm is null) return;
        _ = DispatcherQueue.TryEnqueue(async () =>
        {
            if (_vm is null) return;
            _thumbRefreshTimer.Stop();
            _vm.SavedScrollState = Viewport.CaptureScrollState();
            Viewport.ReleaseAllBitmaps();

            try
            {
                var dlg = new ContentDialog
                {
                    Title = "This tab stopped unexpectedly",
                    Content = $"The isolated PDF worker for '{_vm.DisplayTitle}' crashed ({reason}). The rest of WinPDF is unaffected.",
                    PrimaryButtonText = "Reload tab",
                    CloseButtonText = "Close later",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot
                };
                var result = await dlg.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    await _vm.ReloadAfterCrashAsync();
                }
            }
            catch { }
        });
    }

    public void ApplyPowerMode()
    {
        Viewport.ApplyPowerMode();
        if (Services.PowerEfficiencyService.CurrentMode == Services.AppPowerMode.Suspended)
        {
            _thumbRefreshTimer.Stop();
        }
    }

    public void Detach()
    {
        UnsubscribeFromXamlRoot();
        _thumbRefreshTimer.Stop();
        SystemEffectsService.PreferencesChanged -= OnSystemPreferencesChanged;
        UnwireOrganizeEvents();
        OrganizePagesGrid.Detach();
        _printService?.Dispose();
        _printService = null;
        Viewport.CommentSpotClicked -= Viewport_CommentSpotClicked;
        Viewport.TextBoxSpotClicked -= Viewport_TextBoxSpotClicked;
        Viewport.AddTextSpotClicked -= Viewport_AddTextSpotClicked;
        Viewport.ExistingTextLineClicked -= Viewport_ExistingTextLineClicked;
        Viewport.ImageRectDragged -= Viewport_ImageRectDragged;
        Viewport.LinkRectDragged -= Viewport_LinkRectDragged;
        Viewport.StampSpotClicked -= Viewport_StampSpotClicked;
        Viewport.FormMarkSpotClicked -= Viewport_FormMarkSpotClicked;
        Viewport.SignatureSpotClicked -= Viewport_SignatureSpotClicked;
        Viewport.AttachmentSpotClicked -= Viewport_AttachmentSpotClicked;
        Viewport.AnnotationDoubleClicked -= Viewport_AnnotationDoubleClicked;
        Viewport.LinkActivated -= Viewport_LinkActivated;
        Viewport.StickyNoteActivated -= Viewport_StickyNoteActivated;
        Viewport.AttachmentPinClicked -= Viewport_AttachmentPinClicked;
        Viewport.AttachmentPinMoved -= Viewport_AttachmentPinMoved;
        Viewport.AttachmentPinDeleteRequested -= Viewport_AttachmentPinDeleteRequested;
        Viewport.PageContextMenuRequested -= Viewport_PageContextMenuRequested;
        Viewport.TextSelectionContextMenuRequested -= Viewport_TextSelectionContextMenuRequested;
        Viewport.TextSelectionContextMenuDismissRequested -= Viewport_TextSelectionContextMenuDismissRequested;
        Viewport.AnnotationContextMenuRequested -= Viewport_AnnotationContextMenuRequested;
        Viewport.CopyRestricted -= Viewport_CopyRestricted;
        Viewport.SuspectTextEncodingCopied -= Viewport_SuspectTextEncodingCopied;

        _saveFeedbackTimer.Stop();
        ResetSaveFeedbackUi();
        if (_vm is not null)
        {
            _vm.Sleeping -= OnViewModelSleeping;
            _vm.WokeUp -= OnViewModelWokeUp;
            _vm.WakeFailed -= OnViewModelWakeFailed;
            _vm.SessionCrashed -= OnViewModelSessionCrashed;
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.SavedSuccessfully -= OnViewModelSavedSuccessfully;
            _vm.FormFieldsLoaded -= OnViewModelFormFieldsLoaded;
            _vm = null;
        }
        Viewport.Detach();
    }

    private void OnViewModelSavedSuccessfully()
    {
        DispatcherQueue.TryEnqueue(ShowSavedFeedbackUi);
    }

    private void ShowSavedFeedbackUi()
    {
        _saveFeedbackTimer.Stop();
        SubToolbarSaveIcon.Glyph = "\uE73E";
        SubToolbarSaveLabel.Text = "Saved";
        InspectorSaveIcon.Glyph = "\uE73E";
        InspectorSaveLabel.Text = "Saved";
        OrganizeInspectorSaveIcon.Glyph = "\uE73E";
        OrganizeInspectorSaveLabel.Text = "Saved";
        ConvertInspectorSaveIcon.Glyph = "\uE73E";
        ConvertInspectorSaveLabel.Text = "Saved";
        _saveFeedbackTimer.Start();
    }

    private void ResetSaveFeedbackUi()
    {
        SubToolbarSaveIcon.Glyph = "\uE74E";
        SubToolbarSaveLabel.Text = "Save";
        InspectorSaveIcon.Glyph = "\uE74E";
        InspectorSaveLabel.Text = "Save PDF";
        OrganizeInspectorSaveIcon.Glyph = "\uE74E";
        OrganizeInspectorSaveLabel.Text = "Save PDF";
        ConvertInspectorSaveIcon.Glyph = "\uE74E";
        ConvertInspectorSaveLabel.Text = "Save PDF";
    }

    public void Undo()
    {
        if (_vm is null) return;
        _vm.UndoUnified();
    }

    public void Redo()
    {
        if (_vm is null) return;
        _vm.RedoUnified();
    }

    public bool TryDeleteSelectedAnnotation()
    {
        if (_vm is null) return false;
        if (_vm.ActiveMode == AppWorkspaceMode.Organize)
        {
            var selected = OrganizePagesGrid.GetSelectedPageIndices();
            if (selected.Count > 0)
            {
                _ = ExecuteDeletePagesAsync(selected);
                return true;
            }
            return false;
        }
        return _vm.ActiveMode is AppWorkspaceMode.Annotate or AppWorkspaceMode.Edit &&
            _vm.DeleteSelectedAnnotation();
    }

    public bool TryCopySelectedText() => Viewport.CopySelectedText();

    public bool TrySelectAllText() => Viewport.SelectAllTextOnCurrentPage();

    public void ClearTextSelection() => Viewport.ClearTextSelection();

    public bool TryClearActiveTool()
    {
        if (_vm is null) return false;
        if (Viewport.HasTextSelection)
        {
            Viewport.ClearTextSelection();
            return true;
        }
        if (_vm.SelectedAnnotation is not null)
        {
            _vm.SelectedAnnotation = null;
            SyncAnnotationToolUi();
            return true;
        }
        if (_vm.ActiveAnnotationTool == AnnotationToolKind.None) return false;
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

    public void ZoomIn()
    {
        if (_vm?.ActiveMode == AppWorkspaceMode.Organize) OrganizePagesGrid.StepZoom(24);
        else Viewport.StepZoom(0.2f);
    }

    public void ZoomOut()
    {
        if (_vm?.ActiveMode == AppWorkspaceMode.Organize) OrganizePagesGrid.StepZoom(-24);
        else Viewport.StepZoom(-0.2f);
    }

    public void ResetZoom()
    {
        if (_vm?.ActiveMode == AppWorkspaceMode.Organize) OrganizePagesGrid.ResetZoom();
        else Viewport.SetZoom(1.0f);
    }

    public void FlushActiveFormFieldEdits() => Viewport.FlushActiveFormFieldEdits();

    public void FocusPageNumberBox()
    {
        if (_vm is null) return;
        if (_vm.ActiveMode == AppWorkspaceMode.Organize)
            ApplyWorkspaceMode(AppWorkspaceMode.Read);
        PageNumberBox.Focus(FocusState.Programmatic);
        PageNumberBox.SelectAll();
    }

    public void NavigateFirstPage()
    {
        if (_vm is null || _vm.PageCount <= 0) return;
        _vm.NavigateToPage(1);
    }

    public void NavigateLastPage()
    {
        if (_vm is null || _vm.PageCount <= 0) return;
        _vm.NavigateToPage(_vm.PageCount);
    }

    public void NavigatePageUp()
    {
        if (_vm is null || _vm.PageCount <= 0) return;
        if (_vm.ActiveMode == AppWorkspaceMode.Organize)
            _vm.PreviousPage();
        else
            Viewport.ScrollViewportByPage(-1);
    }

    public void NavigatePageDown()
    {
        if (_vm is null || _vm.PageCount <= 0) return;
        if (_vm.ActiveMode == AppWorkspaceMode.Organize)
            _vm.NextPage();
        else
            Viewport.ScrollViewportByPage(+1);
    }

    private async Task<bool> CheckPermissionAsync(bool allowed, string restrictionMessage)
    {
        if (allowed) return true;
        await ShowInfoDialogAsync("Action restricted by PDF permissions", restrictionMessage);
        return false;
    }

    private void Viewport_CopyRestricted()
    {
        _ = ShowInfoDialogAsync("Copy restricted", "Copying or extracting text is restricted by this PDF's security settings.");
    }

    private void Viewport_SuspectTextEncodingCopied()
    {
        SystemEffectsService.ApplyToFloatingSurface(OcrHintBanner);
        OcrHintBanner.Visibility = Visibility.Visible;
    }

    private void RunOcrFromHint_Click(object sender, RoutedEventArgs e)
    {
        OcrHintBanner.Visibility = Visibility.Collapsed;
        TriggerOcrPages();
    }

    private void DismissOcrHint_Click(object sender, RoutedEventArgs e)
    {
        OcrHintBanner.Visibility = Visibility.Collapsed;
    }

    private async Task LaunchAttachmentSafelyAsync(
        string displayName,
        string? existingFilePath,
        Func<string, Task>? extractToPathAsync = null)
    {
        if (XamlRoot is null) return;
        var window = App.FindWindowForContent(this);

        if (AttachmentSecurityHelper.IsDangerousAttachment(displayName, out var ext))
        {
            var canReveal = !string.IsNullOrWhiteSpace(existingFilePath) && File.Exists(existingFilePath);
            var warnDlg = new ContentDialog
            {
                Title = "Blocked potentially dangerous attachment",
                Content = $"\"{displayName}\" has an executable or script file type ({ext}) that cannot be launched directly for security reasons.\n\nYou can save it to disk or view it in File Explorer without executing it.",
                PrimaryButtonText = "Save to disk",
                SecondaryButtonText = canReveal ? "Show in folder" : string.Empty,
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };

            var res = await DialogAccessibilityHelper.ShowWithFocusManagementAsync(warnDlg);
            if (res == ContentDialogResult.Primary && window is not null)
            {
                var safeName = Path.GetFileNameWithoutExtension(displayName);
                var saveExt = Path.GetExtension(displayName);
                var savePicker = new FileSavePicker
                {
                    SuggestedStartLocation = PickerLocationId.Downloads,
                    SuggestedFileName = string.IsNullOrWhiteSpace(safeName) ? "attachment" : safeName
                };
                savePicker.FileTypeChoices.Add(
                    string.IsNullOrEmpty(saveExt) ? "File" : $"{saveExt.TrimStart('.').ToUpperInvariant()} File",
                    [string.IsNullOrEmpty(saveExt) ? ".bin" : saveExt]);
                InitializeWithWindow.Initialize(savePicker, WindowNative.GetWindowHandle(window));
                var dest = await savePicker.PickSaveFileAsync();
                if (dest is not null)
                {
                    try
                    {
                        if (extractToPathAsync is not null)
                            await extractToPathAsync(dest.Path);
                        else if (!string.IsNullOrWhiteSpace(existingFilePath) && File.Exists(existingFilePath))
                            File.Copy(existingFilePath, dest.Path, overwrite: true);
                    }
                    catch (Exception ex)
                    {
                        await ShowInfoDialogAsync("Could not save attachment", ex.Message);
                    }
                }
            }
            else if (res == ContentDialogResult.Secondary && canReveal)
            {
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{existingFilePath}\"") { UseShellExecute = true });
                }
                catch
                {
                }
            }
            return;
        }

        try
        {
            var launchPath = existingFilePath;
            if (string.IsNullOrWhiteSpace(launchPath) && extractToPathAsync is not null)
            {
                var extractDir = Path.Combine(Path.GetTempPath(), "WinPdfAttachments");
                Directory.CreateDirectory(extractDir);
                var safeName = Path.GetFileName(displayName);
                launchPath = Path.Combine(extractDir, safeName);
                await extractToPathAsync(launchPath);
            }

            if (!string.IsNullOrWhiteSpace(launchPath) && File.Exists(launchPath))
            {
                Process.Start(new ProcessStartInfo(launchPath) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Could not open attachment", ex.Message);
        }
    }

    public async Task PrintDocumentAsync(Window ownerWindow)
    {
        if (_vm is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanPrint, "Printing is restricted by this PDF's security settings."))
            return;
        try
        {
            _printService?.Dispose();
            _printService = new PdfPrintService(ownerWindow, _vm.Session, _vm.CurrentPageNumber);
            await _printService.ShowPrintDialogAsync(XamlRoot);
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Print failed", ex.Message);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;

        switch (e.PropertyName)
        {
            case nameof(DocumentTabViewModel.DisplayTitle):
            case nameof(DocumentTabViewModel.IsUnsavedDraft):
            case nameof(DocumentTabViewModel.ActiveFilePath):
            case nameof(DocumentTabViewModel.SavedFilePath):
            case nameof(DocumentTabViewModel.FileSizeDisplay):
            case nameof(DocumentTabViewModel.PageCount):
                PageCountText.Text = $"/ {_vm.PageCount}";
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
            case nameof(DocumentTabViewModel.HideAnnotations):
                SyncViewModeFlyoutState();
                SyncAnnotationToolUi();
                break;
            case nameof(DocumentTabViewModel.ActiveAnnotationTool):
            case nameof(DocumentTabViewModel.ActiveEraserMode):
            case nameof(DocumentTabViewModel.ActiveEraserBrushSize):
            case nameof(DocumentTabViewModel.ActiveAnnotationColorArgb):
            case nameof(DocumentTabViewModel.ActiveStrokeWidth):
            case nameof(DocumentTabViewModel.ActiveAnnotationOpacity):
            case nameof(DocumentTabViewModel.ActiveFontSize):
            case nameof(DocumentTabViewModel.SignatureWidthFraction):
            case nameof(DocumentTabViewModel.SelectedAnnotation):
            case nameof(DocumentTabViewModel.CanUndo):
            case nameof(DocumentTabViewModel.CanRedo):
            case nameof(DocumentTabViewModel.CanUndoDocument):
            case nameof(DocumentTabViewModel.CanRedoDocument):
                SyncAnnotationToolUi();
                UpdateOrganizeUiState();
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
            var inspectorW = _isSmallToolbar ? 238.0 : 276.0;
            RightPaneColumn.Width = new GridLength(inspectorW);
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

        LayoutConstraintsChanged?.Invoke();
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
            var resized = false;
            foreach (var thumb in _vm.Thumbnails)
            {
                var prevW = thumb.ThumbnailWidth;
                thumb.UpdateForPaneWidth(w);
                if (Math.Abs(thumb.ThumbnailWidth - prevW) >= 1.0)
                    resized = true;
            }

            if (resized)
            {
                _thumbRefreshTimer.Stop();
                _thumbRefreshTimer.Start();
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
            ViewModeHideAnnotationsToggle.IsOn = _vm.HideAnnotations;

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
        var isOrganize = _vm.ActiveMode == AppWorkspaceMode.Organize;
        OverflowSearchItem.Visibility = overflowVis;
        OverflowPrintItem.Visibility = overflowVis;
        OverflowInspectorItem.Visibility = overflowVis;
        OverflowFitWidthItem.Visibility = (!isOrganize && _isSmallToolbar) ? Visibility.Visible : Visibility.Collapsed;
        OverflowFitPageItem.Visibility = (!isOrganize && _isSmallToolbar) ? Visibility.Visible : Visibility.Collapsed;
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
        NoAnnotationsText.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AnnotationsList.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSearchUi()
    {
        if (_vm is null) return;
        SearchStatusText.Text = _vm.SearchStatusText;
        var hasMatches = _vm.SearchMatches.Count > 0;
        SearchResultsSection.Visibility = hasMatches ? Visibility.Visible : Visibility.Collapsed;
        InspectorCardsScroll.Visibility = hasMatches ? Visibility.Collapsed : Visibility.Visible;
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
                // Render crisp thumbnail sized cleanly for current pane width & display DPI
                var scale = DisplayScaleHelper.GetScaleForElement(this);
                var renderW = DisplayScaleMath.ComputeThumbnailRenderWidthPx(item.ThumbnailWidth, scale, minWidthPx: 160, maxWidthPx: 1024);
                using var bmp = await vm.Session.RenderPageAsync(item.PageIndex, renderW, ReadingTheme.Light, 0);
                if (e.InRecycleQueue || _vm != vm) return;

                var wb = new WriteableBitmap(bmp.PixelWidth, bmp.PixelHeight);
                using (var stream = wb.PixelBuffer.AsStream())
                {
                    stream.Write(bmp.Pixels);
                }
                wb.Invalidate();
                img.Source = wb;
                img.Tag = bmp.PixelWidth;
            }
            catch
            {
            }
        }
    }

    private async Task RefreshRealizedThumbnailsAsync()
    {
        var vm = _vm;
        if (vm is null || ThumbnailsList.Visibility != Visibility.Visible || vm.Thumbnails.Count == 0)
            return;

        var epoch = Interlocked.Increment(ref _thumbRefreshEpoch);
        var scale = DisplayScaleHelper.GetScaleForElement(this);

        for (var i = 0; i < vm.Thumbnails.Count; i++)
        {
            if (_vm != vm || epoch != _thumbRefreshEpoch) return;
            if (ThumbnailsList.ContainerFromIndex(i) is not ListViewItem container) continue;
            if (container.ContentTemplateRoot is not FrameworkElement root) continue;
            if (root.FindName("ThumbImage") is not Image img) continue;

            var item = vm.Thumbnails[i];
            var targetW = DisplayScaleMath.ComputeThumbnailRenderWidthPx(item.ThumbnailWidth, scale, minWidthPx: 160, maxWidthPx: 1024);
            if (img.Tag is int prevW && Math.Abs(prevW - targetW) <= 32 && img.Source is not null)
                continue;

            try
            {
                using var bmp = await vm.Session.RenderPageAsync(item.PageIndex, targetW, ReadingTheme.Light, 0);
                if (_vm != vm || epoch != _thumbRefreshEpoch) return;

                var wb = new WriteableBitmap(bmp.PixelWidth, bmp.PixelHeight);
                using (var stream = wb.PixelBuffer.AsStream())
                {
                    stream.Write(bmp.Pixels);
                }
                wb.Invalidate();
                img.Source = wb;
                img.Tag = bmp.PixelWidth;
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

    private void LeftPaneToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.ToggleLeftPane();
        // On small windows, don't let both side panels fight for space at once
        if (_vm.IsLeftPaneOpen && ActualWidth > 0 && ActualWidth < 860.0 && _vm.IsRightPaneOpen)
            _vm.IsRightPaneOpen = false;
    }

    private void RightPaneToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.ToggleRightPane();
        if (_vm.IsRightPaneOpen && ActualWidth > 0 && ActualWidth < 960.0 && _vm.IsLeftPaneOpen)
            _vm.IsLeftPaneOpen = false;
    }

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
        if (_vm.ActiveMode == AppWorkspaceMode.Read)
            _vm.IsRightPaneOpen = false;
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
        var previousMode = _vm.ActiveMode;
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

        var isAnnotate = mode == AppWorkspaceMode.Annotate;
        var isEdit = mode == AppWorkspaceMode.Edit;
        var isConvert = mode == AppWorkspaceMode.Convert;
        var isOrganize = mode == AppWorkspaceMode.Organize;
        var showSubBar = isAnnotate || isEdit || isConvert || isOrganize;

        AnnotationToolbarBorder.Visibility = showSubBar ? Visibility.Visible : Visibility.Collapsed;
        AnnotateToolsRow.Visibility = isAnnotate ? Visibility.Visible : Visibility.Collapsed;
        EditToolsRow.Visibility = isEdit ? Visibility.Visible : Visibility.Collapsed;
        ConvertToolsRow.Visibility = isConvert ? Visibility.Visible : Visibility.Collapsed;
        OrganizeToolsRow.Visibility = isOrganize ? Visibility.Visible : Visibility.Collapsed;
        AddCommentActionBar.Visibility = (isAnnotate || isEdit) ? Visibility.Visible : Visibility.Collapsed;

        Viewport.Visibility = isOrganize ? Visibility.Collapsed : Visibility.Visible;
        OrganizePagesGrid.Visibility = isOrganize ? Visibility.Visible : Visibility.Collapsed;
        CenterViewportControls.Visibility = isOrganize ? Visibility.Collapsed : Visibility.Visible;

        AnnotationInspectorSection.Visibility = (isAnnotate || isEdit) ? Visibility.Visible : Visibility.Collapsed;
        ConvertInspectorSection.Visibility = isConvert ? Visibility.Visible : Visibility.Collapsed;
        OrganizeInspectorSection.Visibility = isOrganize ? Visibility.Visible : Visibility.Collapsed;
        InspectorEditControls.Visibility = isEdit ? Visibility.Visible : Visibility.Collapsed;
        InspectorFlattenBtn.Visibility = isEdit ? Visibility.Visible : Visibility.Collapsed;

        if (isConvert)
            InitializeConvertControls();

        // Switching mode always resets tool cleanly so Annotate tools don't leak into Edit mode or Read mode
        _vm.SelectedAnnotation = null;
        _vm.SelectAnnotationTool(AnnotationToolKind.None);
        _vm.RefreshInteractiveOverlays();

        UpdateModeContextCopy(mode);
        SyncAnnotationToolUi();
        UpdateFormUiState();

        if (isOrganize)
        {
            if (previousMode != AppWorkspaceMode.Organize)
                _wasLeftPaneOpenBeforeOrganize = _vm.IsLeftPaneOpen;
            _vm.IsLeftPaneOpen = false;
            _vm.IsRightPaneOpen = true;
            OrganizePagesGrid.RefreshCards();
            UpdateOrganizeUiState();
        }
        else if (isAnnotate || isEdit)
        {
            if (ActualWidth > 0 && ActualWidth < 960.0)
                _vm.IsLeftPaneOpen = false;
            _vm.IsRightPaneOpen = true;
        }
        else
        {
            if (previousMode == AppWorkspaceMode.Organize)
                _vm.IsLeftPaneOpen = _wasLeftPaneOpenBeforeOrganize;
            if (mode == AppWorkspaceMode.Read)
            {
                // Always auto-hide Document Inspector when entering Read mode to maximize viewable space
                _vm.IsRightPaneOpen = false;
                ApplyPaneVisibility();
            }
            else if (!_isSmallToolbar)
            {
                _vm.IsRightPaneOpen = true;
            }
        }
    }

    private void UpdateModeContextCopy(AppWorkspaceMode mode)
    {
        if (_vm is null) return;
        if (mode is AppWorkspaceMode.Annotate or AppWorkspaceMode.Edit)
        {
            ModeContextTitle.Text = GetDynamicContextTitle();
            ModeContextDescription.Text = GetActiveToolHint();
            InspectorOptionsHeader.Text = GetDynamicOptionsHeader();
            return;
        }

        (ModeContextTitle.Text, ModeContextDescription.Text) = mode switch
        {
            AppWorkspaceMode.Read => ("Read mode", "Ctrl+Scroll to zoom. Ctrl+F to search."),
            AppWorkspaceMode.Convert => ("Convert & OCR", "Export PDF or run offline OCR."),
            AppWorkspaceMode.Organize => ("Organize pages", "Drag to reorder. Select to edit."),
            _ => ("Read mode", string.Empty)
        };
    }

    private string GetDynamicContextTitle()
    {
        if (_vm is null) return "Read mode";
        if (_vm.SelectedAnnotation is { } sel)
            return $"Selected: {sel.DisplayKind}";

        return _vm.ActiveAnnotationTool switch
        {
            AnnotationToolKind.Highlight => "Highlight text",
            AnnotationToolKind.Underline => "Underline text",
            AnnotationToolKind.Strikethrough => "Strikethrough text",
            AnnotationToolKind.AreaHighlight => "Area highlight",
            AnnotationToolKind.Ink => "Freehand ink",
            AnnotationToolKind.Eraser => "Eraser",
            AnnotationToolKind.TextBox => "Text box callout",
            AnnotationToolKind.StickyNote => "Sticky note",
            AnnotationToolKind.Stamp => $"Stamp ({_vm.PendingStampText})",
            AnnotationToolKind.Rectangle => "Rectangle",
            AnnotationToolKind.Ellipse => "Oval",
            AnnotationToolKind.Line => "Line",
            AnnotationToolKind.Arrow => "Arrow",
            AnnotationToolKind.AddText => "Add text",
            AnnotationToolKind.Image => "Add image",
            AnnotationToolKind.Link => "Add link",
            AnnotationToolKind.FormMark => $"Fill mark ({GetFormMarkName(_vm.PendingFormMarkSymbol)})",
            AnnotationToolKind.Redact => "Redact content",
            AnnotationToolKind.Signature => "Signature",
            AnnotationToolKind.FileAttachment => "Place file attachment",
            _ => _vm.ActiveMode == AppWorkspaceMode.Edit ? "Edit, fill & protect" : "Annotate & comment"
        };
    }

    private string GetDynamicOptionsHeader()
    {
        if (_vm is null) return "Tool options";
        if (_vm.SelectedAnnotation is { } sel)
            return $"{sel.DisplayKind} options";

        return _vm.ActiveAnnotationTool switch
        {
            AnnotationToolKind.Highlight => "Highlight options",
            AnnotationToolKind.Underline => "Underline options",
            AnnotationToolKind.Strikethrough => "Strikethrough options",
            AnnotationToolKind.AreaHighlight => "Area highlight options",
            AnnotationToolKind.Ink => "Ink options",
            AnnotationToolKind.Eraser => "Eraser options",
            AnnotationToolKind.TextBox => "Text box options",
            AnnotationToolKind.StickyNote => "Sticky note options",
            AnnotationToolKind.Stamp => "Stamp options",
            AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse or AnnotationToolKind.Line or AnnotationToolKind.Arrow => "Shape options",
            AnnotationToolKind.AddText => "Add text options",
            AnnotationToolKind.Image => "Image options",
            AnnotationToolKind.Link => "Link options",
            AnnotationToolKind.FormMark => "Fill mark options",
            AnnotationToolKind.Redact => "Redaction options",
            AnnotationToolKind.Signature => "Signature options",
            AnnotationToolKind.FileAttachment => "Attachment options",
            _ => _vm.ActiveMode == AppWorkspaceMode.Edit ? "Edit & sign options" : "Annotation options"
        };
    }

    private static string GetFormMarkName(string? sym) => sym switch
    {
        "cross" => "Cross",
        "dot" => "Dot",
        "line" => "Line",
        "box" => "Box",
        "filledbox" => "Filled box",
        _ => "Checkmark"
    };

    private static string GetFormMarkGlyph(string? sym) => sym switch
    {
        "cross" => "\u2715",
        "dot" => "\u25CF",
        "line" => "\u2500",
        "box" => "\u25A1",
        "filledbox" => "\u25A0",
        _ => "\u2713"
    };

    private string GetActiveToolHint()
    {
        if (_vm?.SelectedAnnotation is { } sel)
        {
            return sel.Kind is AnnotationToolKind.Highlight or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough
                ? "Adjust color or opacity below."
                : "Drag to move or resize. Press Delete to remove.";
        }

        return (_vm?.ActiveAnnotationTool ?? AnnotationToolKind.None) switch
        {
            AnnotationToolKind.Highlight => "Drag across text to highlight.",
            AnnotationToolKind.Underline => "Drag across text to underline.",
            AnnotationToolKind.Strikethrough => "Drag across text to strike through.",
            AnnotationToolKind.AreaHighlight => "Drag a rectangle to highlight.",
            AnnotationToolKind.Ink => "Draw freehand on any page.",
            AnnotationToolKind.Eraser => _vm?.ActiveEraserMode == EraserMode.Brush
                ? "Drag to erase within brush area."
                : "Click or drag to delete strokes.",
            AnnotationToolKind.TextBox => "Click a page to add a text box.",
            AnnotationToolKind.StickyNote => "Click a page to add a note.",
            AnnotationToolKind.Stamp => $"Click a page to place \"{_vm?.PendingStampText}\".",
            AnnotationToolKind.Rectangle => "Drag to draw a rectangle.",
            AnnotationToolKind.Ellipse => "Drag to draw an oval.",
            AnnotationToolKind.Line => "Drag to draw a line.",
            AnnotationToolKind.Arrow => "Drag to draw an arrow.",
            AnnotationToolKind.AddText => "Click a page to insert text.",
            AnnotationToolKind.Image => "Click or drag to place image.",
            AnnotationToolKind.Link => "Drag a region to add a link.",
            AnnotationToolKind.FormMark => $"Click a field to place {GetFormMarkName(_vm?.PendingFormMarkSymbol).ToLowerInvariant()}.",
            AnnotationToolKind.Redact => "Drag over content to redact.",
            AnnotationToolKind.Signature => _vm?.PendingSignature is not null
                ? $"Click a page to place \"{_vm.PendingSignature.Name}\"."
                : "Choose a signature, then click a page.",
            AnnotationToolKind.FileAttachment => "Click a page to pin attachment.",
            _ => _vm?.ActiveMode == AppWorkspaceMode.Edit
                ? "Select an element or pick an edit tool."
                : "Select an element or pick a markup tool."
        };
    }

    private void SyncAnnotationToolUi()
    {
        if (_vm is null) return;
        _syncingControls = true;
        try
        {
            var t = _vm.ActiveAnnotationTool;
            var sel = _vm.SelectedAnnotation;
            var effectiveKind = sel?.Kind ?? t;

            ToolHandBtn.IsChecked = t == AnnotationToolKind.None;
            EditHandBtn.IsChecked = t == AnnotationToolKind.None;

            // Annotate buttons
            ToolHighlightBtn.IsChecked = t == AnnotationToolKind.Highlight;
            ToolUnderlineBtn.IsChecked = t == AnnotationToolKind.Underline;
            ToolStrikeBtn.IsChecked = t == AnnotationToolKind.Strikethrough;
            ToolAreaHighlightBtn.IsChecked = t == AnnotationToolKind.AreaHighlight;
            ToolInkBtn.IsChecked = t == AnnotationToolKind.Ink;
            ToolEraserBtn.IsChecked = t == AnnotationToolKind.Eraser;
            ToolTextBoxBtn.IsChecked = t == AnnotationToolKind.TextBox;
            ToolStickyNoteBtn.IsChecked = t == AnnotationToolKind.StickyNote;
            PlaceCommentToggle.IsChecked = t == AnnotationToolKind.StickyNote;
            HideAnnotationsToggle.IsChecked = _vm.HideAnnotations;
            OverflowHideAnnotItem.Text = _vm.HideAnnotations ? "Show annotations" : "Hide annotations";

            // Edit buttons
            ToolAddTextBtn.IsChecked = t == AnnotationToolKind.AddText;
            ToolAddImageBtn.IsChecked = t == AnnotationToolKind.Image;
            ToolLinkBtn.IsChecked = t == AnnotationToolKind.Link;
            ToolSignatureBtn.IsChecked = t == AnnotationToolKind.Signature;
            ToolRedactBtn.IsChecked = t == AnnotationToolKind.Redact;

            // Active indicators on Dropdown Buttons (Shapes, Stamp, Fill Marks) + ToggleMenuFlyoutItem checkmarks!
            var isShapeActive = t is AnnotationToolKind.Line or AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse or AnnotationToolKind.Arrow;
            SetDropdownButtonActive(ToolShapesBtn, isShapeActive, ToolShapesChevron);
            ShapeLineItem.IsChecked = t == AnnotationToolKind.Line;
            ShapeRectItem.IsChecked = t == AnnotationToolKind.Rectangle;
            ShapeOvalItem.IsChecked = t == AnnotationToolKind.Ellipse;
            ShapeArrowItem.IsChecked = t == AnnotationToolKind.Arrow;
            (ToolShapesLabel.Text, ToolShapesIcon.Glyph) = t switch
            {
                AnnotationToolKind.Rectangle => ("Rect", "\uF158"),
                AnnotationToolKind.Ellipse => ("Oval", "\uEA3A"),
                AnnotationToolKind.Line => ("Line", "\uE94E"),
                AnnotationToolKind.Arrow => ("Arrow", "\uE72A"),
                _ => ("Shape", "\uF158")
            };

            var isStampActive = t == AnnotationToolKind.Stamp;
            SetDropdownButtonActive(ToolStampBtn, isStampActive, StampBtnChevron);
            StampBtnLabel.Text = isStampActive ? _vm.PendingStampText : "Stamp";
            StampApprovedItem.IsChecked = isStampActive && _vm.PendingStampText == "APPROVED";
            StampConfItem.IsChecked = isStampActive && _vm.PendingStampText == "CONFIDENTIAL";
            StampDraftItem.IsChecked = isStampActive && _vm.PendingStampText == "DRAFT";
            StampFinalItem.IsChecked = isStampActive && _vm.PendingStampText == "FINAL";
            StampReviewedItem.IsChecked = isStampActive && _vm.PendingStampText == "REVIEWED";
            StampVoidItem.IsChecked = isStampActive && _vm.PendingStampText == "VOID";

            var isFormMarkActive = t == AnnotationToolKind.FormMark;
            SetDropdownButtonActive(ToolFormMarksBtn, isFormMarkActive, FormMarksChevron);
            FormMarksGlyphText.Text = GetFormMarkGlyph(_vm.PendingFormMarkSymbol);
            FormMarksLabel.Text = isFormMarkActive ? GetFormMarkName(_vm.PendingFormMarkSymbol) : "Fill";
            MarkCheckItem.IsChecked = isFormMarkActive && _vm.PendingFormMarkSymbol == "check";
            MarkCrossItem.IsChecked = isFormMarkActive && _vm.PendingFormMarkSymbol == "cross";
            MarkDotItem.IsChecked = isFormMarkActive && _vm.PendingFormMarkSymbol == "dot";
            MarkLineItem.IsChecked = isFormMarkActive && _vm.PendingFormMarkSymbol == "line";
            MarkBoxItem.IsChecked = isFormMarkActive && _vm.PendingFormMarkSymbol == "box";
            MarkFilledBoxItem.IsChecked = isFormMarkActive && _vm.PendingFormMarkSymbol == "filledbox";

            // Highlight overflow button if an overflowed tool is currently active
            var annotOverflowActive = AnnotateOverflowBtn.Visibility == Visibility.Visible &&
                t is AnnotationToolKind.TextBox or AnnotationToolKind.StickyNote or AnnotationToolKind.Stamp;
            SetDropdownButtonActive(AnnotateOverflowBtn, annotOverflowActive, null);

            var editOverflowActive = EditOverflowBtn.Visibility == Visibility.Visible &&
                t is AnnotationToolKind.Link or AnnotationToolKind.Redact;
            SetDropdownButtonActive(EditOverflowBtn, editOverflowActive, null);

            UndoAnnotBtn.IsEnabled = _vm.CanUndoAny;
            RedoAnnotBtn.IsEnabled = _vm.CanRedoAny;
            ToolTipService.SetToolTip(UndoAnnotBtn, _vm.NextUndoLabel is string ul ? $"Undo {ul} (Ctrl+Z)" : "Undo (Ctrl+Z)");
            ToolTipService.SetToolTip(RedoAnnotBtn, _vm.NextRedoLabel is string rl ? $"Redo {rl} (Ctrl+Y)" : "Redo (Ctrl+Y)");

            // Contextual Inspector Panels (show only relevant controls for active tool or selected element)
            var hasColor = effectiveKind is not (AnnotationToolKind.Image or AnnotationToolKind.Redact or AnnotationToolKind.Eraser);
            var hasStroke = effectiveKind is AnnotationToolKind.Ink or AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse
                or AnnotationToolKind.Line or AnnotationToolKind.Arrow or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough or AnnotationToolKind.FormMark;
            var hasOpacity = effectiveKind is AnnotationToolKind.Highlight or AnnotationToolKind.AreaHighlight or AnnotationToolKind.Ink
                or AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse or AnnotationToolKind.Line or AnnotationToolKind.Arrow
                or AnnotationToolKind.TextBox or AnnotationToolKind.AddText;
            var hasFontSize = effectiveKind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox or AnnotationToolKind.Link;
            var hasSignature = t == AnnotationToolKind.Signature || sel?.Kind == AnnotationToolKind.Signature || (_vm.ActiveMode == AppWorkspaceMode.Edit && t == AnnotationToolKind.None && sel is null);
            var isEraser = t == AnnotationToolKind.Eraser && sel is null;

            ColorOptionsPanel.Visibility = hasColor ? Visibility.Visible : Visibility.Collapsed;
            StrokeOptionsPanel.Visibility = hasStroke ? Visibility.Visible : Visibility.Collapsed;
            OpacityOptionsPanel.Visibility = hasOpacity ? Visibility.Visible : Visibility.Collapsed;
            FontSizeOptionsPanel.Visibility = hasFontSize ? Visibility.Visible : Visibility.Collapsed;
            SignatureOptionsPanel.Visibility = hasSignature ? Visibility.Visible : Visibility.Collapsed;
            EraserOptionsPanel.Visibility = isEraser ? Visibility.Visible : Visibility.Collapsed;
            if (isEraser)
            {
                var isBrush = _vm.ActiveEraserMode == EraserMode.Brush;
                EraserStrokeModeBtn.IsChecked = !isBrush;
                EraserBrushModeBtn.IsChecked = isBrush;
                EraserBrushSizePanel.Visibility = isBrush ? Visibility.Visible : Visibility.Collapsed;
                EraserBrushSizeSlider.Value = Math.Clamp(_vm.ActiveEraserBrushSize, AnnotationLimits.SliderMinEraserBrushSize, AnnotationLimits.SliderMaxEraserBrushSize);
                EraserBrushSizeInput.Value = Math.Clamp(Math.Round(_vm.ActiveEraserBrushSize), AnnotationLimits.MinEraserBrushSize, AnnotationLimits.MaxEraserBrushSize);
            }

            // Sync sliders & inline numeric inputs to current VM / selected element
            var strokeVal = Math.Clamp(_vm.ActiveStrokeWidth, AnnotationLimits.MinStrokeWidth, AnnotationLimits.MaxStrokeWidth);
            AnnotStrokeSlider.Value = Math.Clamp(strokeVal, AnnotationLimits.SliderMinStrokeWidth, AnnotationLimits.SliderMaxStrokeWidth);
            StrokeWidthInput.Value = strokeVal;

            var opacityPct = Math.Clamp(Math.Round(_vm.ActiveAnnotationOpacity * 100.0), AnnotationLimits.MinOpacityPercent, AnnotationLimits.MaxOpacityPercent);
            AnnotOpacitySlider.Value = Math.Clamp(opacityPct, AnnotationLimits.SliderMinOpacityPercent, AnnotationLimits.MaxOpacityPercent);
            OpacityInput.Value = opacityPct;

            var fontVal = Math.Clamp(Math.Round(_vm.ActiveFontSize), AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize);
            AnnotFontSizeSlider.Value = Math.Clamp(fontVal, AnnotationLimits.SliderMinFontSize, AnnotationLimits.SliderMaxFontSize);
            FontSizeInput.Value = fontVal;

            var sigPct = sel?.Kind == AnnotationToolKind.Signature
                ? Math.Clamp(Math.Round(sel.Bounds.Width * 100.0), AnnotationLimits.MinSignatureWidthPercent, AnnotationLimits.MaxSignatureWidthPercent)
                : Math.Clamp(Math.Round(_vm.SignatureWidthFraction * 100.0), AnnotationLimits.MinSignatureWidthPercent, AnnotationLimits.MaxSignatureWidthPercent);
            SigWidthSlider.Value = Math.Clamp(sigPct, AnnotationLimits.SliderMinSignatureWidthPercent, AnnotationLimits.SliderMaxSignatureWidthPercent);
            SigSizeInput.Value = sigPct;

            // Selected Element Inline Editor
            if (sel is not null)
            {
                SelectedElementEditorPanel.Visibility = Visibility.Visible;
                SelectedElementBadge.Text = sel.DisplayKind;

                var canEditText = sel.Kind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox or AnnotationToolKind.Stamp or AnnotationToolKind.StickyNote;
                SelectedTextEditorBox.Visibility = canEditText ? Visibility.Visible : Visibility.Collapsed;
                if (canEditText && SelectedTextEditorBox.Text != sel.Text)
                    SelectedTextEditorBox.Text = sel.Text;

                var isLink = sel.Kind == AnnotationToolKind.Link;
                SelectedLinkEditorBox.Visibility = isLink ? Visibility.Visible : Visibility.Collapsed;
                SelectedLinkDisplayTextBox.Visibility = isLink ? Visibility.Visible : Visibility.Collapsed;
                if (isLink)
                {
                    var linkVal = !string.IsNullOrWhiteSpace(sel.LinkUrl) ? sel.LinkUrl : ((sel.LinkPageIndex ?? 0) + 1).ToString();
                    if (SelectedLinkEditorBox.Text != linkVal)
                        SelectedLinkEditorBox.Text = linkVal;
                    var dispVal = sel.LinkDisplayText ?? string.Empty;
                    if (SelectedLinkDisplayTextBox.Text != dispVal)
                        SelectedLinkDisplayTextBox.Text = dispVal;
                }

                var canScale = sel.Kind is not (AnnotationToolKind.Highlight or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough or AnnotationToolKind.StickyNote);
                SelectedScaleRow.Visibility = canScale ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                SelectedElementEditorPanel.Visibility = Visibility.Collapsed;
            }

            SigPickerBtnText.Text = _vm.PendingSignature is not null
                ? _vm.PendingSignature.Name
                : "Draw / pick signature";

            var isDark = SystemEffectsService.EffectiveTheme == ElementTheme.Dark;
            var accent = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 120, 212));
            var subtle = new SolidColorBrush(isDark
                ? Windows.UI.Color.FromArgb(65, 255, 255, 255)
                : Windows.UI.Color.FromArgb(50, 0, 0, 0));

            Button[] swatches =
            [
                SwatchYellow, SwatchOrange, SwatchGreen, SwatchTeal, SwatchCyan, SwatchBlue, SwatchIndigo,
                SwatchPurple, SwatchPink, SwatchRed, SwatchBrown, SwatchSlate, SwatchGray, SwatchBlack
            ];
            foreach (var btn in swatches)
            {
                if (btn.Tag is string hex && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb))
                {
                    SetSwatchSelected(btn, _vm.ActiveAnnotationColorArgb == argb, accent, subtle);
                }
            }

            // Update custom color preview dot
            var c = _vm.ActiveAnnotationColorArgb;
            CustomColorDot.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(
                255,
                (byte)((c >> 16) & 0xFF),
                (byte)((c >> 8) & 0xFF),
                (byte)(c & 0xFF)));

            if (_vm.ActiveMode is AppWorkspaceMode.Annotate or AppWorkspaceMode.Edit)
                UpdateModeContextCopy(_vm.ActiveMode);
        }
        finally
        {
            _syncingControls = false;
        }
    }

    private void SetDropdownButtonActive(Button btn, bool active, FontIcon? chevron)
    {
        if (active)
        {
            btn.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 120, 212));
            btn.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
            if (chevron is not null) chevron.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
        }
        else
        {
            btn.ClearValue(Control.BackgroundProperty);
            btn.ClearValue(Control.ForegroundProperty);
            chevron?.ClearValue(IconElement.ForegroundProperty);
        }
    }

    private void CustomColorFlyout_Opening(object sender, object e)
    {
        SystemEffectsService.ApplyToFlyout(CustomColorFlyout);
        if (_vm is null) return;
        _syncingControls = true;
        try
        {
            var c = _vm.ActiveAnnotationColorArgb;
            CustomColorPicker.Color = Windows.UI.Color.FromArgb(
                255,
                (byte)((c >> 16) & 0xFF),
                (byte)((c >> 8) & 0xFF),
                (byte)(c & 0xFF));
        }
        finally
        {
            _syncingControls = false;
        }
    }

    private void CustomColorPicker_ColorChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (_syncingControls || _vm is null) return;
        var col = args.NewColor;
        var argb = (0xFFu << 24) | ((uint)col.R << 16) | ((uint)col.G << 8) | col.B;
        _vm.UpdateSelectedAnnotationColor(argb);
        SyncAnnotationToolUi();
    }

    private void DeleteSelectedElement_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.DeleteSelectedAnnotation() == true)
            SyncAnnotationToolUi();
    }

    private void SelectedTextEditorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingControls || _vm?.SelectedAnnotation is null) return;
        _vm.UpdateSelectedAnnotationText(SelectedTextEditorBox.Text);
    }

    private void CommitSelectedLinkEdit()
    {
        if (_vm?.SelectedAnnotation is null || _vm.SelectedAnnotation.Kind != AnnotationToolKind.Link) return;
        var raw = SelectedLinkEditorBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;
        if (int.TryParse(raw, out var pageNum) && pageNum >= 1 && pageNum <= _vm.PageCount)
            _vm.UpdateSelectedAnnotationLink(null, pageNum - 1);
        else
        {
            var url = raw.Contains("://", StringComparison.Ordinal) ? raw : "https://" + raw;
            _vm.UpdateSelectedAnnotationLink(url, null);
        }
    }

    private void SelectedLinkEditorBox_LostFocus(object sender, RoutedEventArgs e) => CommitSelectedLinkEdit();

    private void SelectedLinkEditorBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            CommitSelectedLinkEdit();
            Viewport.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
    }

    private void SelectedLinkDisplayTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingControls || _vm?.SelectedAnnotation is null) return;
        _vm.UpdateSelectedAnnotationLinkDisplayText(SelectedLinkDisplayTextBox.Text);
    }

    private async void Viewport_StickyNoteActivated(AnnotationItem? editableNote, PdfAnnotationSummary? embeddedNote)
    {
        if (_vm is null || XamlRoot is null) return;
        var isReadOnly = _vm.ActiveMode == AppWorkspaceMode.Read;

        if (editableNote is not null)
        {
            if (editableNote.Kind == AnnotationToolKind.FileAttachment)
            {
                var attDlg = new ContentDialog
                {
                    Title = "Attached file",
                    Content = $"{editableNote.Text} (Page {editableNote.PageNumber})",
                    PrimaryButtonText = "Open file",
                    SecondaryButtonText = isReadOnly ? string.Empty : "Remove",
                    CloseButtonText = "Close",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = XamlRoot,
                    RequestedTheme = SystemEffectsService.EffectiveTheme
                };
                var attRes = await DialogAccessibilityHelper.ShowWithFocusManagementAsync(attDlg);
                if (attRes == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(editableNote.AttachmentFilePath) && File.Exists(editableNote.AttachmentFilePath))
                {
                    await LaunchAttachmentSafelyAsync(
                        string.IsNullOrWhiteSpace(editableNote.Text) ? Path.GetFileName(editableNote.AttachmentFilePath) : editableNote.Text,
                        editableNote.AttachmentFilePath);
                }
                else if (!isReadOnly && attRes == ContentDialogResult.Secondary)
                {
                    _vm.AnnotationsStore.RemoveById(editableNote.Id);
                }
                return;
            }

            if (isReadOnly)
            {
                // Strict Read mode: view & copy only — never allow modifying or deleting notes
                var readBox = new TextBox
                {
                    Header = $"{editableNote.Author} · Page {editableNote.PageNumber}",
                    Text = string.IsNullOrWhiteSpace(editableNote.Text) ? "(Empty note)" : editableNote.Text,
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.Wrap,
                    MinHeight = 96,
                    MinWidth = 320
                };
                var readDlg = new ContentDialog
                {
                    Title = "Sticky note",
                    Content = readBox,
                    PrimaryButtonText = "Copy text",
                    CloseButtonText = "Close",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = XamlRoot,
                    RequestedTheme = SystemEffectsService.EffectiveTheme
                };
                if (await readDlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(editableNote.Text))
                {
                    var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    dp.SetText(editableNote.Text);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                }
                return;
            }

            var editor = new TextBox
            {
                Header = $"{editableNote.Author} · Page {editableNote.PageNumber}",
                Text = editableNote.Text,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 110,
                MinWidth = 320
            };

            var dlg = new ContentDialog
            {
                Title = "Sticky note",
                Content = editor,
                PrimaryButtonText = "Save",
                SecondaryButtonText = "Delete",
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };

            var res = await dlg.ShowAsync();
            if (res == ContentDialogResult.Primary)
            {
                var before = AnnotationStore.CaptureSnapshot(editableNote);
                editableNote.Text = editor.Text.Trim();
                _vm.AnnotationsStore.RecordMutation(editableNote, before, "Edit Sticky Note");
            }
            else if (res == ContentDialogResult.Secondary)
            {
                _vm.AnnotationsStore.RemoveById(editableNote.Id);
            }
            return;
        }

        if (embeddedNote is not null)
        {
            if (string.Equals(embeddedNote.Subtype, "Attachment", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(embeddedNote.Subtype, "FileAttachment", StringComparison.OrdinalIgnoreCase) ||
                embeddedNote.Contents.StartsWith("Attached file:", StringComparison.OrdinalIgnoreCase))
            {
                await OpenAttachmentsManagerAsync(readOnly: isReadOnly);
                return;
            }

            var body = new StackPanel { Spacing = 8, MinWidth = 320 };
            body.Children.Add(new TextBlock
            {
                Text = embeddedNote.MetaLine,
                FontSize = 12,
                Foreground = new SolidColorBrush(SystemEffectsService.EffectiveTheme == ElementTheme.Dark
                    ? Windows.UI.Color.FromArgb(190, 255, 255, 255)
                    : Windows.UI.Color.FromArgb(170, 0, 0, 0))
            });
            body.Children.Add(new TextBox
            {
                Text = string.IsNullOrWhiteSpace(embeddedNote.Contents) ? "(Empty note)" : embeddedNote.Contents,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 96
            });

            var dlg = new ContentDialog
            {
                Title = embeddedNote.Subtype,
                Content = body,
                PrimaryButtonText = "Copy text",
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };

            if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(embeddedNote.Contents))
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(embeddedNote.Contents);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            }
        }
    }

    private void Viewport_LinkActivated(string? url, int? targetPageIndex)
    {
        if (_vm is null) return;

        if (targetPageIndex is int pageIdx && pageIdx >= 0 && pageIdx < _vm.PageCount)
        {
            _vm.NavigateToPage(pageIdx + 1);
            return;
        }

        if (!string.IsNullOrWhiteSpace(url) &&
            Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch
            {
            }
        }
    }

    private void ShrinkSelectedElement_Click(object sender, RoutedEventArgs e) => ScaleSelectedElement(0.88);
    private void GrowSelectedElement_Click(object sender, RoutedEventArgs e) => ScaleSelectedElement(1.14);

    private void ScaleSelectedElement(double factor)
    {
        if (_vm?.SelectedAnnotation is not { } sel) return;
        var before = AnnotationStore.CaptureSnapshot(sel);
        var b = sel.Bounds;
        var cx = b.X + b.Width * 0.5;
        var cy = b.Y + b.Height * 0.5;
        var nw = Math.Clamp(b.Width * factor, 0.022, 0.96);
        var nh = Math.Clamp(b.Height * factor, 0.018, 0.96);
        var nx = Math.Clamp(cx - nw * 0.5, 0.005, 0.995 - nw);
        var ny = Math.Clamp(cy - nh * 0.5, 0.005, 0.995 - nh);

        if (sel.Strokes.Count > 0 && b.Width > 0.0001 && b.Height > 0.0001)
        {
            foreach (var s in sel.Strokes)
            {
                for (var i = 0; i < s.Count; i++)
                {
                    var u = (s[i].X - b.X) / b.Width;
                    var v = (s[i].Y - b.Y) / b.Height;
                    s[i] = new NormalizedPoint(nx + u * nw, ny + v * nh, s[i].Pressure);
                }
            }
        }

        if (sel.Kind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox)
        {
            sel.FontSize = Math.Clamp(sel.FontSize * factor, AnnotationLimits.SliderMinFontSize, AnnotationLimits.MaxFontSize);
            _vm.ActiveFontSize = sel.FontSize;
        }

        sel.Bounds = new PdfNormalizedRect(nx, ny, nw, nh);
        _vm.AnnotationsStore.RecordMutation(sel, before, $"Resize {sel.DisplayKind}");
        SyncAnnotationToolUi();
    }

    private void Viewport_AnnotationDoubleClicked(AnnotationItem item)
    {
        if (_vm is null) return;
        _vm.SelectedAnnotation = item;
        _vm.IsRightPaneOpen = true;
        SyncAnnotationToolUi();

        if (SelectedTextEditorBox.Visibility == Visibility.Visible)
        {
            SelectedTextEditorBox.Focus(FocusState.Programmatic);
            SelectedTextEditorBox.SelectAll();
        }
        else if (SelectedLinkEditorBox.Visibility == Visibility.Visible)
        {
            SelectedLinkEditorBox.Focus(FocusState.Programmatic);
            SelectedLinkEditorBox.SelectAll();
        }
    }

    private void AnnotationToolBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingControls || _vm is null) return;
        if (sender is ToggleButton btn && btn.Tag is string tag)
        {
            var tool = Enum.Parse<AnnotationToolKind>(tag);
            if (tool != AnnotationToolKind.None)
            {
                var isEditTool = tool is AnnotationToolKind.Redact or AnnotationToolKind.AddText or AnnotationToolKind.Image or AnnotationToolKind.Link or AnnotationToolKind.FileAttachment;
                if (isEditTool && !_vm.Permissions.CanModify)
                {
                    btn.IsChecked = false;
                    _ = ShowInfoDialogAsync("Editing restricted", "Editing this PDF is restricted by the document's security settings.");
                    return;
                }
                if (!isEditTool && !_vm.Permissions.CanAnnotateOrFillForms)
                {
                    btn.IsChecked = false;
                    _ = ShowInfoDialogAsync("Annotations restricted", "Adding annotations is restricted by this PDF's security settings.");
                    return;
                }
            }

            if (tool != AnnotationToolKind.None && _vm.ActiveAnnotationTool == tool && btn.IsChecked == false)
                _vm.SelectAnnotationTool(AnnotationToolKind.None);
            else
                _vm.SelectAnnotationTool(tool);
            SyncAnnotationToolUi();
        }
    }

    private void GenericMenuFlyout_Opening(object sender, object e)
    {
        if (sender is MenuFlyout flyout)
            SystemEffectsService.ApplyToFlyout(flyout);
    }

    private void ShapeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not MenuFlyoutItem item || item.Tag is not string tag) return;
        var tool = Enum.Parse<AnnotationToolKind>(tag);
        var isEditTool = tool is AnnotationToolKind.Redact or AnnotationToolKind.AddText or AnnotationToolKind.Image or AnnotationToolKind.Link or AnnotationToolKind.FileAttachment;
        if (isEditTool && !_vm.Permissions.CanModify)
        {
            _ = ShowInfoDialogAsync("Editing restricted", "Editing this PDF is restricted by the document's security settings.");
            return;
        }
        if (!isEditTool && !_vm.Permissions.CanAnnotateOrFillForms)
        {
            _ = ShowInfoDialogAsync("Annotations restricted", "Adding annotations is restricted by this PDF's security settings.");
            return;
        }
        _vm.SelectAnnotationTool(tool);
        SyncAnnotationToolUi();
    }

    private void StampPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not MenuFlyoutItem item || item.Tag is not string tag) return;
        if (!_vm.Permissions.CanAnnotateOrFillForms)
        {
            _ = ShowInfoDialogAsync("Annotations restricted", "Adding annotations or stamps is restricted by this PDF's security settings.");
            return;
        }
        var parts = tag.Split(',');
        if (parts.Length == 2 && uint.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var color))
        {
            _vm.PendingStampText = parts[0];
            _vm.PendingStampColorArgb = color;
            _vm.SelectAnnotationTool(AnnotationToolKind.Stamp);
            SyncAnnotationToolUi();
        }
    }

    private async void CustomStamp_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAnnotateOrFillForms, "Adding annotations or stamps is restricted by this PDF's security settings."))
            return;
        var input = new TextBox { Header = "Stamp text", Text = _vm.PendingStampText, PlaceholderText = "e.g. PAID, URGENT, COPY" };
        input.SelectAll();
        var dlg = new ContentDialog
        {
            Title = "Custom stamp",
            Content = input,
            PrimaryButtonText = "Use stamp",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await DialogAccessibilityHelper.ShowWithFocusManagementAsync(dlg, input) == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(input.Text))
        {
            _vm.PendingStampText = input.Text.Trim().ToUpperInvariant();
            _vm.PendingStampColorArgb = _vm.ActiveAnnotationColorArgb == 0xFFFFD400 ? 0xFFD93025 : _vm.ActiveAnnotationColorArgb;
            _vm.SelectAnnotationTool(AnnotationToolKind.Stamp);
            SyncAnnotationToolUi();
        }
    }

    private void HideAnnotationsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.HideAnnotations = HideAnnotationsToggle.IsChecked == true;
        SyncAnnotationToolUi();
    }

    private void OverflowHideAnnotations_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.HideAnnotations = !_vm.HideAnnotations;
        SyncAnnotationToolUi();
    }

    private void ManageAnnotations_Click(object sender, RoutedEventArgs e)
    {
        SwitchLeftSection(LeftPaneSection.Annotations);
    }

    private async void ToolAddImageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingControls || _vm is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanModify, "Inserting images is restricted by this PDF's security settings."))
        {
            ToolAddImageBtn.IsChecked = false;
            return;
        }
        if (_vm.ActiveAnnotationTool == AnnotationToolKind.Image && ToolAddImageBtn.IsChecked == false)
        {
            _vm.SelectAnnotationTool(AnnotationToolKind.None);
            SyncAnnotationToolUi();
            return;
        }

        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.Thumbnail,
            SuggestedStartLocation = PickerLocationId.PicturesLibrary
        };
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".bmp");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));

        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            SyncAnnotationToolUi();
            return;
        }

        _vm.PendingImagePath = file.Path;
        _vm.SelectAnnotationTool(AnnotationToolKind.Image);
        SyncAnnotationToolUi();
    }

    private void FormMarkMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not MenuFlyoutItem item || item.Tag is not string sym) return;
        if (!_vm.Permissions.CanAnnotateOrFillForms)
        {
            _ = ShowInfoDialogAsync("Form filling restricted", "Filling forms or placing form marks is restricted by this PDF's security settings.");
            return;
        }
        _vm.PendingFormMarkSymbol = sym;
        _vm.SelectAnnotationTool(AnnotationToolKind.FormMark);
        SyncAnnotationToolUi();
    }

    private async void WatermarkDialog_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanModify, "Adding watermarks is restricted by this PDF's security settings."))
            return;

        var textBox = new TextBox { Header = "Watermark text", Text = "CONFIDENTIAL", PlaceholderText = "Enter watermark text" };
        var angleCombo = new ComboBox { Header = "Orientation", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        angleCombo.Items.Add("Diagonal (-40°)");
        angleCombo.Items.Add("Horizontal (0°)");
        angleCombo.Items.Add("Steep diagonal (-55°)");
        var opacitySlider = new Slider { Header = "Opacity (%)", Minimum = 10, Maximum = 80, StepFrequency = 5, Value = 22 };
        var sizeSlider = new Slider { Header = "Font size (pt)", Minimum = 18, Maximum = 96, StepFrequency = 2, Value = 48 };

        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(textBox);
        panel.Children.Add(angleCombo);
        panel.Children.Add(opacitySlider);
        panel.Children.Add(sizeSlider);

        var dlg = new ContentDialog
        {
            Title = "Add watermark",
            Content = panel,
            PrimaryButtonText = "Apply to all pages",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(textBox.Text))
        {
            var angle = angleCombo.SelectedIndex switch { 1 => 0.0, 2 => -55.0, _ => -40.0 };
            var opts = new WatermarkOptions(textBox.Text.Trim(), sizeSlider.Value, opacitySlider.Value / 100.0, angle);
            try
            {
                await _vm.ApplyDocumentTransformAsync((src, dst) => PdfDocumentEditService.ApplyWatermarkAsync(src, dst, opts, password: _vm.DocumentPassword));
            }
            catch (Exception ex)
            {
                await ShowInfoDialogAsync("Watermark failed", ex.Message);
            }
        }
    }

    private async void PageNumbersDialog_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanModify, "Adding page numbers is restricted by this PDF's security settings."))
            return;

        var posCombo = new ComboBox { Header = "Position", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        posCombo.Items.Add("Bottom center");
        posCombo.Items.Add("Bottom right");
        posCombo.Items.Add("Bottom left");
        posCombo.Items.Add("Top center");
        posCombo.Items.Add("Top right");
        posCombo.Items.Add("Top left");

        var fmtCombo = new ComboBox { Header = "Format", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 1 };
        fmtCombo.Items.Add("1, 2, 3");
        fmtCombo.Items.Add("1 / N");
        fmtCombo.Items.Add("Page 1 of N");

        var startBox = new TextBox { Header = "Start number", Text = "1" };

        var panel = new StackPanel { Spacing = 10, MinWidth = 300 };
        panel.Children.Add(posCombo);
        panel.Children.Add(fmtCombo);
        panel.Children.Add(startBox);

        var dlg = new ContentDialog
        {
            Title = "Add page numbers",
            Content = panel,
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            var start = int.TryParse(startBox.Text, out var n) && n >= 1 ? n : 1;
            var opts = new PageNumberOptions(
                (PageNumberPosition)Math.Max(0, posCombo.SelectedIndex),
                (PageNumberFormat)Math.Max(0, fmtCombo.SelectedIndex),
                start);
            try
            {
                await _vm.ApplyDocumentTransformAsync((src, dst) => PdfDocumentEditService.ApplyPageNumbersAsync(src, dst, opts, password: _vm.DocumentPassword));
            }
            catch (Exception ex)
            {
                await ShowInfoDialogAsync("Page numbers failed", ex.Message);
            }
        }
    }

    private async void HeaderFooterDialog_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanModify, "Adding headers or footers is restricted by this PDF's security settings."))
            return;

        var hLeft = new TextBox { PlaceholderText = "Header left" };
        var hCenter = new TextBox { PlaceholderText = "Header center" };
        var hRight = new TextBox { PlaceholderText = "Header right ({date})" };
        var fLeft = new TextBox { PlaceholderText = "Footer left" };
        var fCenter = new TextBox { PlaceholderText = "Footer center (Page {page} of {total})" };
        var fRight = new TextBox { PlaceholderText = "Footer right" };

        var headerRow = new Grid { ColumnSpacing = 6 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(hLeft, 0); Grid.SetColumn(hCenter, 1); Grid.SetColumn(hRight, 2);
        headerRow.Children.Add(hLeft); headerRow.Children.Add(hCenter); headerRow.Children.Add(hRight);

        var footerRow = new Grid { ColumnSpacing = 6 };
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(fLeft, 0); Grid.SetColumn(fCenter, 1); Grid.SetColumn(fRight, 2);
        footerRow.Children.Add(fLeft); footerRow.Children.Add(fCenter); footerRow.Children.Add(fRight);

        var panel = new StackPanel { Spacing = 8, MinWidth = 420 };
        panel.Children.Add(new TextBlock { Text = "Header", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(headerRow);
        panel.Children.Add(new TextBlock { Text = "Footer", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        panel.Children.Add(footerRow);
        panel.Children.Add(new TextBlock { Text = "Tokens: {page}, {total}, {date}", FontSize = 11, Opacity = 0.7 });

        var dlg = new ContentDialog
        {
            Title = "Header & footer",
            Content = panel,
            PrimaryButtonText = "Apply to all pages",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            var opts = new HeaderFooterOptions(hLeft.Text, hCenter.Text, hRight.Text, fLeft.Text, fCenter.Text, fRight.Text);
            try
            {
                await _vm.ApplyDocumentTransformAsync((src, dst) => PdfDocumentEditService.ApplyHeaderFooterAsync(src, dst, opts, password: _vm.DocumentPassword));
            }
            catch (Exception ex)
            {
                await ShowInfoDialogAsync("Header & footer failed", ex.Message);
            }
        }
    }

    private async void AttachFile_Click(object sender, RoutedEventArgs e)
    {
        await OpenAttachmentsManagerAsync(readOnly: _vm is null || _vm.ActiveMode == AppWorkspaceMode.Read || !_vm.Permissions.CanModify);
    }

    private async void Viewport_AttachmentPinClicked(string fileName)
    {
        if (_vm is null) return;
        // Read mode or modify-restricted PDF -> strictly Open/Save only; Edit & Annotate modes -> full attachment manager!
        await OpenAttachmentsManagerAsync(readOnly: _vm.ActiveMode == AppWorkspaceMode.Read || !_vm.Permissions.CanModify);
    }

    private async void Viewport_AttachmentPinMoved(string fileName, int pageIndex, double normX, double normY)
    {
        if (_vm is null || _vm.ActiveMode == AppWorkspaceMode.Read || !_vm.Permissions.CanModify) return;
        try
        {
            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfDocumentEditService.PlaceAttachmentPinAsync(src, dst, new[] { fileName }, pageIndex, normX, normY, password: _vm.DocumentPassword));
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Could not move paperclip", ex.Message);
        }
    }

    private async void Viewport_AttachmentPinDeleteRequested(string fileName)
    {
        if (_vm is null || _vm.ActiveMode == AppWorkspaceMode.Read || !_vm.Permissions.CanModify) return;
        try
        {
            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfDocumentEditService.RemoveAttachmentPinAsync(src, dst, fileName, _vm.DocumentPassword));
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Could not remove paperclip", ex.Message);
        }
    }

    private async Task OpenAttachmentsManagerAsync(bool readOnly)
    {
        if (_vm is null || XamlRoot is null) return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        while (true)
        {
            IReadOnlyList<PdfAttachmentEntry> attachments;
            try
            {
                attachments = await PdfDocumentEditService.ListAttachmentsAsync(_vm.Session.Info.FilePath, _vm.DocumentPassword);
            }
            catch
            {
                attachments = [];
            }

            string? pinTarget = null;
            string? unpinTarget = null;
            string? openTarget = null;
            string? saveTarget = null;
            string? removeTarget = null;
            ContentDialog? activeDialog = null;

            var panel = new StackPanel { Spacing = 10, MinWidth = 420, MaxWidth = 500 };
            panel.Children.Add(new TextBlock
            {
                Text = readOnly
                    ? "Open or save files attached to this PDF."
                    : "Bundle supporting files inside this PDF. Use Pin to drop a paperclip for any file onto a page, drag a paperclip to move it, or Unpin / Delete.",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.78
            });

            if (attachments.Count == 0)
            {
                panel.Children.Add(new Border
                {
                    Padding = new Thickness(16, 20, 16, 20),
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 128, 128, 128)),
                    Child = new TextBlock
                    {
                        Text = readOnly
                            ? "No files are attached to this PDF."
                            : "No files attached yet. Click Add files... to select one or more files.",
                        FontSize = 12,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                        Opacity = 0.7
                    }
                });
            }
            else
            {
                var listPanel = new StackPanel { Spacing = 6 };
                foreach (var entry in attachments)
                {
                    var fileName = entry.FileName;
                    var row = new Grid { ColumnSpacing = 6, Padding = new Thickness(10, 8, 10, 8) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var icon = new FontIcon { Glyph = "\uE723", FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
                    var infoStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                    infoStack.Children.Add(new TextBlock { Text = fileName, FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                    infoStack.Children.Add(new TextBlock { Text = entry.LocationDisplay, FontSize = 11, Opacity = 0.68 });

                    Grid.SetColumn(icon, 0);
                    Grid.SetColumn(infoStack, 1);
                    row.Children.Add(icon);
                    row.Children.Add(infoStack);

                    var colIdx = 2;
                    if (!readOnly)
                    {
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        var pinBtn = new Button { Content = entry.PageIndex.HasValue ? "Move pin" : "Pin", Padding = new Thickness(8, 4, 8, 4), FontSize = 11 };
                        ToolTipService.SetToolTip(pinBtn, "Click on any page to place this paperclip icon");
                        pinBtn.Click += (_, _) => { pinTarget = fileName; activeDialog?.Hide(); };
                        Grid.SetColumn(pinBtn, colIdx++);
                        row.Children.Add(pinBtn);

                        if (entry.PageIndex.HasValue)
                        {
                            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                            var unpinBtn = new Button { Content = "Unpin", Padding = new Thickness(8, 4, 8, 4), FontSize = 11 };
                            ToolTipService.SetToolTip(unpinBtn, "Remove paperclip icon from page (keeps attached file)");
                            unpinBtn.Click += (_, _) => { unpinTarget = fileName; activeDialog?.Hide(); };
                            Grid.SetColumn(unpinBtn, colIdx++);
                            row.Children.Add(unpinBtn);
                        }
                    }

                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var openBtn = new Button { Content = "Open", Padding = new Thickness(8, 4, 8, 4), FontSize = 11, IsEnabled = _vm.Permissions.CanCopyOrExtract };
                    openBtn.Click += (_, _) => { openTarget = fileName; activeDialog?.Hide(); };
                    Grid.SetColumn(openBtn, colIdx++);
                    row.Children.Add(openBtn);

                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var saveBtn = new Button { Content = "Save", Padding = new Thickness(8, 4, 8, 4), FontSize = 11, IsEnabled = _vm.Permissions.CanCopyOrExtract };
                    saveBtn.Click += (_, _) => { saveTarget = fileName; activeDialog?.Hide(); };
                    Grid.SetColumn(saveBtn, colIdx++);
                    row.Children.Add(saveBtn);

                    if (!readOnly)
                    {
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        var delBtn = new Button { Width = 28, Height = 26, Padding = new Thickness(0), Content = new FontIcon { Glyph = "\uE74D", FontSize = 11 } };
                        ToolTipService.SetToolTip(delBtn, "Delete attachment");
                        delBtn.Click += (_, _) => { removeTarget = fileName; activeDialog?.Hide(); };
                        Grid.SetColumn(delBtn, colIdx++);
                        row.Children.Add(delBtn);
                    }

                    listPanel.Children.Add(new Border
                    {
                        CornerRadius = new CornerRadius(6),
                        BorderThickness = new Thickness(1),
                        BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 128, 128, 128)),
                        Child = row
                    });
                }

                panel.Children.Add(new ScrollViewer { MaxHeight = 240, Content = listPanel });
            }

            activeDialog = new ContentDialog
            {
                Title = $"File attachments ({attachments.Count})",
                Content = panel,
                PrimaryButtonText = readOnly ? string.Empty : "Add files...",
                SecondaryButtonText = readOnly ? string.Empty : "Place pin",
                IsSecondaryButtonEnabled = !readOnly && attachments.Count > 0,
                CloseButtonText = "Close",
                DefaultButton = readOnly ? ContentDialogButton.Close : ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
                RequestedTheme = SystemEffectsService.EffectiveTheme
            };

            var res = await activeDialog.ShowAsync();

            if (!readOnly && !string.IsNullOrEmpty(pinTarget))
            {
                _vm.PendingPinAttachmentNames = [pinTarget];
                _vm.SelectAnnotationTool(AnnotationToolKind.FileAttachment);
                SyncAnnotationToolUi();
                return;
            }

            if (!readOnly && !string.IsNullOrEmpty(unpinTarget))
            {
                try
                {
                    var target = unpinTarget;
                    await _vm.ApplyDocumentTransformAsync((src, dst) =>
                        PdfDocumentEditService.RemoveAttachmentPinAsync(src, dst, target, _vm.DocumentPassword));
                }
                catch (Exception ex)
                {
                    await ShowInfoDialogAsync("Could not remove paperclip", ex.Message);
                }
                continue;
            }

            if (!string.IsNullOrEmpty(openTarget))
            {
                var targetName = openTarget;
                await LaunchAttachmentSafelyAsync(
                    targetName,
                    existingFilePath: null,
                    extractToPathAsync: destPath => PdfDocumentEditService.ExtractAttachmentAsync(_vm.Session.Info.FilePath, targetName, destPath, _vm.DocumentPassword));
                continue;
            }

            if (!string.IsNullOrEmpty(saveTarget))
            {
                try
                {
                    var ext = Path.GetExtension(saveTarget);
                    var savePicker = new FileSavePicker
                    {
                        SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                        SuggestedFileName = Path.GetFileNameWithoutExtension(saveTarget)
                    };
                    savePicker.FileTypeChoices.Add(string.IsNullOrEmpty(ext) ? "File" : $"{ext.TrimStart('.').ToUpperInvariant()} File", [string.IsNullOrEmpty(ext) ? ".bin" : ext]);
                    InitializeWithWindow.Initialize(savePicker, WindowNative.GetWindowHandle(window));
                    var dest = await savePicker.PickSaveFileAsync();
                    if (dest is not null)
                    {
                        await PdfDocumentEditService.ExtractAttachmentAsync(_vm.Session.Info.FilePath, saveTarget, dest.Path, _vm.DocumentPassword);
                    }
                }
                catch (Exception ex)
                {
                    await ShowInfoDialogAsync("Could not save attachment", ex.Message);
                }
                continue;
            }

            if (!readOnly && !string.IsNullOrEmpty(removeTarget))
            {
                try
                {
                    var target = removeTarget;
                    await _vm.ApplyDocumentTransformAsync((src, dst) =>
                        PdfDocumentEditService.RemoveAttachmentAsync(src, dst, target, _vm.DocumentPassword));
                }
                catch (Exception ex)
                {
                    await ShowInfoDialogAsync("Could not remove attachment", ex.Message);
                }
                continue;
            }

            if (!readOnly && res == ContentDialogResult.Primary)
            {
                try
                {
                    var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                    picker.FileTypeFilter.Add("*");
                    InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
                    var files = await picker.PickMultipleFilesAsync();
                    if (files is null || files.Count == 0) continue;

                    var paths = files.Select(f => f.Path).ToArray();
                    await _vm.ApplyDocumentTransformAsync((src, dst) =>
                        PdfDocumentEditService.AttachFilesToDocumentAsync(src, dst, paths, password: _vm.DocumentPassword));
                }
                catch (Exception ex)
                {
                    await ShowInfoDialogAsync("Attach files failed", ex.Message);
                }
                continue;
            }

            if (!readOnly && res == ContentDialogResult.Secondary && attachments.Count > 0)
            {
                var unpinned = attachments.Where(a => !a.PageIndex.HasValue).Select(a => a.FileName).ToArray();
                _vm.PendingPinAttachmentNames = unpinned.Length > 0
                    ? unpinned
                    : attachments.Select(a => a.FileName).ToArray();
                _vm.SelectAnnotationTool(AnnotationToolKind.FileAttachment);
                SyncAnnotationToolUi();
                return;
            }

            return;
        }
    }

    private async void Viewport_AttachmentSpotClicked(int pageIndex, double normX, double normY)
    {
        if (_vm is null || _vm.PendingPinAttachmentNames.Length == 0) return;
        var names = _vm.PendingPinAttachmentNames;
        _vm.PendingPinAttachmentNames = [];
        _vm.SelectAnnotationTool(AnnotationToolKind.None);
        SyncAnnotationToolUi();

        try
        {
            await _vm.ApplyDocumentTransformAsync((src, dst) =>
                PdfDocumentEditService.PlaceAttachmentPinAsync(src, dst, names, pageIndex, normX, normY, password: _vm.DocumentPassword));
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Place pin failed", ex.Message);
        }
    }

    private string FormatSecuritySummary()
    {
        if (_vm is null) return "None";
        var perms = _vm.Permissions;
        var restrictions = new List<string>();
        if (!perms.CanPrint)
            restrictions.Add("Printing");
        else if (!perms.CanHighQualityPrint)
            restrictions.Add("High-res printing");
        if (!perms.CanModify)
            restrictions.Add("Editing");
        if (!perms.CanCopyOrExtract)
            restrictions.Add("Copying");
        if (!perms.CanAnnotateOrFillForms)
            restrictions.Add("Commenting & forms");
        if (!perms.CanAssemble)
            restrictions.Add("Page assembly");

        if (!_vm.IsPasswordProtected && restrictions.Count == 0)
            return "None";

        if (restrictions.Count == 0)
            return "Password protected";

        var prefix = _vm.IsPasswordProtected ? "Password & permission restricted" : "Permission restricted";
        return $"{prefix} (Restricted: {string.Join(", ", restrictions)})";
    }

    private void UpdateSecurityBadge()
    {
        if (_vm is null)
        {
            SecurityLockBadge.Visibility = Visibility.Collapsed;
            return;
        }

        var isProtected = _vm.IsPasswordProtected || _vm.Permissions.HasAnyRestriction;
        SecurityLockBadge.Visibility = isProtected ? Visibility.Visible : Visibility.Collapsed;
        if (!isProtected) return;

        SecurityLockBadgeText.Text = _vm.Permissions.HasAnyRestriction ? "Restricted" : "Protected";
        ToolTipService.SetToolTip(SecurityLockBadge, FormatSecuritySummary());
        UpdateSecurityBadgeLayout(ActualWidth > 0 ? ActualWidth : 1200.0);
    }

    private void UpdateSecurityBadgeLayout(double toolbarWidth)
    {
        if (SecurityLockBadge is null || SecurityLockBadgeText is null) return;
        if (SecurityLockBadge.Visibility != Visibility.Visible) return;

        var collapseModes = toolbarWidth < 1080.0;
        var showLabel = toolbarWidth >= 1180.0 || (collapseModes && toolbarWidth >= 740.0);
        SecurityLockBadgeText.Visibility = showLabel ? Visibility.Visible : Visibility.Collapsed;
        SecurityLockBadge.Padding = showLabel ? new Thickness(7, 0, 7, 0) : new Thickness(5, 0, 5, 0);
    }

    private void ApplyPermissionUiState()
    {
        if (_vm is null) return;
        var perms = _vm.Permissions;

        // Print
        PrintToolbarBtn.IsEnabled = perms.CanPrint;
        OverflowPrintItem.IsEnabled = perms.CanPrint;

        // Save (disabled when document is completely read-only: no modify, annotate/forms, or page assembly)
        var canSaveEdits = perms.CanModify || perms.CanAnnotateOrFillForms || perms.CanAssemble;
        MoreMenuSaveItem.IsEnabled = canSaveEdits;
        SubToolbarSaveBtn.IsEnabled = canSaveEdits;
        InspectorSaveBtn.IsEnabled = canSaveEdits;
        OrganizeInspectorSaveBtn.IsEnabled = canSaveEdits;
        ConvertInspectorSaveBtn.IsEnabled = canSaveEdits;

        // Annotate tools
        ToolHighlightBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        ToolUnderlineBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        ToolStrikeBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        ToolAreaHighlightBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        ToolInkBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        ToolShapesBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        ToolEraserBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        ToolTextBoxBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        ToolStickyNoteBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        ToolStampBtn.IsEnabled = perms.CanAnnotateOrFillForms;

        // Edit & Fill/Sign tools
        ToolAddTextBtn.IsEnabled = perms.CanModify;
        ToolAddImageBtn.IsEnabled = perms.CanModify;
        ToolLinkBtn.IsEnabled = perms.CanModify;
        ToolRedactBtn.IsEnabled = perms.CanModify;
        ToolInsertElementsBtn.IsEnabled = perms.CanModify;
        InspectorWatermarkBtn.IsEnabled = perms.CanModify;
        InspectorPageNumBtn.IsEnabled = perms.CanModify;
        InspectorHeaderFooterBtn.IsEnabled = perms.CanModify;
        InspectorFlattenBtn.IsEnabled = perms.CanModify;
        MoreMenuFlattenItem.IsEnabled = perms.CanModify;
        ProtectMenuFlattenItem.IsEnabled = perms.CanModify;
        EditOverflowLinkItem.IsEnabled = perms.CanModify;
        EditOverflowWatermarkItem.IsEnabled = perms.CanModify;
        EditOverflowPageNumItem.IsEnabled = perms.CanModify;
        EditOverflowHeaderFooterItem.IsEnabled = perms.CanModify;
        EditOverflowRedactItem.IsEnabled = perms.CanModify;
        EditOverflowFlattenItem.IsEnabled = perms.CanModify;

        ToolFormMarksBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        ToolSignatureBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        InspectorDrawSigBtn.IsEnabled = perms.CanAnnotateOrFillForms;

        // Inspector Annotate / Edit / Sign styling controls (color swatches, sliders, eraser, signature size)
        var canStyleTools = perms.CanModify || perms.CanAnnotateOrFillForms;
        CustomColorBtn.IsEnabled = canStyleTools;
        ColorOptionsPanel.Opacity = canStyleTools ? 1.0 : 0.42;
        foreach (var swatch in new[] { SwatchYellow, SwatchOrange, SwatchGreen, SwatchTeal, SwatchCyan, SwatchBlue, SwatchIndigo, SwatchPurple, SwatchPink, SwatchRed, SwatchBrown, SwatchSlate, SwatchGray, SwatchBlack })
            swatch.IsEnabled = canStyleTools;
        AnnotStrokeSlider.IsEnabled = canStyleTools;
        StrokeWidthInput.IsEnabled = canStyleTools;
        StrokeOptionsPanel.Opacity = canStyleTools ? 1.0 : 0.42;
        AnnotOpacitySlider.IsEnabled = canStyleTools;
        OpacityInput.IsEnabled = canStyleTools;
        OpacityOptionsPanel.Opacity = canStyleTools ? 1.0 : 0.42;
        AnnotFontSizeSlider.IsEnabled = canStyleTools;
        FontSizeInput.IsEnabled = canStyleTools;
        FontSizeOptionsPanel.Opacity = canStyleTools ? 1.0 : 0.42;
        EraserStrokeModeBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        EraserBrushModeBtn.IsEnabled = perms.CanAnnotateOrFillForms;
        EraserBrushSizeSlider.IsEnabled = perms.CanAnnotateOrFillForms;
        EraserBrushSizeInput.IsEnabled = perms.CanAnnotateOrFillForms;
        EraserOptionsPanel.Opacity = perms.CanAnnotateOrFillForms ? 1.0 : 0.42;
        SigWidthSlider.IsEnabled = perms.CanAnnotateOrFillForms;
        SigSizeInput.IsEnabled = perms.CanAnnotateOrFillForms;
        SignatureOptionsPanel.Opacity = perms.CanAnnotateOrFillForms ? 1.0 : 0.42;

        // Organize tools (sub-toolbar, overflow, and Document Inspector)
        OrganizeRotateLeftBtn.IsEnabled = perms.CanAssemble;
        OrganizeRotateRightBtn.IsEnabled = perms.CanAssemble;
        OrganizeInsertBtn.IsEnabled = perms.CanAssemble;
        OrganizeDuplicateBtn.IsEnabled = perms.CanAssemble;
        OrganizeDeleteBtn.IsEnabled = perms.CanAssemble;
        OrganizeMergeBtn.IsEnabled = perms.CanAssemble;
        OrganizeExtractBtn.IsEnabled = perms.CanCopyOrExtract;
        OrganizeSplitBtn.IsEnabled = perms.CanCopyOrExtract;
        OrganizeCropBtn.IsEnabled = perms.CanModify;
        OrganizeResizeBtn.IsEnabled = perms.CanModify;
        OrganizeCompressBtn.IsEnabled = perms.CanModify;

        OrganizeOverflowExtractItem.IsEnabled = perms.CanCopyOrExtract;
        OrganizeOverflowSplitItem.IsEnabled = perms.CanCopyOrExtract;
        OrganizeOverflowMergeItem.IsEnabled = perms.CanAssemble;
        OrganizeOverflowCropItem.IsEnabled = perms.CanModify;
        OrganizeOverflowResizeItem.IsEnabled = perms.CanModify;
        OrganizeOverflowCompressItem.IsEnabled = perms.CanModify;

        foreach (var child in InspectorOrganizeOrderGrid.Children)
        {
            if (child is Button btn) btn.IsEnabled = perms.CanAssemble;
        }
        InspectorOrgMergeBtn.IsEnabled = perms.CanAssemble;
        InspectorOrgInsertBtn.IsEnabled = perms.CanAssemble;
        InspectorOrgSplitBtn.IsEnabled = perms.CanCopyOrExtract;
        InspectorOrgExtractBtn.IsEnabled = perms.CanCopyOrExtract;
        InspectorOrgCropBtn.IsEnabled = perms.CanModify;
        InspectorOrgResizeBtn.IsEnabled = perms.CanModify;
        InspectorOrgCompressBtn.IsEnabled = perms.CanModify;

        // Convert & OCR tools (Files to PDF stays enabled as it creates a new PDF)
        ConvertWordBtn.IsEnabled = perms.CanCopyOrExtract;
        ConvertExcelBtn.IsEnabled = perms.CanCopyOrExtract;
        ConvertPptBtn.IsEnabled = perms.CanCopyOrExtract;
        ConvertImagesBtn.IsEnabled = perms.CanCopyOrExtract;
        ConvertTextBtn.IsEnabled = perms.CanCopyOrExtract;
        ConvertOcrExtractBtn.IsEnabled = perms.CanCopyOrExtract;
        InspectorOcrExtractBtn.IsEnabled = perms.CanCopyOrExtract;
        ConvertOverflowOcrExtractItem.IsEnabled = perms.CanCopyOrExtract;
        ConvertSearchablePdfBtn.IsEnabled = perms.CanModify;
        InspectorOcrSearchableBtn.IsEnabled = perms.CanModify;
        ConvertOverflowOcrSearchableItem.IsEnabled = perms.CanModify;

        foreach (var child in InspectorExportGrid.Children)
        {
            if (child is Button btn) btn.IsEnabled = perms.CanCopyOrExtract;
        }

        var canRunAnyOcr = perms.CanCopyOrExtract || perms.CanModify;
        OcrLanguageCombo.IsEnabled = canRunAnyOcr;
        OcrFallbackToggle.IsEnabled = perms.CanCopyOrExtract;
    }

    private async Task<string?> PromptForOwnerPasswordAsync(string title, string message)
    {
        if (XamlRoot is null) return null;

        var passBox = new PasswordBox
        {
            Header = "Permissions (owner) password",
            PlaceholderText = "Enter owner password",
            PasswordRevealMode = PasswordRevealMode.Peek
        };
        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        panel.Children.Add(passBox);

        var dlg = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = "Continue",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        var result = await DialogAccessibilityHelper.ShowWithFocusManagementAsync(dlg, passBox);
        return result == ContentDialogResult.Primary ? passBox.Password : null;
    }

    private async void SetPassword_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        // If the document is already encrypted/restricted and we don't hold owner access, require the current owner password first.
        var effectiveCurrentPass = _vm.DocumentPassword;
        var hasOwnerAccess = await PdfDocumentEditService.HasOwnerAccessAsync(_vm.Session.Info.FilePath, effectiveCurrentPass);
        if (!hasOwnerAccess)
        {
            var entered = await PromptForOwnerPasswordAsync(
                "Owner password required",
                "This PDF already has security restrictions. Enter the current permissions (owner) password to change its protection settings.");
            if (entered is null) return;

            if (!await PdfDocumentEditService.HasOwnerAccessAsync(_vm.Session.Info.FilePath, entered))
            {
                await ShowInfoDialogAsync("Incorrect permissions password", "The password you entered does not grant owner access to modify this PDF's security settings.");
                return;
            }

            effectiveCurrentPass = entered;
        }

        var dlg = new ProtectPdfDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await DialogAccessibilityHelper.ShowWithFocusManagementAsync(dlg) != ContentDialogResult.Primary)
            return;
        if (dlg.ResultOptions is null)
            return;

        var savePicker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = $"{Path.GetFileNameWithoutExtension(_vm.DisplayTitle)}_protected"
        };
        savePicker.FileTypeChoices.Add("PDF Document", [".pdf"]);
        InitializeWithWindow.Initialize(savePicker, WindowNative.GetWindowHandle(window));
        var dest = await savePicker.PickSaveFileAsync();
        if (dest is null) return;

        try
        {
            var sourcePath = _vm.HasUnsavedChanges
                ? await _vm.PrepareCurrentPdfForExportAsync()
                : _vm.Session.Info.FilePath;

            var result = await PdfDocumentEditService.ProtectAsync(
                sourcePath,
                dest.Path,
                dlg.ResultOptions,
                currentPassword: effectiveCurrentPass);

            var encLabel = result.AppliedEncryption == PdfEncryptionAlgorithm.Aes256 ? "AES-256" : "AES-128";
            var summary = dlg.ResultOptions.HasAnyRestriction
                ? $"Saved protected PDF to \"{dest.Name}\" ({encLabel} encryption with permission restrictions)."
                : $"Saved password-protected PDF to \"{dest.Name}\" ({encLabel} encryption).";

            await ShowInfoDialogAsync("PDF protected", summary);
        }
        catch (UnauthorizedAccessException ex)
        {
            await ShowInfoDialogAsync("Owner password required", ex.Message);
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Protect PDF failed", ex.Message);
        }
    }

    private async void RemovePassword_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        var window = App.FindWindowForContent(this);
        if (window is null) return;

        var currentPass = _vm.DocumentPassword;
        var hasOwnerAccess = await PdfDocumentEditService.HasOwnerAccessAsync(_vm.Session.Info.FilePath, currentPass);
        if (!hasOwnerAccess)
        {
            var entered = await PromptForOwnerPasswordAsync(
                "Remove PDF protection",
                "Enter the permissions (owner) password to remove passwords and security restrictions from this PDF.");
            if (entered is null) return;

            if (!await PdfDocumentEditService.HasOwnerAccessAsync(_vm.Session.Info.FilePath, entered))
            {
                await ShowInfoDialogAsync("Incorrect permissions password", "The password you entered does not grant owner access to unlock this PDF.");
                return;
            }

            currentPass = entered;
        }

        var savePicker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = $"{Path.GetFileNameWithoutExtension(_vm.DisplayTitle)}_unlocked"
        };
        savePicker.FileTypeChoices.Add("PDF Document", [".pdf"]);
        InitializeWithWindow.Initialize(savePicker, WindowNative.GetWindowHandle(window));
        var dest = await savePicker.PickSaveFileAsync();
        if (dest is null) return;

        try
        {
            var result = await PdfDocumentEditService.RemoveProtectionAsync(_vm.Session.Info.FilePath, dest.Path, currentPass);
            var msg = result.UsedPageCopyFallback
                ? $"Saved unlocked PDF to \"{dest.Name}\". Note: A structural fallback was required, so interactive form fields or bookmarks may not have been preserved."
                : $"Saved unlocked PDF to \"{dest.Name}\" with forms, bookmarks, and metadata preserved.";
            await ShowInfoDialogAsync("Protection removed", msg);
        }
        catch (UnauthorizedAccessException ex)
        {
            await ShowInfoDialogAsync("Owner password required", ex.Message);
        }
        catch (Exception ex)
        {
            await ShowInfoDialogAsync("Remove protection failed", ex.Message);
        }
    }

    private async void ToolSignatureBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingControls || _vm is null) return;
        if (!await CheckPermissionAsync(_vm.Permissions.CanAnnotateOrFillForms, "Adding signatures is restricted by this PDF's security settings."))
        {
            ToolSignatureBtn.IsChecked = false;
            return;
        }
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
        if (!await CheckPermissionAsync(_vm.Permissions.CanAnnotateOrFillForms, "Adding signatures is restricted by this PDF's security settings."))
            return;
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
            _vm.UpdateSelectedAnnotationColor(argb);
            SyncAnnotationToolUi();
        }
    }

    private void AnnotStrokeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingControls) return;
        if (StrokeWidthInput is not null) StrokeWidthInput.Value = e.NewValue;
        if (_vm is null) return;
        _vm.UpdateSelectedAnnotationStrokeWidth(e.NewValue);
    }

    private void StrokeWidthInput_ValueCommitted(double val)
    {
        if (_vm is null) return;
        var clamped = Math.Clamp(Math.Round(val, 1), AnnotationLimits.MinStrokeWidth, AnnotationLimits.MaxStrokeWidth);
        _syncingControls = true;
        try
        {
            AnnotStrokeSlider.Value = Math.Clamp(clamped, AnnotStrokeSlider.Minimum, AnnotStrokeSlider.Maximum);
            StrokeWidthInput.Value = clamped;
        }
        finally
        {
            _syncingControls = false;
        }
        _vm.UpdateSelectedAnnotationStrokeWidth(clamped);
    }

    private void AnnotOpacitySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingControls) return;
        if (OpacityInput is not null) OpacityInput.Value = Math.Round(e.NewValue);
        if (_vm is null) return;
        _vm.UpdateSelectedAnnotationOpacity(e.NewValue / 100.0);
    }

    private void OpacityInput_ValueCommitted(double val)
    {
        if (_vm is null) return;
        var clamped = Math.Clamp(Math.Round(val), AnnotationLimits.MinOpacityPercent, AnnotationLimits.MaxOpacityPercent);
        _syncingControls = true;
        try
        {
            AnnotOpacitySlider.Value = Math.Clamp(clamped, AnnotOpacitySlider.Minimum, AnnotOpacitySlider.Maximum);
            OpacityInput.Value = clamped;
        }
        finally
        {
            _syncingControls = false;
        }
        _vm.UpdateSelectedAnnotationOpacity(clamped / 100.0);
    }

    private void AnnotFontSizeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingControls) return;
        if (FontSizeInput is not null) FontSizeInput.Value = Math.Round(e.NewValue);
        if (_vm is null) return;
        _vm.UpdateSelectedAnnotationFontSize(e.NewValue);
    }

    private void FontSizeInput_ValueCommitted(double val)
    {
        if (_vm is null) return;
        var clamped = Math.Clamp(Math.Round(val), AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize);
        _syncingControls = true;
        try
        {
            AnnotFontSizeSlider.Value = Math.Clamp(clamped, AnnotFontSizeSlider.Minimum, AnnotFontSizeSlider.Maximum);
            FontSizeInput.Value = clamped;
        }
        finally
        {
            _syncingControls = false;
        }
        _vm.UpdateSelectedAnnotationFontSize(clamped);
    }

    private void EraserModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not ToggleButton btn || btn.Tag is not string tag) return;
        _vm.ActiveEraserMode = tag == "Brush" ? EraserMode.Brush : EraserMode.Stroke;
        SyncAnnotationToolUi();
    }

    private void EraserBrushSizeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingControls) return;
        if (EraserBrushSizeInput is not null) EraserBrushSizeInput.Value = Math.Round(e.NewValue);
        if (_vm is null) return;
        _vm.ActiveEraserBrushSize = e.NewValue;
    }

    private void EraserBrushSizeInput_ValueCommitted(double val)
    {
        if (_vm is null) return;
        var clamped = Math.Clamp(Math.Round(val), AnnotationLimits.MinEraserBrushSize, AnnotationLimits.MaxEraserBrushSize);
        _syncingControls = true;
        try
        {
            EraserBrushSizeSlider.Value = Math.Clamp(clamped, EraserBrushSizeSlider.Minimum, EraserBrushSizeSlider.Maximum);
            EraserBrushSizeInput.Value = clamped;
        }
        finally
        {
            _syncingControls = false;
        }
        _vm.ActiveEraserBrushSize = clamped;
    }

    private void SigWidthSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingControls) return;
        if (SigSizeInput is not null) SigSizeInput.Value = Math.Round(e.NewValue);
        if (_vm is null) return;
        _vm.UpdateSelectedSignatureWidthFraction(e.NewValue / 100.0);
    }

    private void SigSizeInput_ValueCommitted(double val)
    {
        if (_vm is null) return;
        var clamped = Math.Clamp(Math.Round(val), AnnotationLimits.MinSignatureWidthPercent, AnnotationLimits.MaxSignatureWidthPercent);
        _syncingControls = true;
        try
        {
            SigWidthSlider.Value = Math.Clamp(clamped, SigWidthSlider.Minimum, SigWidthSlider.Maximum);
            SigSizeInput.Value = clamped;
        }
        finally
        {
            _syncingControls = false;
        }
        _vm.UpdateSelectedSignatureWidthFraction(clamped / 100.0);
    }

    private void UndoAnnot_Click(object sender, RoutedEventArgs e) => Undo();
    private void RedoAnnot_Click(object sender, RoutedEventArgs e) => Redo();
    private void SavePdf_Click(object sender, RoutedEventArgs e) { if (_vm is not null) SaveRequested?.Invoke(_vm); }
    private void FlattenPdf_Click(object sender, RoutedEventArgs e) { if (_vm is not null) FlattenRequested?.Invoke(_vm); }

    private void PrevPage_Click(object sender, RoutedEventArgs e) => _vm?.PreviousPage();
    private void NextPage_Click(object sender, RoutedEventArgs e) => _vm?.NextPage();

    private void PageNumberBox_GotFocus(object sender, RoutedEventArgs e) => PageNumberBox.SelectAll();

    private void CommitPageNumber(bool forceNavigate = true)
    {
        if (_vm is null) return;
        if (int.TryParse(PageNumberBox.Text, out var page) &&
            (forceNavigate || page != _vm.CurrentPageNumber))
        {
            _vm.NavigateToPage(page);
        }
        PageNumberBox.Text = _vm.CurrentPageNumber.ToString();
    }

    private void PageNumberBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            CommitPageNumber(forceNavigate: true);
            Viewport.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
    }

    private void PageNumberBox_LostFocus(object sender, RoutedEventArgs e) => CommitPageNumber(forceNavigate: false);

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

    private void ViewModeHideAnnotationsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingControls || _vm is null) return;
        _vm.HideAnnotations = ViewModeHideAnnotationsToggle.IsOn;
        SyncAnnotationToolUi();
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

    private async void Viewport_AddTextSpotClicked(int pageIndex, PdfNormalizedRect rect)
    {
        if (_vm is null || XamlRoot is null || !_vm.Permissions.CanModify) return;
        var input = new TextBox
        {
            Header = $"Add text on page {pageIndex + 1}",
            PlaceholderText = "Type text to insert onto the page...",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 96
        };

        var dlg = new ContentDialog
        {
            Title = "Add text",
            Content = input,
            PrimaryButtonText = "Insert",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(input.Text))
        {
            _vm.AddDirectText(pageIndex, rect, input.Text);
        }
    }

    private async void Viewport_ExistingTextLineClicked(int pageIndex, PdfNormalizedRect bounds, string existingText, double estimatedFontSize)
    {
        if (_vm is null || XamlRoot is null || !_vm.Permissions.CanModify) return;
        var input = new TextBox
        {
            Header = $"Edit text on page {pageIndex + 1}",
            Text = existingText,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 96
        };
        input.SelectAll();

        var dlg = new ContentDialog
        {
            Title = "Edit saved text",
            Content = input,
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.Equals(input.Text, existingText, StringComparison.Ordinal))
        {
            var replacement = new AnnotationItem
            {
                PageIndex = pageIndex,
                Kind = AnnotationToolKind.AddText,
                Bounds = bounds,
                ColorArgb = _vm.ActiveAnnotationColorArgb == 0xFFFFD400 ? 0xFF141416 : _vm.ActiveAnnotationColorArgb,
                FontSize = Math.Clamp(estimatedFontSize, AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize),
                Opacity = 1.0,
                BackgroundCoverArgb = 0xFFFFFFFF,
                Text = input.Text.Trim()
            };
            _vm.AnnotationsStore.Add(replacement);
            _vm.SelectedAnnotation = replacement;
            SyncAnnotationToolUi();
        }
    }

    private void Viewport_ImageRectDragged(int pageIndex, PdfNormalizedRect rect)
    {
        if (_vm is null || !_vm.Permissions.CanModify || string.IsNullOrWhiteSpace(_vm.PendingImagePath)) return;
        _vm.PlaceImage(pageIndex, rect, _vm.PendingImagePath);
        _vm.SelectAnnotationTool(AnnotationToolKind.None);
        if (_vm.AnnotationsStore.Count > 0)
            _vm.SelectedAnnotation = _vm.AnnotationsStore.Items[^1];
        SyncAnnotationToolUi();
    }

    private async void Viewport_LinkRectDragged(int pageIndex, PdfNormalizedRect rect)
    {
        if (_vm is null || XamlRoot is null) return;

        var typeCombo = new ComboBox { Header = "Link type", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        typeCombo.Items.Add("Web URL (https://...)");
        typeCombo.Items.Add($"Go to page (1–{_vm.PageCount})");

        var valueBox = new TextBox { Header = "Destination", PlaceholderText = "https://example.com" };
        var displayBox = new TextBox
        {
            Header = "Display text (optional)",
            PlaceholderText = "Leave blank to show nothing"
        };
        var showDestCheck = new CheckBox
        {
            Content = "Show entered link as text",
            IsChecked = false
        };

        showDestCheck.Checked += (_, _) => displayBox.IsEnabled = false;
        showDestCheck.Unchecked += (_, _) => displayBox.IsEnabled = true;

        typeCombo.SelectionChanged += (_, _) =>
        {
            valueBox.PlaceholderText = typeCombo.SelectedIndex == 0 ? "https://example.com" : "Enter page number (e.g. 2)";
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(typeCombo);
        panel.Children.Add(valueBox);
        panel.Children.Add(displayBox);
        panel.Children.Add(showDestCheck);

        var dlg = new ContentDialog
        {
            Title = "Add link",
            Content = panel,
            PrimaryButtonText = "Add link",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(valueBox.Text))
        {
            var useDestAsText = showDestCheck.IsChecked == true;
            if (typeCombo.SelectedIndex == 0)
            {
                var rawUrl = valueBox.Text.Trim();
                var url = rawUrl.Contains("://", StringComparison.Ordinal) ? rawUrl : "https://" + rawUrl;
                var visibleText = useDestAsText ? rawUrl : displayBox.Text;
                _vm.AddLink(pageIndex, rect, url, null, visibleText);
            }
            else if (int.TryParse(valueBox.Text.Trim(), out var targetPage))
            {
                var idx = Math.Clamp(targetPage - 1, 0, Math.Max(0, _vm.PageCount - 1));
                var visibleText = useDestAsText ? $"Page {idx + 1}" : displayBox.Text;
                _vm.AddLink(pageIndex, rect, null, idx, visibleText);
            }
        }
    }

    private void Viewport_StampSpotClicked(int pageIndex, double normX, double normY)
    {
        if (_vm is null) return;
        _vm.PlaceStamp(pageIndex, normX, normY, _vm.PendingStampText, _vm.PendingStampColorArgb);
    }

    private void Viewport_FormMarkSpotClicked(int pageIndex, double normX, double normY)
    {
        if (_vm is null || !_vm.Permissions.CanAnnotateOrFillForms) return;
        _vm.PlaceFormMark(pageIndex, normX, normY, _vm.PendingFormMarkSymbol);
    }

    private async void Viewport_SignatureSpotClicked(int pageIndex, double normX, double normY)
    {
        if (_vm is null || !_vm.Permissions.CanAnnotateOrFillForms) return;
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

    private FlyoutBase? _activeTextSelectionFlyout;

    private void Viewport_PageContextMenuRequested(int pageIndex, UIElement target, Windows.Foundation.Point position)
    {
        if (_vm is null) return;
        if (Viewport.HasTextSelection)
        {
            Viewport_TextSelectionContextMenuRequested(pageIndex, target, position, FlyoutPlacementMode.Top, default);
            return;
        }
        _activeTextSelectionFlyout?.Hide();
        var flyout = ContextMenuBuilder.BuildDocumentPageMenu(_vm, pageIndex, CreateDocumentContextMenuActions(pageIndex));
        flyout.ShowAt(target, new FlyoutShowOptions { Position = position });
    }

    private void Viewport_TextSelectionContextMenuDismissRequested()
    {
        _activeTextSelectionFlyout?.Hide();
    }

    private void Viewport_TextSelectionContextMenuRequested(
        int pageIndex,
        UIElement target,
        Windows.Foundation.Point position,
        FlyoutPlacementMode placement,
        Windows.Foundation.Rect exclusionRect)
    {
        if (_vm is null || !Viewport.HasTextSelection) return;
        _activeTextSelectionFlyout?.Hide();
        var flyout = ContextMenuBuilder.BuildTextSelectionMenu(CreateDocumentContextMenuActions(pageIndex), _vm.Permissions);
        _activeTextSelectionFlyout = flyout;
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeTextSelectionFlyout, flyout))
                _activeTextSelectionFlyout = null;
        };
        var options = new FlyoutShowOptions
        {
            Position = position,
            Placement = placement,
            ShowMode = FlyoutShowMode.Transient
        };
        if (exclusionRect.Width > 0 && exclusionRect.Height > 0)
            options.ExclusionRect = exclusionRect;
        flyout.ShowAt(target, options);
    }

    private void Viewport_AnnotationContextMenuRequested(AnnotationItem item, UIElement target, Windows.Foundation.Point position)
    {
        if (_vm is null) return;
        var flyout = ContextMenuBuilder.BuildAnnotationMenu(_vm, item, CreateDocumentContextMenuActions(item.PageIndex));
        flyout.ShowAt(target, new FlyoutShowOptions { Position = position });
    }

    private DocumentContextMenuActions CreateDocumentContextMenuActions(int pageIndex) => new()
    {
        Undo = Undo,
        Redo = Redo,
        DeleteSelected = () => TryDeleteSelectedAnnotation(),
        DuplicateSelected = () =>
        {
            if (_vm?.SelectedAnnotation is { } sel)
            {
                _vm.DuplicateAnnotation(sel);
                SyncAnnotationToolUi();
            }
        },
        EditSelectedText = () =>
        {
            if (_vm?.SelectedAnnotation is { } sel)
                Viewport_AnnotationDoubleClicked(sel);
        },
        SetSelectedColor = argb =>
        {
            _vm?.UpdateSelectedAnnotationColor(argb);
            SyncAnnotationToolUi();
        },
        SetSelectedOpacity = opacity =>
        {
            _vm?.UpdateSelectedAnnotationOpacity(opacity);
            SyncAnnotationToolUi();
        },
        SetSelectedFontSize = fontSize =>
        {
            _vm?.UpdateSelectedAnnotationFontSize(fontSize);
            SyncAnnotationToolUi();
        },
        RotateSelectedBy = delta =>
        {
            if (_vm?.SelectedAnnotation is not { } sel || !AnnotationRotationMath.IsRotatableKind(sel.Kind)) return;
            var snap = AnnotationStore.CaptureSnapshot(sel);
            sel.RotationDegrees = AnnotationRotationMath.NormalizeAngle(sel.RotationDegrees + delta);
            _vm.AnnotationsStore.RecordMutation(sel, snap, $"Rotate {sel.DisplayKind}");
        },
        ResetSelectedRotation = () =>
        {
            if (_vm?.SelectedAnnotation is not { } sel || !AnnotationRotationMath.IsRotatableKind(sel.Kind)) return;
            if (Math.Abs(sel.RotationDegrees) < 0.05) return;
            var snap = AnnotationStore.CaptureSnapshot(sel);
            sel.RotationDegrees = 0.0;
            _vm.AnnotationsStore.RecordMutation(sel, snap, $"Reset {sel.DisplayKind} rotation");
        },
        SelectTool = tool =>
        {
            if (_vm is null) return;
            _vm.SelectAnnotationTool(tool);
            SyncAnnotationToolUi();
        },
        SwitchMode = ApplyWorkspaceMode,
        RotatePageLeft = () => _ = ExecuteRotatePagesAsync(new[] { pageIndex }, -90),
        RotatePageRight = () => _ = ExecuteRotatePagesAsync(new[] { pageIndex }, 90),
        Print = () => Print_Click(this, new RoutedEventArgs()),
        ResetZoom = ResetZoom,
        CopyPageText = () => CopyPageTextToClipboard(pageIndex),
        CopyAllDocumentText = CopyAllDocumentTextToClipboard,
        HasTextSelection = Viewport.HasTextSelection,
        CopySelectedText = () => Viewport.CopySelectedText(),
        HighlightSelectedText = () => ApplyMarkupToSelectedText(AnnotationToolKind.Highlight),
        UnderlineSelectedText = () => ApplyMarkupToSelectedText(AnnotationToolKind.Underline),
        StrikethroughSelectedText = () => ApplyMarkupToSelectedText(AnnotationToolKind.Strikethrough),
        SelectAllPageText = () => Viewport.SelectAllTextOnCurrentPage(),
        ClearTextSelection = () => Viewport.ClearTextSelection(),
        AddBookmark = () => AddBookmark_Click(this, new RoutedEventArgs()),
        Search = OpenAndFocusSearch,
        ToggleFullScreen = () => ToggleFullScreenRequested?.Invoke(),
        StartSlideshow = () => StartSlideshowRequested?.Invoke(),
        DocumentProperties = () => DocumentProperties_Click(this, new RoutedEventArgs()),
        MergePdfs = () => OrganizeMerge_Click(this, new RoutedEventArgs()),
        SplitPdf = () => OrganizeSplit_Click(this, new RoutedEventArgs()),
        CompressPdf = () => OrganizeCompress_Click(this, new RoutedEventArgs()),
        InsertBlankPage = () => OrganizeInsertBlank_Click(this, new RoutedEventArgs()),
        InsertFromPdf = () => OrganizeInsertPdf_Click(this, new RoutedEventArgs()),
        DeleteCurrentPage = () => _ = ExecuteDeletePagesAsync(new[] { pageIndex }),
        ExtractPages = () => _ = ShowExtractDialogAsync(new[] { pageIndex }),
        CropPages = () => OrganizeCrop_Click(this, new RoutedEventArgs()),
        ResizePages = () => OrganizeResize_Click(this, new RoutedEventArgs()),
        OcrExtract = () => ConvertOcrExtract_Click(this, new RoutedEventArgs()),
        OcrMakeSearchable = () => ConvertMakeSearchable_Click(this, new RoutedEventArgs()),
        AddTextTool = () =>
        {
            if (_vm is null) return;
            ApplyWorkspaceMode(AppWorkspaceMode.Edit);
            _vm.SelectAnnotationTool(AnnotationToolKind.AddText);
            SyncAnnotationToolUi();
        },
        AddImageTool = () => ToolAddImageBtn_Click(this, new RoutedEventArgs()),
        AddLinkTool = () =>
        {
            if (_vm is null) return;
            if (!_vm.Permissions.CanModify)
            {
                _ = CheckPermissionAsync(false, "Adding links is restricted by this PDF's security settings.");
                return;
            }
            ApplyWorkspaceMode(AppWorkspaceMode.Edit);
            _vm.SelectAnnotationTool(AnnotationToolKind.Link);
            SyncAnnotationToolUi();
        },
        AddSignatureTool = () => ToolSignatureBtn_Click(this, new RoutedEventArgs()),
        AddRedactTool = () =>
        {
            if (_vm is null) return;
            if (!_vm.Permissions.CanModify)
            {
                _ = CheckPermissionAsync(false, "Redacting or modifying content is restricted by this PDF's security settings.");
                return;
            }
            ApplyWorkspaceMode(AppWorkspaceMode.Edit);
            _vm.SelectAnnotationTool(AnnotationToolKind.Redact);
            SyncAnnotationToolUi();
        },
        AttachFile = () => AttachFile_Click(this, new RoutedEventArgs()),
        ConvertToWord = () => ConvertToWord_Click(this, new RoutedEventArgs()),
        ConvertToExcel = () => ConvertToExcel_Click(this, new RoutedEventArgs()),
        ConvertToPowerPoint = () => ConvertToPowerPoint_Click(this, new RoutedEventArgs()),
        ConvertToPng = () => ConvertToPng_Click(this, new RoutedEventArgs()),
        ConvertToJpeg = () => ConvertToJpeg_Click(this, new RoutedEventArgs()),
        ConvertToRtf = () => ConvertToRtf_Click(this, new RoutedEventArgs()),
        ConvertToHtml = () => ConvertToHtml_Click(this, new RoutedEventArgs()),
        ConvertToXml = () => ConvertToXml_Click(this, new RoutedEventArgs()),
        ConvertToText = () => ConvertToText_Click(this, new RoutedEventArgs())
    };

    private void ApplyMarkupToSelectedText(AnnotationToolKind kind)
    {
        if (_vm is null || !Viewport.HasTextSelection) return;
        if (!_vm.Permissions.CanAnnotateOrFillForms)
        {
            _ = ShowInfoDialogAsync("Annotations restricted", "Adding annotations is restricted by this PDF's security settings.");
            return;
        }
        var rects = Viewport.SelectedTextRects;
        if (rects.Count == 0) return;

        var minX = rects.Min(r => r.X);
        var minY = rects.Min(r => r.Y);
        var maxX = rects.Max(r => r.X + r.Width);
        var maxY = rects.Max(r => r.Y + r.Height);

        _vm.AnnotationsStore.Add(new AnnotationItem
        {
            PageIndex = Viewport.SelectedTextPageIndex,
            Kind = kind,
            Bounds = new PdfNormalizedRect(minX, minY, Math.Max(0.005, maxX - minX), Math.Max(0.005, maxY - minY)),
            ColorArgb = _vm.ActiveAnnotationColorArgb,
            StrokeWidth = _vm.ActiveStrokeWidth,
            Opacity = _vm.ActiveAnnotationOpacity,
            Text = Viewport.SelectedText,
            TextRects = [.. rects]
        });

        Viewport.ClearTextSelection();
    }

    private void CopyPageTextToClipboard(int pageIndex)
    {
        if (_vm is null || pageIndex < 0 || pageIndex >= _vm.PageCount) return;
        if (!_vm.Permissions.CanCopyOrExtract)
        {
            _ = ShowInfoDialogAsync("Copy restricted", "Copying or extracting text is restricted by this PDF's security settings.");
            return;
        }
        try
        {
            var res = _vm.Session.GetTextSelection(pageIndex, 0, 0, 1, 1);
            if (!string.IsNullOrWhiteSpace(res.SelectedText))
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(res.SelectedText);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                if (res.HasSuspectTextEncoding)
                    SystemEffectsService.ApplyToFloatingSurface(OcrHintBanner);
        OcrHintBanner.Visibility = Visibility.Visible;
            }
        }
        catch { }
    }

    private void CopyAllDocumentTextToClipboard()
    {
        if (_vm is null || _vm.PageCount == 0) return;
        if (!_vm.Permissions.CanCopyOrExtract)
        {
            _ = ShowInfoDialogAsync("Copy restricted", "Copying or extracting text is restricted by this PDF's security settings.");
            return;
        }
        try
        {
            var sb = new System.Text.StringBuilder();
            var anySuspect = false;
            for (var i = 0; i < _vm.PageCount; i++)
            {
                var res = _vm.Session.GetTextSelection(i, 0, 0, 1, 1);
                if (res.HasSuspectTextEncoding) anySuspect = true;
                if (!string.IsNullOrWhiteSpace(res.SelectedText))
                {
                    if (sb.Length > 0) sb.AppendLine().AppendLine();
                    sb.AppendLine(res.SelectedText);
                }
            }
            if (sb.Length > 0)
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(sb.ToString());
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                if (anySuspect)
                    SystemEffectsService.ApplyToFloatingSurface(OcrHintBanner);
        OcrHintBanner.Visibility = Visibility.Visible;
            }
        }
        catch { }
    }

    public void TriggerAddBookmark() => AddBookmark_Click(this, new RoutedEventArgs());
    public void TriggerDocumentProperties() => DocumentProperties_Click(this, new RoutedEventArgs());
    public void TriggerDeleteCurrentPage()
    {
        if (_vm is null || _vm.PageCount == 0) return;
        var pageIdx = Math.Clamp(_vm.CurrentPageNumber - 1, 0, _vm.PageCount - 1);
        _ = ExecuteDeletePagesAsync(new[] { pageIdx });
    }
    public void TriggerExtractPages()
    {
        if (_vm is null || _vm.PageCount == 0) return;
        var pageIdx = Math.Clamp(_vm.CurrentPageNumber - 1, 0, _vm.PageCount - 1);
        _ = ShowExtractDialogAsync(new[] { pageIdx });
    }
    public void TriggerCropPages() => OrganizeCrop_Click(this, new RoutedEventArgs());
    public void TriggerResizePages() => OrganizeResize_Click(this, new RoutedEventArgs());
    public void TriggerOcrPages() => ConvertMakeSearchable_Click(this, new RoutedEventArgs());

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

    private async void DocumentProperties_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;

        var info = _vm.Session.Info;

        StackPanel MakeField(string label, string value)
        {
            var sp = new StackPanel { Spacing = 3 };
            sp.Children.Add(new TextBlock { Text = label, FontSize = 12, Opacity = 0.68 });
            sp.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(value) ? "—" : value,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
            return sp;
        }

        var pageSizeDisplay = "—";
        if (_vm.Session.Pages.Count > 0)
        {
            var p0 = _vm.Session.Pages[0];
            var wIn = p0.WidthPoints / 72.0;
            var hIn = p0.HeightPoints / 72.0;
            pageSizeDisplay = $"{wIn:0.0} × {hIn:0.0} in ({p0.WidthPoints * 25.4 / 72.0:0} × {p0.HeightPoints * 25.4 / 72.0:0} mm)";
        }

        var fileSizeFull = $"{_vm.FileSizeDisplay} ({info.FileSizeBytes:N0} bytes)";
        var modifiedDisplay = _vm.IsUnsavedDraft
            ? "Unsaved draft"
            : (info.LastModifiedUtc.HasValue ? info.LastModifiedUtc.Value.ToLocalTime().ToString("g") : "—");
        var securityDisplay = FormatSecuritySummary();
        var locationDisplay = _vm.IsUnsavedDraft ? "Unsaved draft (not yet saved to disk)" : _vm.ActiveFilePath;

        var grid = new Grid { ColumnSpacing = 28, RowSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var r = 0; r < 7; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        void Place(int row, int col, FrameworkElement el)
        {
            Grid.SetRow(el, row);
            Grid.SetColumn(el, col);
            grid.Children.Add(el);
        }

        Place(0, 0, MakeField("Title", info.Title ?? Path.GetFileNameWithoutExtension(_vm.DisplayTitle)));
        Place(0, 1, MakeField("File name", _vm.DisplayTitle));
        Place(1, 0, MakeField("Author", info.Author ?? "—"));
        Place(1, 1, MakeField("Pages", _vm.PageCount.ToString()));
        Place(2, 0, MakeField("Subject", info.Subject ?? "—"));
        Place(2, 1, MakeField("File size", fileSizeFull));
        Place(3, 0, MakeField("Keywords", info.Keywords ?? "—"));
        Place(3, 1, MakeField("Page size", pageSizeDisplay));
        Place(4, 0, MakeField("Application", info.Creator ?? "—"));
        Place(4, 1, MakeField("Notes & annotations", _vm.Annotations.Count.ToString()));
        Place(5, 0, MakeField("PDF producer", info.Producer ?? "—"));
        Place(5, 1, MakeField("Security", securityDisplay));
        Place(6, 0, MakeField("Item type", ".pdf"));
        Place(6, 1, MakeField("Modified", modifiedDisplay));

        var rootPanel = new StackPanel { Spacing = 14, MinWidth = 460, MaxWidth = 520 };
        rootPanel.Children.Add(grid);

        var locationSection = MakeField("File location", locationDisplay);
        rootPanel.Children.Add(locationSection);

        if (!_vm.IsUnsavedDraft && File.Exists(_vm.ActiveFilePath))
        {
            var openLocPath = _vm.ActiveFilePath;
            var openLocLink = new HyperlinkButton
            {
                Content = "Open file location",
                Padding = new Thickness(0, 2, 0, 2),
                Margin = new Thickness(0, -4, 0, 0)
            };
            openLocLink.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{openLocPath}\"") { UseShellExecute = true }); } catch { }
            };
            rootPanel.Children.Add(openLocLink);
        }

        var dlg = new ContentDialog
        {
            Title = "Properties",
            Content = rootPanel,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };

        await dlg.ShowAsync();
    }

    private async Task ShowInfoDialogAsync(string title, string message)
    {
        if (XamlRoot is null) return;
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "OK",
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };
        await DialogAccessibilityHelper.ShowWithFocusManagementAsync(dlg);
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

    public void EnterFillFormMode()
    {
        if (_vm is null) return;
        _formBannerDismissed = false;
        ApplyWorkspaceMode(AppWorkspaceMode.Edit);
        UpdateFormUiState();

        if (_vm.FormFields.Count > 0)
        {
            _pendingFocusFormOnLoad = false;
            _vm.HighlightFormFields = true;
            _vm.RefreshInteractiveOverlays();
            _vm.FocusNextFormField(+1);
        }
        else
        {
            // Wait in case async metadata is still loading; also ready for flat-form Add Text
            _pendingFocusFormOnLoad = true;
            _vm.SelectAnnotationTool(AnnotationToolKind.AddText);
            SyncAnnotationToolUi();
        }
    }

    private void OnViewModelFormFieldsLoaded()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateFormUiState();
            if (_pendingFocusFormOnLoad && _vm is not null && _vm.FormFields.Count > 0)
            {
                _pendingFocusFormOnLoad = false;
                _vm.SelectAnnotationTool(AnnotationToolKind.None);
                SyncAnnotationToolUi();
                _vm.HighlightFormFields = true;
                _vm.RefreshInteractiveOverlays();
                _vm.FocusNextFormField(+1);
            }
        });
    }

    private void UpdateFormUiState()
    {
        if (_vm is null) return;
        var count = _vm.FormFields.Count;
        var hasForms = count > 0;
        var inOrganize = _vm.ActiveMode == AppWorkspaceMode.Organize;

        FormNextFieldMenuItem.IsEnabled = hasForms;
        FormClearAllMenuItem.IsEnabled = hasForms;
        FormHighlightFieldsMenuItem.IsEnabled = hasForms;
        FormHighlightFieldsMenuItem.IsChecked = _vm.HighlightFormFields;

        InteractiveFormInspectorCard.Visibility = hasForms && !inOrganize ? Visibility.Visible : Visibility.Collapsed;
        InspectorFormCountBadge.Text = count == 1 ? "1 field" : $"{count} fields";

        _syncingControls = true;
        InspectorHighlightFieldsToggle.IsOn = _vm.HighlightFormFields;
        _syncingControls = false;

        var showBanner = hasForms && !inOrganize && !_formBannerDismissed;
        if (showBanner)
            SystemEffectsService.ApplyToFloatingSurface(FormDetectedBanner);
        FormDetectedBanner.Visibility = showBanner
            ? Visibility.Visible
            : Visibility.Collapsed;
        FormDetectedBannerText.Text = count == 1
            ? "Fillable form detected (1 field)"
            : $"Fillable form detected ({count} fields)";
    }

    private void FormNextField_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _vm.FormFields.Count == 0) return;
        if (_vm.ActiveMode == AppWorkspaceMode.Organize)
            ApplyWorkspaceMode(AppWorkspaceMode.Edit);
        _vm.FocusNextFormField(+1);
    }

    private void FormPrevField_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _vm.FormFields.Count == 0) return;
        if (_vm.ActiveMode == AppWorkspaceMode.Organize)
            ApplyWorkspaceMode(AppWorkspaceMode.Edit);
        _vm.FocusNextFormField(-1);
    }

    private void FormHighlightToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.ToggleHighlightFormFields();
        UpdateFormUiState();
    }

    private void InspectorHighlightFieldsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingControls || _vm is null) return;
        _vm.HighlightFormFields = InspectorHighlightFieldsToggle.IsOn;
        _vm.RefreshInteractiveOverlays();
        FormHighlightFieldsMenuItem.IsChecked = _vm.HighlightFormFields;
    }

    private async void FormClearAll_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _vm.FormFields.Count == 0 || XamlRoot is null) return;
        var dlg = new ContentDialog
        {
            Title = "Clear all form fields?",
            Content = "This clears every editable field in this form. Save the PDF afterwards to keep the cleared form.",
            PrimaryButtonText = "Clear form",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
            RequestedTheme = SystemEffectsService.EffectiveTheme
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            _vm.ClearAllFormFields();
        }
    }

    private void DismissFormBanner_Click(object sender, RoutedEventArgs e)
    {
        _formBannerDismissed = true;
        FormDetectedBanner.Visibility = Visibility.Collapsed;
    }

    private void PrevMatch_Click(object sender, RoutedEventArgs e) => _vm?.PreviousSearchMatch();
    private void NextMatch_Click(object sender, RoutedEventArgs e) => _vm?.NextSearchMatch();
}
