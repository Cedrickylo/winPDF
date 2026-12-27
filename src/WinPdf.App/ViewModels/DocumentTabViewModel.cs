using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;

namespace WinPdf.App.ViewModels;

public sealed partial class DocumentTabViewModel : TabItemViewModelBase
{
    private CancellationTokenSource? _searchCts;
    private readonly string? _draftCachePath;
    private readonly List<PdfAnnotationSummary> _existingPdfAnnotations = [];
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

        AnnotationsStore.Changed += OnAnnotationStoreChanged;

        LoadUserBookmarks();
        _ = LoadDocumentMetadataAsync();
    }

    public PdfiumDocumentSession Session { get; }
    public ViewportPageCache Cache { get; }
    public AnnotationStore AnnotationsStore { get; } = new();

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
    public partial AnnotationToolKind ActiveAnnotationTool { get; set; } = AnnotationToolKind.None;

    [ObservableProperty]
    public partial uint ActiveAnnotationColorArgb { get; set; } = 0xFFFFD400;

    [ObservableProperty]
    public partial double ActiveStrokeWidth { get; set; } = 2.5;

    [ObservableProperty]
    public partial double ActiveAnnotationOpacity { get; set; } = 1.0;

    [ObservableProperty]
    public partial double ActiveFontSize { get; set; } = 13.0;

    [ObservableProperty]
    public partial double SignatureWidthFraction { get; set; } = 0.24;

    public SavedSignatureEntry? PendingSignature { get; set; }

    public bool CanUndo => AnnotationsStore.CanUndo;
    public bool CanRedo => AnnotationsStore.CanRedo;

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

    private void OnAnnotationStoreChanged()
    {
        IsDirty = true;
        RebuildAnnotationsList();
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        InteractiveOverlaysChanged?.Invoke();
    }

    private void RebuildAnnotationsList()
    {
        Annotations.Clear();
        foreach (var existing in _existingPdfAnnotations)
            Annotations.Add(existing);

        foreach (var item in AnnotationsStore.Items)
            Annotations.Add(item.ToSummary());

        foreach (var c in PendingComments)
        {
            Annotations.Add(new PdfAnnotationSummary(c.PageIndex, -1, "Comment", c.Contents, c.Author, c.Rect, 0xFFFFD400));
        }
    }

    public void SelectAnnotationTool(AnnotationToolKind tool)
    {
        ActiveAnnotationTool = tool;
        IsCommentToolActive = tool == AnnotationToolKind.StickyNote;

        // Apply sensible default ink/highlight colors when switching between highlighter and ink/text
        if (tool == AnnotationToolKind.Highlight && ActiveAnnotationColorArgb == 0xFF141416)
            ActiveAnnotationColorArgb = 0xFFFFD400;
        else if (tool is AnnotationToolKind.Ink or AnnotationToolKind.TextBox or AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse or AnnotationToolKind.Line or AnnotationToolKind.Arrow && ActiveAnnotationColorArgb == 0xFFFFD400)
            ActiveAnnotationColorArgb = 0xFFD93025;
    }

    public void MarkEdited() => IsDirty = true;

    public void AddComment(int pageIndex, PdfNormalizedRect rect, string contents, string? author = null)
    {
        if (string.IsNullOrWhiteSpace(contents)) return;
        AnnotationsStore.Add(new AnnotationItem
        {
            PageIndex = pageIndex,
            Kind = AnnotationToolKind.StickyNote,
            Bounds = rect,
            ColorArgb = 0xFFFFD400,
            Text = contents.Trim(),
            Author = string.IsNullOrWhiteSpace(author) ? Environment.UserName : author.Trim()
        });
    }

    public void AddTextBox(int pageIndex, PdfNormalizedRect rect, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        AnnotationsStore.Add(new AnnotationItem
        {
            PageIndex = pageIndex,
            Kind = AnnotationToolKind.TextBox,
            Bounds = rect,
            ColorArgb = ActiveAnnotationColorArgb == 0xFFFFD400 ? 0xFF141416 : ActiveAnnotationColorArgb,
            FontSize = ActiveFontSize,
            Opacity = ActiveAnnotationOpacity,
            Text = text.Trim()
        });
    }

    public void PlaceSignature(int pageIndex, double centerX, double centerY, SavedSignatureEntry sig)
    {
        if (sig.Strokes.Count == 0) return;

        var pageInfo = Session.Pages[Math.Clamp(pageIndex, 0, Math.Max(0, Session.Pages.Count - 1))];
        var pageAspect = pageInfo.AspectRatio; // width / height
        var normW = Math.Clamp(SignatureWidthFraction, 0.08, 0.65);
        var normH = Math.Clamp((normW * pageAspect) / Math.Max(0.4, sig.AspectRatio), 0.03, 0.35);

        var left = Math.Clamp(centerX - normW * 0.5, 0.01, 1.0 - normW - 0.01);
        var top = Math.Clamp(centerY - normH * 0.5, 0.01, 1.0 - normH - 0.01);

        var pageStrokes = new List<List<NormalizedPoint>>(sig.Strokes.Count);
        foreach (var s in sig.Strokes)
        {
            var mapped = new List<NormalizedPoint>(s.Count);
            foreach (var p in s)
            {
                mapped.Add(new NormalizedPoint(left + p.X * normW, top + p.Y * normH, p.Pressure));
            }
            pageStrokes.Add(mapped);
        }

        AnnotationsStore.Add(new AnnotationItem
        {
            PageIndex = pageIndex,
            Kind = AnnotationToolKind.Signature,
            Bounds = new PdfNormalizedRect(left, top, normW, normH),
            ColorArgb = sig.ColorArgb,
            StrokeWidth = 2.2,
            Opacity = 1.0,
            Text = sig.Name,
            Strokes = pageStrokes
        });
    }

    public bool UndoAnnotation() => AnnotationsStore.Undo();
    public bool RedoAnnotation() => AnnotationsStore.Redo();

    public async Task SaveToPathAsync(string destinationPath, bool flatten = false, CancellationToken ct = default)
    {
        var sourcePath = Session.Info.FilePath;
        await PdfAnnotationSaver.SaveAsync(
            sourcePath,
            destinationPath,
            AnnotationsStore.Items.ToList(),
            FormFields.ToList(),
            PendingComments.ToList(),
            flatten,
            ct);

        if (!flatten)
        {
            SavedFilePath = destinationPath;
            DisplayTitle = Path.GetFileName(destinationPath);
            IsUnsavedDraft = false;
            IsDirty = false;
        }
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
            UserBookmarks.Add(entry);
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

            _existingPdfAnnotations.Clear();
            _existingPdfAnnotations.AddRange(annotsTask.Result);
            RebuildAnnotationsList();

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
        AnnotationsStore.Changed -= OnAnnotationStoreChanged;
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
