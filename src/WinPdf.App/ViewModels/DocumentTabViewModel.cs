using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;

namespace WinPdf.App.ViewModels;

public sealed partial class DocumentTabViewModel : TabItemViewModelBase
{
    private CancellationTokenSource? _searchCts;
    private readonly string? _draftCachePath;
    private bool _disposed;

    public DocumentTabViewModel(
        PdfiumDocumentSession session,
        bool isUnsavedDraft = false,
        string? displayTitle = null)
    {
        Session = session;
        Cache = new ViewportPageCache(session, prefetchMargin: 2);
        IsUnsavedDraft = isUnsavedDraft;
        _draftCachePath = isUnsavedDraft ? session.Info.FilePath : null;
        DisplayTitle = string.IsNullOrWhiteSpace(displayTitle) ? session.Info.FileName : displayTitle;
        SavedFilePath = isUnsavedDraft ? null : session.Info.FilePath;
        IconGlyph = "\uEA90";

        UpdateHeader();

        // Apply user's default reading preferences from Settings
        var prefs = AppSettingsStore.Current;
        ReadingTheme = prefs.DefaultReadingTheme;
        LayoutMode = prefs.DefaultLayoutMode;
        IsVerticalScrolling = prefs.DefaultVerticalScrolling;
        ZoomFactor = prefs.DefaultZoom == DefaultZoomPreference.Zoom125 ? 1.25f : 1.0f;

        PageCount = session.PageCount;
        CurrentPageNumber = session.PageCount > 0 ? 1 : 0;

        for (var i = 0; i < session.Pages.Count; i++)
        {
            Thumbnails.Add(new PageThumbnailItem(i, session.Pages[i].AspectRatio));
        }

        LoadUserBookmarks();
        _ = LoadDocumentMetadataAsync();
    }

    public PdfiumDocumentSession Session { get; }
    public ViewportPageCache Cache { get; }

    public ObservableCollection<PageThumbnailItem> Thumbnails { get; } = [];
    public ObservableCollection<PdfBookmarkNode> Bookmarks { get; } = [];
    public ObservableCollection<UserBookmarkEntry> UserBookmarks { get; } = [];
    public ObservableCollection<PdfAnnotationSummary> Annotations { get; } = [];
    public ObservableCollection<SearchMatch> SearchMatches { get; } = [];
    public ObservableCollection<PdfInteractiveFormField> FormFields { get; } = [];
    public ObservableCollection<PdfCommentDraft> PendingComments { get; } = [];

    [ObservableProperty]
    public partial bool IsUnsavedDraft { get; set; }

    [ObservableProperty]
    public partial bool IsDirty { get; set; }

    [ObservableProperty]
    public partial bool IsCommentToolActive { get; set; }

    [ObservableProperty]
    public partial string DisplayTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? SavedFilePath { get; set; }

    public bool HasUnsavedChanges => IsUnsavedDraft || IsDirty;
    public string ActiveFilePath => SavedFilePath ?? Session.Info.FilePath;

    [ObservableProperty]
    public partial AppWorkspaceMode ActiveMode { get; set; } = AppWorkspaceMode.Read;

    [ObservableProperty]
    public partial LeftPaneSection LeftSection { get; set; } = LeftPaneSection.Thumbnails;

    [ObservableProperty]
    public partial bool IsLeftPaneOpen { get; set; } = true;

    [ObservableProperty]
    public partial bool IsRightPaneOpen { get; set; }

    [ObservableProperty]
    public partial bool IsSearchOpen { get; set; }

    [ObservableProperty]
    public partial int CurrentPageNumber { get; set; }

    [ObservableProperty]
    public partial int PageCount { get; set; }

    [ObservableProperty]
    public partial float ZoomFactor { get; set; } = 1.0f;

    [ObservableProperty]
    public partial int RotationSteps { get; set; }

    [ObservableProperty]
    public partial ReadingTheme ReadingTheme { get; set; } = ReadingTheme.Light;

    [ObservableProperty]
    public partial ReadingColorPalette CustomColorPalette { get; set; } = ReadingColorPalette.DefaultCustom;

    [ObservableProperty]
    public partial PageLayoutMode LayoutMode { get; set; } = PageLayoutMode.Single;

    [ObservableProperty]
    public partial bool IsVerticalScrolling { get; set; } = true;

    [ObservableProperty]
    public partial bool CropMargins { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool SearchMatchCase { get; set; }

    [ObservableProperty]
    public partial bool SearchMatchWholeWord { get; set; }

    [ObservableProperty]
    public partial bool IsSearching { get; set; }

    [ObservableProperty]
    public partial int ActiveSearchMatchIndex { get; set; } = -1;

    [ObservableProperty]
    public partial PdfAnnotationSummary? FocusedAnnotation { get; set; }

    public string ZoomPercentText => $"{Math.Round(ZoomFactor * 100)}%";

    public string SearchStatusText =>
        IsSearching ? "Searching..." :
        SearchMatches.Count == 0 ? (string.IsNullOrWhiteSpace(SearchQuery) ? string.Empty : "0 matches") :
        $"{ActiveSearchMatchIndex + 1} / {SearchMatches.Count}";

    public string FileSizeDisplay
    {
        get
        {
            var bytes = Session.Info.FileSizeBytes;
            if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
            if (bytes >= 1024) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes} B";
        }
    }

    public event Action<int>? NavigationRequested;
    public event Action<SearchMatch>? SearchMatchFocused;
    public event Action<PdfAnnotationSummary>? AnnotationFocused;
    public event Action? VisualOptionsChanged;
    public event Action? LayoutOptionsChanged;
    public event Action? InteractiveOverlaysChanged;

    partial void OnIsUnsavedDraftChanged(bool value) => UpdateHeader();
    partial void OnIsDirtyChanged(bool value) => UpdateHeader();
    partial void OnDisplayTitleChanged(string value) => UpdateHeader();

    private void UpdateHeader()
    {
        Header = HasUnsavedChanges ? $"• {DisplayTitle}" : DisplayTitle;
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    public void MarkEdited()
    {
        IsDirty = true;
    }

    public void AddComment(int pageIndex, PdfNormalizedRect rect, string contents, string? author = null)
    {
        if (string.IsNullOrWhiteSpace(contents)) return;
        var who = string.IsNullOrWhiteSpace(author) ? Environment.UserName : author.Trim();
        var draft = new PdfCommentDraft(Guid.NewGuid().ToString("N"), pageIndex, rect, who, contents.Trim(), DateTimeOffset.UtcNow);
        PendingComments.Add(draft);
        Annotations.Add(new PdfAnnotationSummary(
            pageIndex,
            -PendingComments.Count,
            "Comment",
            draft.Contents,
            who,
            rect,
            0xFFFFD400));

        IsDirty = true;
        InteractiveOverlaysChanged?.Invoke();
    }

    public async Task SaveToPathAsync(string destinationPath, CancellationToken ct = default)
    {
        var sourcePath = Session.Info.FilePath;
        await PdfFormAndCommentService.SaveChangesAsync(
            sourcePath,
            destinationPath,
            FormFields.ToList(),
            PendingComments.ToList(),
            ct);

        SavedFilePath = destinationPath;
        DisplayTitle = Path.GetFileName(destinationPath);
        IsUnsavedDraft = false;
        IsDirty = false;
        RecentFilesStore.Record(destinationPath, PageCount);
        LoadUserBookmarks();
    }

    partial void OnZoomFactorChanged(float value) => OnPropertyChanged(nameof(ZoomPercentText));
    partial void OnIsSearchingChanged(bool value) => OnPropertyChanged(nameof(SearchStatusText));
    partial void OnActiveSearchMatchIndexChanged(int value) => OnPropertyChanged(nameof(SearchStatusText));

    partial void OnReadingThemeChanged(ReadingTheme value)
    {
        Cache.InvalidateAll();
        VisualOptionsChanged?.Invoke();
    }

    partial void OnCustomColorPaletteChanged(ReadingColorPalette value)
    {
        if (ReadingTheme == ReadingTheme.Custom)
        {
            Cache.InvalidateAll();
            VisualOptionsChanged?.Invoke();
        }
    }

    partial void OnRotationStepsChanged(int value)
    {
        Cache.InvalidateAll();
        LayoutOptionsChanged?.Invoke();
    }

    partial void OnLayoutModeChanged(PageLayoutMode value) => LayoutOptionsChanged?.Invoke();
    partial void OnIsVerticalScrollingChanged(bool value) => LayoutOptionsChanged?.Invoke();

    partial void OnCropMarginsChanged(bool value)
    {
        Cache.InvalidateAll();
        VisualOptionsChanged?.Invoke();
    }

    private void LoadUserBookmarks()
    {
        UserBookmarks.Clear();
        foreach (var entry in UserBookmarksStore.LoadForDocument(ActiveFilePath))
        {
            UserBookmarks.Add(entry);
        }
    }

    public void AddCurrentPageBookmark(string? title = null)
    {
        if (PageCount == 0) return;
        var pageIdx = Math.Clamp(CurrentPageNumber - 1, 0, PageCount - 1);
        var label = string.IsNullOrWhiteSpace(title) ? $"Page {pageIdx + 1}" : title.Trim();
        UserBookmarksStore.Add(ActiveFilePath, label, pageIdx);
        LoadUserBookmarks();
    }

    public void RemoveUserBookmark(string bookmarkId)
    {
        UserBookmarksStore.Remove(ActiveFilePath, bookmarkId);
        LoadUserBookmarks();
    }

    private async Task LoadDocumentMetadataAsync()
    {
        try
        {
            var bookmarksTask = Session.GetBookmarksAsync();
            var annotsTask = Session.GetAnnotationsAsync();
            var formsTask = PdfFormAndCommentService.LoadFormFieldsAsync(Session.Info.FilePath);
            await Task.WhenAll(bookmarksTask, annotsTask, formsTask);
            if (_disposed) return;

            foreach (var n in bookmarksTask.Result)
                Bookmarks.Add(n);

            foreach (var a in annotsTask.Result)
                Annotations.Add(a);

            foreach (var f in formsTask.Result)
                FormFields.Add(f);

            if (FormFields.Count > 0)
                InteractiveOverlaysChanged?.Invoke();
        }
        catch
        {
        }
    }

    [RelayCommand]
    public void PreviousPage()
    {
        var step = LayoutMode is PageLayoutMode.Double or PageLayoutMode.Cover ? 2 : 1;
        if (CurrentPageNumber > 1)
            NavigateToPage(Math.Max(1, CurrentPageNumber - step));
    }

    [RelayCommand]
    public void NextPage()
    {
        var step = LayoutMode is PageLayoutMode.Double or PageLayoutMode.Cover ? 2 : 1;
        if (CurrentPageNumber < PageCount)
            NavigateToPage(Math.Min(PageCount, CurrentPageNumber + step));
    }

    public void NavigateToPage(int oneBasedPage)
    {
        if (PageCount == 0) return;
        var clamped = Math.Clamp(oneBasedPage, 1, PageCount);
        CurrentPageNumber = clamped;
        NavigationRequested?.Invoke(clamped - 1);
    }

    public void FocusAnnotation(PdfAnnotationSummary annotation)
    {
        FocusedAnnotation = annotation;
        CurrentPageNumber = annotation.PageNumber;
        AnnotationFocused?.Invoke(annotation);
    }

    [RelayCommand]
    public void RotateClockwise() => RotationSteps = (RotationSteps + 1) % 4;

    [RelayCommand]
    public void ToggleLeftPane() => IsLeftPaneOpen = !IsLeftPaneOpen;

    [RelayCommand]
    public void ToggleRightPane() => IsRightPaneOpen = !IsRightPaneOpen;

    [RelayCommand]
    public void ToggleSearch()
    {
        IsSearchOpen = !IsSearchOpen;
        if (!IsSearchOpen) ClearSearch();
    }

    public async Task ExecuteSearchAsync()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;

        SearchMatches.Clear();
        ActiveSearchMatchIndex = -1;

        var query = SearchQuery?.Trim();
        if (string.IsNullOrEmpty(query))
        {
            OnPropertyChanged(nameof(SearchStatusText));
            VisualOptionsChanged?.Invoke();
            return;
        }

        IsSearching = true;
        try
        {
            var matches = await Session.SearchAsync(query, SearchMatchCase, SearchMatchWholeWord, ct);
            if (ct.IsCancellationRequested || _disposed) return;

            foreach (var m in matches)
                SearchMatches.Add(m);

            if (SearchMatches.Count > 0)
            {
                ActiveSearchMatchIndex = 0;
                IsRightPaneOpen = true;
                SearchMatchFocused?.Invoke(SearchMatches[0]);
            }

            OnPropertyChanged(nameof(SearchStatusText));
            VisualOptionsChanged?.Invoke();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                IsSearching = false;
        }
    }

    [RelayCommand]
    public void NextSearchMatch()
    {
        if (SearchMatches.Count == 0) return;
        ActiveSearchMatchIndex = (ActiveSearchMatchIndex + 1) % SearchMatches.Count;
        SearchMatchFocused?.Invoke(SearchMatches[ActiveSearchMatchIndex]);
    }

    [RelayCommand]
    public void PreviousSearchMatch()
    {
        if (SearchMatches.Count == 0) return;
        ActiveSearchMatchIndex = (ActiveSearchMatchIndex - 1 + SearchMatches.Count) % SearchMatches.Count;
        SearchMatchFocused?.Invoke(SearchMatches[ActiveSearchMatchIndex]);
    }

    public void FocusSearchMatch(SearchMatch match)
    {
        var idx = SearchMatches.IndexOf(match);
        if (idx >= 0)
        {
            ActiveSearchMatchIndex = idx;
            SearchMatchFocused?.Invoke(match);
        }
    }

    public void ClearSearch()
    {
        _searchCts?.Cancel();
        SearchMatches.Clear();
        ActiveSearchMatchIndex = -1;
        OnPropertyChanged(nameof(SearchStatusText));
        VisualOptionsChanged?.Invoke();
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        Cache.Dispose();
        Session.Dispose();

        if (!string.IsNullOrWhiteSpace(_draftCachePath))
        {
            PdfCreatorService.TryDeleteDraftFile(_draftCachePath);
        }
    }
}
