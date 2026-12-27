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
    private readonly List<string> _tempCacheFiles = [];
    private readonly List<PdfAnnotationSummary> _existingPdfAnnotations = [];
    private bool _disposed;

    public DocumentTabViewModel(
        PdfiumDocumentSession session,
        bool isUnsavedDraft = false,
        string? displayTitle = null,
        string? documentPassword = null)
    {
        Session = session;
        Cache = new ViewportPageCache(session, prefetchMargin: 2);
        IsUnsavedDraft = isUnsavedDraft;
        DocumentPassword = documentPassword;
        if (isUnsavedDraft) _tempCacheFiles.Add(session.Info.FilePath);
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

    public PdfiumDocumentSession Session { get; private set; }
    public ViewportPageCache Cache { get; private set; }
    public AnnotationStore AnnotationsStore { get; } = new();
    public string? DocumentPassword { get; private set; }
    public bool IsPasswordProtected => !string.IsNullOrEmpty(DocumentPassword) || Session.IsPasswordProtected;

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

    [ObservableProperty]
    public partial bool HideAnnotations { get; set; }

    [ObservableProperty]
    public partial AnnotationItem? SelectedAnnotation { get; set; }

    public SavedSignatureEntry? PendingSignature { get; set; }
    public string? PendingImagePath { get; set; }
    public string[] PendingPinAttachmentNames { get; set; } = [];
    public string PendingStampText { get; set; } = "APPROVED";
    public uint PendingStampColorArgb { get; set; } = 0xFF1E7E34;
    public string PendingFormMarkSymbol { get; set; } = "check";

    partial void OnHideAnnotationsChanged(bool value)
    {
        if (value) SelectedAnnotation = null;
        Cache.InvalidateAll();
        VisualOptionsChanged?.Invoke();
        InteractiveOverlaysChanged?.Invoke();
    }

    partial void OnSelectedAnnotationChanged(AnnotationItem? value)
    {
        if (value is not null)
        {
            ActiveAnnotationColorArgb = value.ColorArgb;
            ActiveStrokeWidth = value.StrokeWidth;
            ActiveAnnotationOpacity = value.Opacity;
            ActiveFontSize = value.FontSize;
        }
        InteractiveOverlaysChanged?.Invoke();
    }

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
        if (SelectedAnnotation is not null && !AnnotationsStore.Items.Contains(SelectedAnnotation))
            SelectedAnnotation = null;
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
        if (tool != AnnotationToolKind.None)
            SelectedAnnotation = null;

        // Apply sensible default ink/highlight colors when switching between highlighter and ink/text
        if (tool is AnnotationToolKind.Highlight or AnnotationToolKind.AreaHighlight && ActiveAnnotationColorArgb == 0xFF141416)
            ActiveAnnotationColorArgb = 0xFFFFD400;
        else if (tool is AnnotationToolKind.Ink or AnnotationToolKind.TextBox or AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse or AnnotationToolKind.Line or AnnotationToolKind.Arrow && ActiveAnnotationColorArgb == 0xFFFFD400)
            ActiveAnnotationColorArgb = 0xFFD93025;
        else if (tool is AnnotationToolKind.AddText or AnnotationToolKind.FormMark && ActiveAnnotationColorArgb == 0xFFFFD400)
            ActiveAnnotationColorArgb = 0xFF141416;
    }

    public void UpdateSelectedAnnotationColor(uint argb)
    {
        ActiveAnnotationColorArgb = argb;
        if (SelectedAnnotation is not null)
        {
            SelectedAnnotation.ColorArgb = argb;
            AnnotationsStore.NotifyItemMutated();
        }
    }

    public void UpdateSelectedAnnotationStrokeWidth(double width)
    {
        ActiveStrokeWidth = width;
        if (SelectedAnnotation is not null)
        {
            SelectedAnnotation.StrokeWidth = width;
            AnnotationsStore.NotifyItemMutated();
        }
    }

    public void UpdateSelectedAnnotationOpacity(double opacity)
    {
        ActiveAnnotationOpacity = opacity;
        if (SelectedAnnotation is not null)
        {
            SelectedAnnotation.Opacity = opacity;
            AnnotationsStore.NotifyItemMutated();
        }
    }

    public void RefreshInteractiveOverlays() => InteractiveOverlaysChanged?.Invoke();

    public void UpdateSelectedAnnotationFontSize(double fontSize)
    {
        ActiveFontSize = fontSize;
        if (SelectedAnnotation is not null)
        {
            SelectedAnnotation.FontSize = fontSize;
            if (SelectedAnnotation.Kind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox)
            {
                SelectedAnnotation.Bounds = EstimateTextBounds(
                    SelectedAnnotation.PageIndex,
                    SelectedAnnotation.Bounds.X,
                    SelectedAnnotation.Bounds.Y,
                    SelectedAnnotation.Text,
                    fontSize,
                    isCalloutBox: SelectedAnnotation.Kind == AnnotationToolKind.TextBox);
            }
            else if (SelectedAnnotation.Kind == AnnotationToolKind.Link &&
                !string.IsNullOrWhiteSpace(SelectedAnnotation.LinkDisplayText))
            {
                SelectedAnnotation.Bounds = EstimateTextBounds(
                    SelectedAnnotation.PageIndex,
                    SelectedAnnotation.Bounds.X,
                    SelectedAnnotation.Bounds.Y,
                    SelectedAnnotation.LinkDisplayText,
                    fontSize,
                    isCalloutBox: false);
            }
            AnnotationsStore.NotifyItemMutated();
        }
    }

    public void UpdateSelectedAnnotationText(string text)
    {
        if (SelectedAnnotation is null) return;
        SelectedAnnotation.Text = SelectedAnnotation.Kind == AnnotationToolKind.Stamp
            ? text.Trim().ToUpperInvariant()
            : text;
        if (SelectedAnnotation.Kind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox)
        {
            SelectedAnnotation.Bounds = EstimateTextBounds(
                SelectedAnnotation.PageIndex,
                SelectedAnnotation.Bounds.X,
                SelectedAnnotation.Bounds.Y,
                SelectedAnnotation.Text,
                SelectedAnnotation.FontSize,
                isCalloutBox: SelectedAnnotation.Kind == AnnotationToolKind.TextBox);
        }
        AnnotationsStore.NotifyItemMutated();
    }

    public void UpdateSelectedAnnotationLink(string? url, int? pageIndex)
    {
        if (SelectedAnnotation is null || SelectedAnnotation.Kind != AnnotationToolKind.Link) return;
        SelectedAnnotation.LinkUrl = string.IsNullOrWhiteSpace(url) ? null : url.Trim();
        SelectedAnnotation.LinkPageIndex = pageIndex;
        SelectedAnnotation.Text = !string.IsNullOrWhiteSpace(url)
            ? url.Trim()
            : pageIndex.HasValue ? $"Page {pageIndex.Value + 1}" : "Link";
        AnnotationsStore.NotifyItemMutated();
    }

    public void UpdateSelectedAnnotationLinkDisplayText(string? displayText)
    {
        if (SelectedAnnotation is null || SelectedAnnotation.Kind != AnnotationToolKind.Link) return;
        var clean = string.IsNullOrWhiteSpace(displayText) ? null : displayText.Trim();
        SelectedAnnotation.LinkDisplayText = clean;
        if (!string.IsNullOrWhiteSpace(clean))
        {
            SelectedAnnotation.Bounds = EstimateTextBounds(
                SelectedAnnotation.PageIndex,
                SelectedAnnotation.Bounds.X,
                SelectedAnnotation.Bounds.Y,
                clean,
                SelectedAnnotation.FontSize,
                isCalloutBox: false);
        }
        AnnotationsStore.NotifyItemMutated();
    }

    public bool DeleteSelectedAnnotation()
    {
        if (SelectedAnnotation is null) return false;
        var id = SelectedAnnotation.Id;
        SelectedAnnotation = null;
        return AnnotationsStore.RemoveById(id);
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
        var trimmed = text.Trim();
        var tightBounds = EstimateTextBounds(pageIndex, rect.X, rect.Y, trimmed, ActiveFontSize, isCalloutBox: true);
        AnnotationsStore.Add(new AnnotationItem
        {
            PageIndex = pageIndex,
            Kind = AnnotationToolKind.TextBox,
            Bounds = tightBounds,
            ColorArgb = ActiveAnnotationColorArgb == 0xFFFFD400 ? 0xFF141416 : ActiveAnnotationColorArgb,
            FontSize = ActiveFontSize,
            Opacity = ActiveAnnotationOpacity,
            Text = trimmed
        });
    }

    public void AddDirectText(int pageIndex, PdfNormalizedRect rect, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var trimmed = text.Trim();
        var tightBounds = EstimateTextBounds(pageIndex, rect.X, rect.Y, trimmed, ActiveFontSize, isCalloutBox: false);
        AnnotationsStore.Add(new AnnotationItem
        {
            PageIndex = pageIndex,
            Kind = AnnotationToolKind.AddText,
            Bounds = tightBounds,
            ColorArgb = ActiveAnnotationColorArgb == 0xFFFFD400 ? 0xFF141416 : ActiveAnnotationColorArgb,
            FontSize = ActiveFontSize,
            Opacity = ActiveAnnotationOpacity,
            Text = trimmed
        });
    }

    private PdfNormalizedRect EstimateTextBounds(
        int pageIndex,
        double normX,
        double normY,
        string text,
        double fontSize,
        bool isCalloutBox)
    {
        var pageInfo = Session.Pages[Math.Clamp(pageIndex, 0, Math.Max(0, Session.Pages.Count - 1))];
        var pageW = Math.Max(200.0, pageInfo.WidthPoints);
        var pageH = Math.Max(200.0, pageInfo.HeightPoints);

        var lines = (string.IsNullOrEmpty(text) ? " " : text).Replace("\r\n", "\n").Split('\n');
        var maxLinePts = 0.0;
        foreach (var line in lines)
        {
            var lineW = 0.0;
            foreach (var ch in line)
            {
                lineW += ch switch
                {
                    'i' or 'l' or 'I' or 'j' or 't' or 'f' or '.' or ',' or ':' or ';' or '!' or '\'' => fontSize * 0.30,
                    ' ' => fontSize * 0.28,
                    'm' or 'w' or 'M' or 'W' => fontSize * 0.80,
                    _ when char.IsUpper(ch) => fontSize * 0.65,
                    _ => fontSize * 0.54
                };
            }
            if (lineW > maxLinePts) maxLinePts = lineW;
        }

        var padX = isCalloutBox ? 14.0 : 6.0;
        var padY = isCalloutBox ? 10.0 : 4.0;
        var widthPts = Math.Clamp(maxLinePts + padX, fontSize * 1.4 + padX, pageW * 0.90);
        var heightPts = Math.Clamp(lines.Length * fontSize * 1.32 + padY, fontSize * 1.3 + padY, pageH * 0.85);

        var nw = Math.Clamp(widthPts / pageW, 0.025, 0.92);
        var nh = Math.Clamp(heightPts / pageH, 0.018, 0.88);
        var nx = Math.Clamp(normX, 0.005, Math.Max(0.005, 0.995 - nw));
        var ny = Math.Clamp(normY, 0.005, Math.Max(0.005, 0.995 - nh));
        return new PdfNormalizedRect(nx, ny, nw, nh);
    }

    public void PlaceImage(int pageIndex, PdfNormalizedRect rect, string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return;
        AnnotationsStore.Add(new AnnotationItem
        {
            PageIndex = pageIndex,
            Kind = AnnotationToolKind.Image,
            Bounds = rect,
            ImagePath = imagePath,
            Text = Path.GetFileName(imagePath),
            Opacity = 1.0
        });
    }

    public void AddLink(int pageIndex, PdfNormalizedRect rect, string? url, int? targetPageIndex, string? displayText = null)
    {
        if (string.IsNullOrWhiteSpace(url) && !targetPageIndex.HasValue) return;
        var cleanDisplay = string.IsNullOrWhiteSpace(displayText) ? null : displayText.Trim();
        var bounds = !string.IsNullOrWhiteSpace(cleanDisplay)
            ? EstimateTextBounds(pageIndex, rect.X, rect.Y, cleanDisplay, ActiveFontSize, isCalloutBox: false)
            : rect;

        AnnotationsStore.Add(new AnnotationItem
        {
            PageIndex = pageIndex,
            Kind = AnnotationToolKind.Link,
            Bounds = bounds,
            ColorArgb = 0xFF0066CC,
            FontSize = ActiveFontSize,
            LinkUrl = string.IsNullOrWhiteSpace(url) ? null : url.Trim(),
            LinkPageIndex = targetPageIndex,
            LinkDisplayText = cleanDisplay,
            Text = !string.IsNullOrWhiteSpace(url) ? url.Trim() : $"Page {targetPageIndex!.Value + 1}"
        });
    }

    public void PlaceStamp(int pageIndex, double centerX, double centerY, string stampText, uint colorArgb)
    {
        var label = string.IsNullOrWhiteSpace(stampText) ? "APPROVED" : stampText.Trim().ToUpperInvariant();
        const double w = 0.24;
        const double h = 0.055;
        var left = Math.Clamp(centerX - w * 0.5, 0.01, 1.0 - w - 0.01);
        var top = Math.Clamp(centerY - h * 0.5, 0.01, 1.0 - h - 0.01);

        AnnotationsStore.Add(new AnnotationItem
        {
            PageIndex = pageIndex,
            Kind = AnnotationToolKind.Stamp,
            Bounds = new PdfNormalizedRect(left, top, w, h),
            ColorArgb = colorArgb,
            Opacity = 0.92,
            Text = label
        });
    }

    public void PlaceFormMark(int pageIndex, double centerX, double centerY, string symbol)
    {
        var pageInfo = Session.Pages[Math.Clamp(pageIndex, 0, Math.Max(0, Session.Pages.Count - 1))];
        const double w = 0.030;
        var h = Math.Clamp(w * pageInfo.AspectRatio, 0.018, 0.05);
        var left = Math.Clamp(centerX - w * 0.5, 0.005, 1.0 - w - 0.005);
        var top = Math.Clamp(centerY - h * 0.5, 0.005, 1.0 - h - 0.005);

        AnnotationsStore.Add(new AnnotationItem
        {
            PageIndex = pageIndex,
            Kind = AnnotationToolKind.FormMark,
            Bounds = new PdfNormalizedRect(left, top, w, h),
            ColorArgb = ActiveAnnotationColorArgb == 0xFFFFD400 ? 0xFF141416 : ActiveAnnotationColorArgb,
            StrokeWidth = ActiveStrokeWidth,
            FormMarkSymbol = symbol,
            Text = symbol
        });
    }

    public AnnotationItem? PlaceFileAttachment(int pageIndex, double centerX, double centerY, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        var pageInfo = Session.Pages[Math.Clamp(pageIndex, 0, Math.Max(0, Session.Pages.Count - 1))];
        const double w = 0.034;
        var h = Math.Clamp(w * pageInfo.AspectRatio, 0.022, 0.055);
        var left = Math.Clamp(centerX - w * 0.5, 0.01, 1.0 - w - 0.01);
        var top = Math.Clamp(centerY - h * 0.5, 0.01, 1.0 - h - 0.01);

        var item = new AnnotationItem
        {
            PageIndex = pageIndex,
            Kind = AnnotationToolKind.FileAttachment,
            Bounds = new PdfNormalizedRect(left, top, w, h),
            ColorArgb = 0xFF0078D4,
            AttachmentFilePath = filePath,
            Text = Path.GetFileName(filePath)
        };
        AnnotationsStore.Add(item);
        return item;
    }

    public async Task ApplyDocumentTransformAsync(Func<string, string, Task> transformAsync)
    {
        var cacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinPdf", "DraftCache");
        Directory.CreateDirectory(cacheDir);

        var stageIn = Session.Info.FilePath;
        if (AnnotationsStore.Count > 0 || FormFields.Count > 0 || PendingComments.Count > 0)
        {
            var baked = Path.Combine(cacheDir, $"stage_{Guid.NewGuid():N}.pdf");
            await PdfAnnotationSaver.SaveAsync(
                stageIn, baked, AnnotationsStore.Items.ToList(), FormFields.ToList(), PendingComments.ToList(), flatten: false, password: DocumentPassword);
            _tempCacheFiles.Add(baked);
            stageIn = baked;
        }

        var nextCache = Path.Combine(cacheDir, $"edit_{Guid.NewGuid():N}.pdf");
        await transformAsync(stageIn, nextCache);
        _tempCacheFiles.Add(nextCache);

        var newSession = await PdfiumDocumentSession.OpenAsync(nextCache, DocumentPassword);
        var oldCache = Cache;
        var oldSession = Session;

        Session = newSession;
        Cache = new ViewportPageCache(newSession, prefetchMargin: 2);
        AnnotationsStore.Clear();
        PendingComments.Clear();
        IsDirty = true;

        oldCache.Dispose();
        oldSession.Dispose();

        _ = LoadDocumentMetadataAsync();
        LayoutOptionsChanged?.Invoke();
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
            ct,
            DocumentPassword);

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
            var formsTask = PdfFormAndCommentService.LoadFormFieldsAsync(Session.Info.FilePath, DocumentPassword);
            await Task.WhenAll(bookmarksTask, annotsTask, formsTask);
            if (_disposed) return;

            Bookmarks.Clear();
            foreach (var n in bookmarksTask.Result)
                Bookmarks.Add(n);

            _existingPdfAnnotations.Clear();
            _existingPdfAnnotations.AddRange(annotsTask.Result);
            RebuildAnnotationsList();

            FormFields.Clear();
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

        foreach (var path in _tempCacheFiles)
        {
            PdfCreatorService.TryDeleteDraftFile(path);
        }
        _tempCacheFiles.Clear();
    }
}
