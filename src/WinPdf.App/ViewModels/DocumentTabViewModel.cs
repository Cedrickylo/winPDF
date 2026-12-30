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
    private readonly Stack<string> _docUndoStack = new();
    private readonly Stack<string> _docRedoStack = new();
    private readonly Stack<UndoSource> _unifiedUndoOrder = new();
    private readonly Stack<UndoSource> _unifiedRedoOrder = new();

    private enum UndoSource
    {
        Annotation,
        Document
    }
    private readonly object _recoverySync = new();
    private CancellationTokenSource? _recoveryDebounceCts;
    private List<RecoveryFormFieldValue>? _pendingRecoveredFormValues;
    private DateTimeOffset _recoveryCreatedUtc = DateTimeOffset.UtcNow;
    private bool _suppressDirtyTracking;
    private bool _startedWithBakedEdits;
    private bool _hasFormFieldEdits;
    private IReadOnlyDictionary<int, IReadOnlySet<int>> _loadedAnnotIndices = new Dictionary<int, IReadOnlySet<int>>();

    /// <summary>Annotation indices (per page) already in the PDF that are loaded as editable items and rewritten on save.</summary>
    public IReadOnlyDictionary<int, IReadOnlySet<int>> ReplaceAnnotIndices => _loadedAnnotIndices;

    /// <summary>When saved PDF annotations are shown as editable overlays, PDFium must not also paint them.</summary>
    public bool RenderWithoutPdfAnnotations => AnnotationsStore.HasPdfBackedItems;
    private bool _disposed;
    private const int MaxDocumentUndoDepth = 15;

    public DocumentTabViewModel(
        IPdfDocumentSession session,
        bool isUnsavedDraft = false,
        string? displayTitle = null,
        string? documentPassword = null,
        string? recoveryId = null,
        string? legacyDraftSourcePath = null,
        string? restoredOriginalFilePath = null,
        bool hasBakedDocumentEdits = false)
    {
        Session = session;
        AttachCrashHandler(session);
        Cache = new ViewportPageCache(
            session,
            prefetchMargin: Services.PowerEfficiencyService.ActivePrefetchMargin,
            maxCacheBytes: Services.PowerEfficiencyService.ActiveCacheBudgetBytes)
        {
            MaxRenderWidthPx = Services.PowerEfficiencyService.ActiveMaxRenderWidthPx,
            MaxRenderMegapixels = Services.PowerEfficiencyService.ActiveMaxRenderMegapixels
        };
        RecoveryId = string.IsNullOrWhiteSpace(recoveryId) ? Guid.NewGuid().ToString("N") : recoveryId;
        LegacyDraftSourcePath = legacyDraftSourcePath;
        HasBakedDocumentEdits = hasBakedDocumentEdits;
        _startedWithBakedEdits = hasBakedDocumentEdits;
        IsUnsavedDraft = isUnsavedDraft;
        DocumentPassword = documentPassword;

        if (isUnsavedDraft &&
            string.IsNullOrWhiteSpace(legacyDraftSourcePath) &&
            !PdfCreatorService.IsLegacyDraftPath(session.Info.FilePath) &&
            PdfCreatorService.IsInternalDraftPath(session.Info.FilePath) &&
            !IsRecoveryPath(session.Info.FilePath))
        {
            _tempCacheFiles.Add(session.Info.FilePath);
        }

        DisplayTitle = string.IsNullOrWhiteSpace(displayTitle) ? session.Info.FileName : displayTitle;
        SavedFilePath = isUnsavedDraft
            ? null
            : (!string.IsNullOrWhiteSpace(restoredOriginalFilePath) ? restoredOriginalFilePath : session.Info.FilePath);
        IconGlyph = "\uEA90";

        UpdateHeader();

        var prefs = AppSettingsStore.Current;
        ReadingTheme = prefs.DefaultReadingTheme;
        LayoutMode = prefs.DefaultLayoutMode;
        IsVerticalScrolling = prefs.DefaultVerticalScrolling;
        ZoomFactor = prefs.DefaultZoom == DefaultZoomPreference.Zoom125 ? 1.25f : 1.0f;
        IsLeftPaneOpen = prefs.DefaultNavPaneOpen;
        HideAnnotations = prefs.DefaultHideAnnotations;
        HighlightFormFields = prefs.DefaultHighlightFormFields;
        ActiveFontSize = Math.Clamp(prefs.DefaultFontSize, AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize);
        ActiveEraserMode = (EraserMode)Math.Clamp(prefs.DefaultEraserMode, 0, 1);
        ActiveEraserBrushSize = Math.Clamp(prefs.DefaultEraserBrushSize, AnnotationLimits.MinEraserBrushSize, AnnotationLimits.MaxEraserBrushSize);

        PageCount = session.PageCount;
        CurrentPageNumber = session.PageCount > 0 ? 1 : 0;

        for (var i = 0; i < session.Pages.Count; i++)
        {
            Thumbnails.Add(new PageThumbnailItem(i, session.Pages[i].AspectRatio));
        }

        AnnotationsStore.Changed += OnAnnotationStoreChanged;
        AnnotationsStore.ActionRecorded += OnAnnotationActionRecorded;

        LoadUserBookmarks();
        _ = LoadDocumentMetadataAsync();

        // Immediately snapshot brand-new or draft tabs so even an early crash recovers them
        if (isUnsavedDraft)
        {
            ScheduleRecoverySnapshot(immediate: true, forceBasePdf: true);
        }
    }

    public string RecoveryId { get; }
    public string? LegacyDraftSourcePath { get; private set; }
    public bool HasBakedDocumentEdits { get; private set; }
    public bool DiscardRecoveryOnDispose { get; set; }

    public IPdfDocumentSession Session { get; private set; }
    public ViewportPageCache Cache { get; private set; }
    public AnnotationStore AnnotationsStore { get; } = new();
    public string? DocumentPassword { get; private set; }
    public bool IsPasswordProtected => !string.IsNullOrEmpty(DocumentPassword) || Session.IsPasswordProtected;
    public PdfDocumentPermissions Permissions => Session.Permissions;
    public bool CanPrint => Session.Permissions.CanPrint;
    public bool CanModify => Session.Permissions.CanModify;
    public bool CanCopyOrExtract => Session.Permissions.CanCopyOrExtract;
    public bool CanAnnotateOrFillForms => Session.Permissions.CanAnnotateOrFillForms;
    public bool CanAssemble => Session.Permissions.CanAssemble;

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
    public partial EraserMode ActiveEraserMode { get; set; } = EraserMode.Stroke;

    [ObservableProperty]
    public partial double ActiveEraserBrushSize { get; set; } = 18.0;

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
    public bool CanUndoDocument => _docUndoStack.Count > 0;
    public bool CanRedoDocument => _docRedoStack.Count > 0;
    public bool CanUndoAny => _unifiedUndoOrder.Count > 0 || AnnotationsStore.CanUndo || _docUndoStack.Count > 0;
    public bool CanRedoAny => _unifiedRedoOrder.Count > 0 || AnnotationsStore.CanRedo || _docRedoStack.Count > 0;

    public string? NextUndoLabel
    {
        get
        {
            if (_unifiedUndoOrder.Count > 0)
            {
                return _unifiedUndoOrder.Peek() == UndoSource.Document
                    ? "Document Edit"
                    : (AnnotationsStore.UndoDescription ?? "Annotation Edit");
            }
            if (AnnotationsStore.CanUndo) return AnnotationsStore.UndoDescription ?? "Annotation Edit";
            if (_docUndoStack.Count > 0) return "Document Edit";
            return null;
        }
    }

    public string? NextRedoLabel
    {
        get
        {
            if (_unifiedRedoOrder.Count > 0)
            {
                return _unifiedRedoOrder.Peek() == UndoSource.Document
                    ? "Document Edit"
                    : (AnnotationsStore.RedoDescription ?? "Annotation Edit");
            }
            if (AnnotationsStore.CanRedo) return AnnotationsStore.RedoDescription ?? "Annotation Edit";
            if (_docRedoStack.Count > 0) return "Document Edit";
            return null;
        }
    }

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

    [ObservableProperty]
    public partial bool HighlightFormFields { get; set; } = true;

    public int ActiveFormFieldIndex { get; private set; } = -1;
    public bool HasInteractiveFormFields => FormFields.Count > 0;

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
    public event Action<PdfInteractiveFormField>? FormFieldFocused;
    public event Action? FormFieldsLoaded;
    public event Action? VisualOptionsChanged;
    public event Action? LayoutOptionsChanged;
    public event Action? DocumentReloadedPreservingView;
    public event Action? InteractiveOverlaysChanged;
    public event Action? DocumentPagesChanged;
    public event Action? SavedSuccessfully;

    partial void OnIsUnsavedDraftChanged(bool value) => UpdateHeader();
    partial void OnIsDirtyChanged(bool value) => UpdateHeader();
    partial void OnDisplayTitleChanged(string value) => UpdateHeader();

    private void UpdateHeader()
    {
        var prefix = HasUnsavedChanges ? "• " : string.Empty;
        Header = $"{prefix}{DisplayTitle}";
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private void OnAnnotationActionRecorded()
    {
        if (_suppressDirtyTracking) return;
        _unifiedUndoOrder.Push(UndoSource.Annotation);
        _unifiedRedoOrder.Clear();
        NotifyUndoRedoProperties();
    }

    private void NotifyUndoRedoProperties()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(CanUndoDocument));
        OnPropertyChanged(nameof(CanRedoDocument));
        OnPropertyChanged(nameof(CanUndoAny));
        OnPropertyChanged(nameof(CanRedoAny));
        OnPropertyChanged(nameof(NextUndoLabel));
        OnPropertyChanged(nameof(NextRedoLabel));
    }

    private void RecomputeDirtyState()
    {
        IsDirty = HasBakedDocumentEdits
            || PendingComments.Count > 0
            || AnnotationsStore.HasUserEdits
            || _hasFormFieldEdits;
    }

    private void OnAnnotationStoreChanged()
    {
        if (_suppressDirtyTracking) return;
        RecomputeDirtyState();
        if (SelectedAnnotation is not null && !AnnotationsStore.Items.Contains(SelectedAnnotation))
            SelectedAnnotation = null;
        RebuildAnnotationsList();
        NotifyUndoRedoProperties();
        InteractiveOverlaysChanged?.Invoke();
        if (IsDirty)
            ScheduleRecoverySnapshot();
        else if (!IsUnsavedDraft)
            CancelAndDeleteRecovery();
    }

    private void RebuildAnnotationsList()
    {
        Annotations.Clear();
        foreach (var existing in _existingPdfAnnotations)
        {
            if (existing.AnnotIndex >= 0 &&
                _loadedAnnotIndices.TryGetValue(existing.PageIndex, out var loadedSet) &&
                loadedSet.Contains(existing.AnnotIndex))
                continue;
            Annotations.Add(existing);
        }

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
            var before = AnnotationStore.CaptureSnapshot(SelectedAnnotation);
            SelectedAnnotation.ColorArgb = argb;
            AnnotationsStore.RecordMutation(SelectedAnnotation, before, "Change Color");
        }
    }

    public void UpdateSelectedAnnotationStrokeWidth(double width)
    {
        ActiveStrokeWidth = width;
        if (SelectedAnnotation is not null)
        {
            var before = AnnotationStore.CaptureSnapshot(SelectedAnnotation);
            SelectedAnnotation.StrokeWidth = width;
            AnnotationsStore.RecordMutation(SelectedAnnotation, before, "Change Stroke Width", coalesceKey: "stroke");
        }
    }

    public void UpdateSelectedAnnotationOpacity(double opacity)
    {
        ActiveAnnotationOpacity = opacity;
        if (SelectedAnnotation is not null)
        {
            var before = AnnotationStore.CaptureSnapshot(SelectedAnnotation);
            SelectedAnnotation.Opacity = opacity;
            AnnotationsStore.RecordMutation(SelectedAnnotation, before, "Change Opacity", coalesceKey: "opacity");
        }
    }

    public void RefreshInteractiveOverlays() => InteractiveOverlaysChanged?.Invoke();

    public void UpdateSelectedAnnotationFontSize(double fontSize)
    {
        ActiveFontSize = fontSize;
        if (SelectedAnnotation is not null)
        {
            var before = AnnotationStore.CaptureSnapshot(SelectedAnnotation);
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
            AnnotationsStore.RecordMutation(SelectedAnnotation, before, "Change Font Size", coalesceKey: "fontsize");
        }
    }

    public void UpdateSelectedSignatureWidthFraction(double fraction)
    {
        var clamped = Math.Clamp(fraction, AnnotationLimits.MinSignatureWidthPercent / 100.0, AnnotationLimits.MaxSignatureWidthPercent / 100.0);
        SignatureWidthFraction = clamped;
        if (SelectedAnnotation is { Kind: AnnotationToolKind.Signature } sel && sel.Bounds.Width > 0.0001)
        {
            var before = AnnotationStore.CaptureSnapshot(sel);
            var b = sel.Bounds;
            var scale = clamped / b.Width;
            var nw = Math.Clamp(clamped, 0.04, 0.94);
            var nh = Math.Clamp(b.Height * scale, 0.02, 0.94);
            var cx = b.X + b.Width * 0.5;
            var cy = b.Y + b.Height * 0.5;
            var nx = Math.Clamp(cx - nw * 0.5, 0.005, Math.Max(0.005, 0.995 - nw));
            var ny = Math.Clamp(cy - nh * 0.5, 0.005, Math.Max(0.005, 0.995 - nh));

            if (sel.Strokes.Count > 0 && b.Height > 0.0001)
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

            sel.Bounds = new PdfNormalizedRect(nx, ny, nw, nh);
            AnnotationsStore.RecordMutation(sel, before, "Resize Signature", coalesceKey: "sigsize");
        }
    }

    public void UpdateSelectedAnnotationText(string text)
    {
        if (SelectedAnnotation is null) return;
        var before = AnnotationStore.CaptureSnapshot(SelectedAnnotation);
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
        AnnotationsStore.RecordMutation(SelectedAnnotation, before, "Edit Text", coalesceKey: "text");
    }

    public void UpdateSelectedAnnotationLink(string? url, int? pageIndex)
    {
        if (SelectedAnnotation is null || SelectedAnnotation.Kind != AnnotationToolKind.Link) return;
        var before = AnnotationStore.CaptureSnapshot(SelectedAnnotation);
        SelectedAnnotation.LinkUrl = string.IsNullOrWhiteSpace(url) ? null : url.Trim();
        SelectedAnnotation.LinkPageIndex = pageIndex;
        SelectedAnnotation.Text = !string.IsNullOrWhiteSpace(url)
            ? url.Trim()
            : pageIndex.HasValue ? $"Page {pageIndex.Value + 1}" : "Link";
        AnnotationsStore.RecordMutation(SelectedAnnotation, before, "Edit Link", coalesceKey: "link");
    }

    public void UpdateSelectedAnnotationLinkDisplayText(string? displayText)
    {
        if (SelectedAnnotation is null || SelectedAnnotation.Kind != AnnotationToolKind.Link) return;
        var before = AnnotationStore.CaptureSnapshot(SelectedAnnotation);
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
        AnnotationsStore.RecordMutation(SelectedAnnotation, before, "Edit Link Text", coalesceKey: "linktext");
    }

    public bool DeleteSelectedAnnotation()
    {
        if (SelectedAnnotation is null) return false;
        var id = SelectedAnnotation.Id;
        SelectedAnnotation = null;
        return AnnotationsStore.RemoveById(id);
    }

    public void MarkEdited()
    {
        _hasFormFieldEdits = true;
        IsDirty = true;
        ScheduleRecoverySnapshot();
    }

    public void AddComment(int pageIndex, PdfNormalizedRect rect, string contents, string? author = null)
    {
        if (string.IsNullOrWhiteSpace(contents)) return;
        var defaultAuthor = AppSettingsStore.Current.DefaultAnnotationAuthor;
        AnnotationsStore.Add(new AnnotationItem
        {
            PageIndex = pageIndex,
            Kind = AnnotationToolKind.StickyNote,
            Bounds = rect,
            ColorArgb = 0xFFFFD400,
            Text = contents.Trim(),
            Author = string.IsNullOrWhiteSpace(author)
                ? (string.IsNullOrWhiteSpace(defaultAuthor) ? Environment.UserName : defaultAuthor.Trim())
                : author.Trim()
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

    public async Task<string> PrepareCurrentPdfForExportAsync(CancellationToken ct = default)
    {
        var sourcePath = Session.Info.FilePath;
        if (!AnnotationsStore.HasUserEdits && FormFields.Count == 0 && PendingComments.Count == 0)
            return sourcePath;

        var staged = Path.Combine(PdfCreatorService.DraftCacheDirectory, $"export_{Guid.NewGuid():N}.pdf");
        await PdfAnnotationSaver.SaveAsync(
            sourcePath,
            staged,
            AnnotationsStore.Items.ToList(),
            FormFields.ToList(),
            PendingComments.ToList(),
            flatten: false,
            ct,
            DocumentPassword,
            replaceAnnotIndicesByPage: _loadedAnnotIndices);
        _tempCacheFiles.Add(staged);
        return staged;
    }

    public async Task ApplyDocumentTransformAsync(Func<string, string, Task> transformAsync)
    {
        var cacheDir = PdfCreatorService.DraftCacheDirectory;

        var stageIn = Session.Info.FilePath;
        if (AnnotationsStore.Count > 0 || FormFields.Count > 0 || PendingComments.Count > 0)
        {
            var baked = Path.Combine(cacheDir, $"stage_{Guid.NewGuid():N}.pdf");
            await PdfAnnotationSaver.SaveAsync(
                stageIn, baked, AnnotationsStore.Items.ToList(), FormFields.ToList(), PendingComments.ToList(), flatten: false, password: DocumentPassword,
                replaceAnnotIndicesByPage: _loadedAnnotIndices);
            _tempCacheFiles.Add(baked);
            stageIn = baked;
        }

        // Preserve isolated snapshot for document-level Undo before applying transform
        var undoSnapshot = Path.Combine(cacheDir, $"undo_{Guid.NewGuid():N}.pdf");
        File.Copy(stageIn, undoSnapshot, overwrite: true);
        _tempCacheFiles.Add(undoSnapshot);

        var nextCache = Path.Combine(cacheDir, $"edit_{Guid.NewGuid():N}.pdf");
        await transformAsync(stageIn, nextCache);
        _tempCacheFiles.Add(nextCache);

        var newSession = await PdfDocumentSessionFactory.OpenAsync(nextCache, DocumentPassword);
        var oldCache = Cache;
        var oldSession = Session;

        PushDocumentUndo(undoSnapshot);
        _docRedoStack.Clear();
        RebuildUnifiedHistoryFromDocumentStacks();

        Session = newSession;
        ReplaceCache(newSession);
        _suppressDirtyTracking = true;
        try
        {
            SelectedAnnotation = null;
            AnnotationsStore.ClearSilent();
            PendingComments.Clear();
        }
        finally
        {
            _suppressDirtyTracking = false;
        }

        HasBakedDocumentEdits = true;
        IsDirty = true;
        RebuildThumbnails();

        oldCache.Dispose();
        oldSession.Dispose();

        NotifyUndoRedoProperties();
        OnPropertyChanged(nameof(FileSizeDisplay));

        await LoadDocumentMetadataAsync();
        LayoutOptionsChanged?.Invoke();
        DocumentPagesChanged?.Invoke();
        ScheduleRecoverySnapshot(immediate: true, forceBasePdf: true);
    }

    public async Task<bool> UndoDocumentTransformAsync()
    {
        if (_docUndoStack.Count == 0 || _disposed) return false;

        var targetSnapshot = _docUndoStack.Pop();
        if (!File.Exists(targetSnapshot))
        {
            NotifyUndoRedoProperties();
            return false;
        }

        var currentForRedo = Path.Combine(PdfCreatorService.DraftCacheDirectory, $"redo_{Guid.NewGuid():N}.pdf");
        File.Copy(Session.Info.FilePath, currentForRedo, overwrite: true);
        _tempCacheFiles.Add(currentForRedo);
        _docRedoStack.Push(currentForRedo);

        await SwapSessionFromSnapshotAsync(targetSnapshot);
        return true;
    }

    public async Task<bool> RedoDocumentTransformAsync()
    {
        if (_docRedoStack.Count == 0 || _disposed) return false;

        var targetSnapshot = _docRedoStack.Pop();
        if (!File.Exists(targetSnapshot))
        {
            NotifyUndoRedoProperties();
            return false;
        }

        var currentForUndo = Path.Combine(PdfCreatorService.DraftCacheDirectory, $"undo_{Guid.NewGuid():N}.pdf");
        File.Copy(Session.Info.FilePath, currentForUndo, overwrite: true);
        _tempCacheFiles.Add(currentForUndo);
        PushDocumentUndo(currentForUndo);

        await SwapSessionFromSnapshotAsync(targetSnapshot);
        return true;
    }

    private async Task SwapSessionFromSnapshotAsync(string snapshotPath)
    {
        var newSession = await PdfDocumentSessionFactory.OpenAsync(snapshotPath, DocumentPassword);
        var oldCache = Cache;
        var oldSession = Session;

        Session = newSession;
        ReplaceCache(newSession);
        _suppressDirtyTracking = true;
        try
        {
            SelectedAnnotation = null;
            AnnotationsStore.ClearSilent();
            PendingComments.Clear();
        }
        finally
        {
            _suppressDirtyTracking = false;
        }

        HasBakedDocumentEdits = _docUndoStack.Count > 0 || _startedWithBakedEdits;
        RecomputeDirtyState();
        RebuildThumbnails();
        RebuildUnifiedHistoryFromDocumentStacks();

        oldCache.Dispose();
        oldSession.Dispose();

        NotifyUndoRedoProperties();
        OnPropertyChanged(nameof(FileSizeDisplay));

        await LoadDocumentMetadataAsync();
        LayoutOptionsChanged?.Invoke();
        DocumentPagesChanged?.Invoke();
        if (HasUnsavedChanges)
            ScheduleRecoverySnapshot(immediate: true, forceBasePdf: true);
        else
            CancelAndDeleteRecovery();
    }

    private void RebuildUnifiedHistoryFromDocumentStacks()
    {
        _unifiedUndoOrder.Clear();
        for (var i = 0; i < _docUndoStack.Count; i++)
            _unifiedUndoOrder.Push(UndoSource.Document);

        _unifiedRedoOrder.Clear();
        for (var i = 0; i < _docRedoStack.Count; i++)
            _unifiedRedoOrder.Push(UndoSource.Document);
    }

    private void PushDocumentUndo(string snapshotPath)
    {
        _docUndoStack.Push(snapshotPath);
        if (_docUndoStack.Count > MaxDocumentUndoDepth)
        {
            var items = _docUndoStack.ToArray(); // top-first
            _docUndoStack.Clear();
            for (var i = MaxDocumentUndoDepth - 1; i >= 0; i--)
                _docUndoStack.Push(items[i]);
        }
    }

    private void RebuildThumbnails()
    {
        var paneW = Thumbnails.Count > 0 ? Thumbnails[0].ThumbnailWidth + 44.0 : 244.0;
        Thumbnails.Clear();
        for (var i = 0; i < Session.Pages.Count; i++)
        {
            Thumbnails.Add(new PageThumbnailItem(i, Session.Pages[i].AspectRatio, paneW));
        }
        PageCount = Session.PageCount;
        CurrentPageNumber = PageCount > 0 ? Math.Clamp(CurrentPageNumber, 1, PageCount) : 0;
    }

    public void PlaceSignature(int pageIndex, double centerX, double centerY, SavedSignatureEntry sig)
    {
        if (sig.Strokes.Count == 0) return;

        var pageInfo = Session.Pages[Math.Clamp(pageIndex, 0, Math.Max(0, Session.Pages.Count - 1))];
        var pageAspect = pageInfo.AspectRatio; // width / height
        var normW = Math.Clamp(SignatureWidthFraction, AnnotationLimits.MinSignatureWidthPercent / 100.0, AnnotationLimits.MaxSignatureWidthPercent / 100.0);
        var normH = Math.Clamp((normW * pageAspect) / Math.Max(0.4, sig.AspectRatio), 0.03, 0.70);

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

    public void UndoUnified()
    {
        if (_unifiedUndoOrder.Count > 0)
        {
            var src = _unifiedUndoOrder.Pop();
            if (src == UndoSource.Annotation && AnnotationsStore.Undo())
            {
                _unifiedRedoOrder.Push(UndoSource.Annotation);
                NotifyUndoRedoProperties();
                return;
            }
            if (src == UndoSource.Document && _docUndoStack.Count > 0)
            {
                _ = UndoDocumentTransformAsync();
                return;
            }
        }

        if (AnnotationsStore.Undo())
        {
            NotifyUndoRedoProperties();
            return;
        }
        if (_docUndoStack.Count > 0)
            _ = UndoDocumentTransformAsync();
    }

    public void RedoUnified()
    {
        if (_unifiedRedoOrder.Count > 0)
        {
            var src = _unifiedRedoOrder.Pop();
            if (src == UndoSource.Annotation && AnnotationsStore.Redo())
            {
                _unifiedUndoOrder.Push(UndoSource.Annotation);
                NotifyUndoRedoProperties();
                return;
            }
            if (src == UndoSource.Document && _docRedoStack.Count > 0)
            {
                _ = RedoDocumentTransformAsync();
                return;
            }
        }

        if (AnnotationsStore.Redo())
        {
            NotifyUndoRedoProperties();
            return;
        }
        if (_docRedoStack.Count > 0)
            _ = RedoDocumentTransformAsync();
    }

    public AnnotationItem? DuplicateAnnotation(AnnotationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        const double dx = 0.02;
        const double dy = 0.02;
        var nx = Math.Clamp(item.Bounds.X + dx, 0.005, Math.Max(0.005, 0.995 - item.Bounds.Width));
        var ny = Math.Clamp(item.Bounds.Y + dy, 0.005, Math.Max(0.005, 0.995 - item.Bounds.Height));
        var actualDx = nx - item.Bounds.X;
        var actualDy = ny - item.Bounds.Y;

        var copy = new AnnotationItem
        {
            PageIndex = item.PageIndex,
            Kind = item.Kind,
            Bounds = new PdfNormalizedRect(nx, ny, item.Bounds.Width, item.Bounds.Height),
            ColorArgb = item.ColorArgb,
            StrokeWidth = item.StrokeWidth,
            Opacity = item.Opacity,
            FontSize = item.FontSize,
            Text = item.Text,
            Author = item.Author,
            ImagePath = item.ImagePath,
            AttachmentFilePath = item.AttachmentFilePath,
            LinkUrl = item.LinkUrl,
            LinkPageIndex = item.LinkPageIndex,
            LinkDisplayText = item.LinkDisplayText,
            FormMarkSymbol = item.FormMarkSymbol,
            BackgroundCoverArgb = item.BackgroundCoverArgb
        };

        foreach (var s in item.Strokes)
            copy.Strokes.Add(s.Select(p => new NormalizedPoint(p.X + actualDx, p.Y + actualDy, p.Pressure)).ToList());
        foreach (var tr in item.TextRects)
            copy.TextRects.Add(new PdfNormalizedRect(tr.X + actualDx, tr.Y + actualDy, tr.Width, tr.Height));

        AnnotationsStore.Add(copy, $"Duplicate {item.DisplayKind}");
        SelectedAnnotation = copy;
        return copy;
    }

    public async Task SaveToPathAsync(string destinationPath, bool flatten = false, CancellationToken ct = default)
    {
        var sourcePath = Session.Info.FilePath;
        var fullSrc = Path.GetFullPath(sourcePath);
        var fullDst = Path.GetFullPath(destinationPath);
        var isSameFile = string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase);

        // If saving in-place on an already clean document with no edits, still confirm cleanly without rewriting
        if (!flatten && isSameFile && !HasUnsavedChanges && !AnnotationsStore.HasUserEdits && PendingComments.Count == 0 && !HasBakedDocumentEdits)
        {
            CancelAndDeleteRecovery();
            if (!PdfCreatorService.IsInternalDraftPath(fullDst))
                RecentFilesStore.Record(fullDst, PageCount);
            SavedSuccessfully?.Invoke();
            return;
        }

        var releasedForMove = false;
        Action? beforeReplace = null;
        if (isSameFile && Session.HoldsFileHandle)
        {
            beforeReplace = () =>
            {
                Cache.Dispose();
                Session.Dispose();
                releasedForMove = true;
            };
        }

        try
        {
            await PdfAnnotationSaver.SaveAsync(
                sourcePath,
                destinationPath,
                AnnotationsStore.Items.ToList(),
                FormFields.ToList(),
                PendingComments.ToList(),
                flatten,
                ct,
                DocumentPassword,
                beforeReplace,
                replaceAnnotIndicesByPage: _loadedAnnotIndices);
        }
        catch
        {
            // If we released a file-backed session before an unsuccessful move, reopen so the tab stays alive
            if (releasedForMove && !_disposed && File.Exists(sourcePath))
            {
                try
                {
                    var recoveredSession = await PdfDocumentSessionFactory.OpenAsync(sourcePath, DocumentPassword);
                    Session = recoveredSession;
                    ReplaceCache(recoveredSession);
                    LayoutOptionsChanged?.Invoke();
                }
                catch
                {
                }
            }
            throw;
        }

        if (!flatten)
        {
            var newSession = await PdfDocumentSessionFactory.OpenAsync(destinationPath, DocumentPassword, ct);
            var oldCache = Cache;
            var oldSession = Session;

            Session = newSession;
            ReplaceCache(newSession);

            if (!releasedForMove)
            {
                oldCache.Dispose();
                oldSession.Dispose();
            }

            _suppressDirtyTracking = true;
            try
            {
                SelectedAnnotation = null;
                AnnotationsStore.ClearSilent();
                PendingComments.Clear();
            }
            finally
            {
                _suppressDirtyTracking = false;
            }

            var oldLegacyDraft = LegacyDraftSourcePath;
            LegacyDraftSourcePath = null;

            SavedFilePath = destinationPath;
            DisplayTitle = Path.GetFileName(destinationPath);
            IsUnsavedDraft = false;
            IsDirty = false;
            HasBakedDocumentEdits = false;
            _startedWithBakedEdits = false;
            _hasFormFieldEdits = false;
            _docUndoStack.Clear();
            _docRedoStack.Clear();
            _unifiedUndoOrder.Clear();
            _unifiedRedoOrder.Clear();
            RebuildThumbnails();

            // Remove old temp cache files that are no longer needed
            foreach (var tempPath in _tempCacheFiles.ToArray())
            {
                if (!string.Equals(Path.GetFullPath(tempPath), fullDst, StringComparison.OrdinalIgnoreCase))
                    PdfCreatorService.TryDeleteDraftFile(tempPath);
            }
            _tempCacheFiles.Clear();

            // Clean up legacy internal draft once user has saved it to a real location
            if (!string.IsNullOrWhiteSpace(oldLegacyDraft) &&
                !string.Equals(Path.GetFullPath(oldLegacyDraft), fullDst, StringComparison.OrdinalIgnoreCase))
            {
                RecentFilesStore.Remove(oldLegacyDraft);
                PdfCreatorService.TryDeleteLegacyDraftFile(oldLegacyDraft);
            }

            CancelAndDeleteRecovery();

            OnPropertyChanged(nameof(ActiveFilePath));
            OnPropertyChanged(nameof(FileSizeDisplay));
            OnPropertyChanged(nameof(CanUndo));
            OnPropertyChanged(nameof(CanRedo));
            OnPropertyChanged(nameof(CanUndoDocument));
            OnPropertyChanged(nameof(CanRedoDocument));
            OnPropertyChanged(nameof(HasUnsavedChanges));

            await LoadDocumentMetadataAsync();
            DocumentReloadedPreservingView?.Invoke();
            VisualOptionsChanged?.Invoke();
            InteractiveOverlaysChanged?.Invoke();
            DocumentPagesChanged?.Invoke();
            SavedSuccessfully?.Invoke();
        }
        else if (releasedForMove && !_disposed && File.Exists(sourcePath))
        {
            var reopened = await PdfDocumentSessionFactory.OpenAsync(sourcePath, DocumentPassword, ct);
            Session = reopened;
            AttachCrashHandler(reopened);
            ReplaceCache(reopened);
            DocumentReloadedPreservingView?.Invoke();
        }

        if (!PdfCreatorService.IsInternalDraftPath(destinationPath))
            RecentFilesStore.Record(destinationPath, PageCount);
        LoadUserBookmarks();
    }

    public void RestoreRecoveredState(RecoveryManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        _recoveryCreatedUtc = manifest.CreatedUtc == default ? DateTimeOffset.UtcNow : manifest.CreatedUtc;

        _suppressDirtyTracking = true;
        try
        {
            if (manifest.Annotations.Count > 0)
                AnnotationsStore.RestoreItems(manifest.Annotations);

            PendingComments.Clear();
            foreach (var c in manifest.PendingComments)
                PendingComments.Add(c);

            if (manifest.FormFieldValues.Count > 0)
            {
                _pendingRecoveredFormValues = manifest.FormFieldValues.ToList();
                ApplyPendingRecoveredFormValues();
            }
        }
        finally
        {
            _suppressDirtyTracking = false;
        }

        if (manifest.CurrentPageNumber >= 1 && manifest.CurrentPageNumber <= PageCount)
            CurrentPageNumber = manifest.CurrentPageNumber;

        HasBakedDocumentEdits = manifest.HasBakedDocumentEdits;
        _startedWithBakedEdits = manifest.HasBakedDocumentEdits;
        if (!IsUnsavedDraft)
            IsDirty = true;

        RebuildAnnotationsList();
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        InteractiveOverlaysChanged?.Invoke();

        // Claim ownership of this recovery entry with our current PID
        ScheduleRecoverySnapshot(immediate: true, forceBasePdf: false);
    }

    public void ScheduleRecoverySnapshot(bool immediate = false, bool forceBasePdf = false)
    {
        if (_disposed) return;
        if (!HasUnsavedChanges && !AnnotationsStore.HasUserEdits && PendingComments.Count == 0 && !HasBakedDocumentEdits)
            return;

        CancellationToken token;
        lock (_recoverySync)
        {
            CancelAndDisposeCts(ref _recoveryDebounceCts);
            _recoveryDebounceCts = new CancellationTokenSource();
            token = _recoveryDebounceCts.Token;
        }

        var manifest = BuildRecoveryManifest();
        var basePdfPath = Session.Info.FilePath;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!immediate)
                    await Task.Delay(900, token);
                if (token.IsCancellationRequested || _disposed) return;

                RecoveryStore.SaveSnapshot(manifest, basePdfPath, forceCopyBasePdf: forceBasePdf);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        });
    }

    public void FlushRecoverySnapshotSync()
    {
        if (_disposed) return;
        if (!HasUnsavedChanges && !AnnotationsStore.HasUserEdits && PendingComments.Count == 0 && !HasBakedDocumentEdits)
            return;

        lock (_recoverySync)
        {
            CancelAndDisposeCts(ref _recoveryDebounceCts);
        }

        try
        {
            var manifest = BuildRecoveryManifest();
            RecoveryStore.SaveSnapshot(manifest, Session.Info.FilePath, forceCopyBasePdf: false);
        }
        catch
        {
        }
    }

    private void CancelAndDeleteRecovery()
    {
        lock (_recoverySync)
        {
            CancelAndDisposeCts(ref _recoveryDebounceCts);
        }
        RecoveryStore.Delete(RecoveryId);
    }

    private RecoveryManifest BuildRecoveryManifest()
    {
        var formValues = FormFields
            .Select(f => new RecoveryFormFieldValue
            {
                Name = f.Name,
                Kind = f.Kind,
                TextValue = f.TextValue,
                BoolValue = f.BoolValue
            })
            .ToList();

        return new RecoveryManifest
        {
            RecoveryId = RecoveryId,
            DisplayTitle = DisplayTitle,
            OriginalFilePath = IsUnsavedDraft ? null : SavedFilePath,
            LegacyDraftSourcePath = LegacyDraftSourcePath,
            IsUnsavedDraft = IsUnsavedDraft,
            HasBakedDocumentEdits = HasBakedDocumentEdits,
            IsPasswordProtected = IsPasswordProtected,
            PageCount = PageCount,
            CurrentPageNumber = Math.Clamp(CurrentPageNumber, 1, Math.Max(1, PageCount)),
            CreatedUtc = _recoveryCreatedUtc,
            LastUpdatedUtc = DateTimeOffset.UtcNow,
            OwnerProcessId = Environment.ProcessId,
            Annotations = AnnotationsStore.UserEditItems.ToList(),
            FormFieldValues = formValues,
            PendingComments = PendingComments.ToList()
        };
    }

    private void ApplyPendingRecoveredFormValues()
    {
        if (_pendingRecoveredFormValues is null || _pendingRecoveredFormValues.Count == 0 || FormFields.Count == 0)
            return;

        var map = _pendingRecoveredFormValues.ToDictionary(v => v.Name, StringComparer.Ordinal);
        foreach (var field in FormFields)
        {
            if (map.TryGetValue(field.Name, out var saved))
            {
                if (field.Kind is PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton)
                {
                    if (field.BoolValue != saved.BoolValue)
                    {
                        field.BoolValue = saved.BoolValue;
                        field.HasUserModified = true;
                    }
                }
                else if (!string.Equals(field.TextValue, saved.TextValue, StringComparison.Ordinal))
                {
                    field.TextValue = saved.TextValue;
                    field.HasUserModified = true;
                }
            }
        }
        _pendingRecoveredFormValues = null;
    }

    private static bool IsRecoveryPath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        try
        {
            var full = Path.GetFullPath(filePath);
            var root = Path.GetFullPath(RecoveryStore.RecoveryRootDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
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
            var editableTask = PdfEditableAnnotationService.LoadEditableAnnotationsAsync(Session.Info.FilePath, DocumentPassword, _tempCacheFiles);
            await Task.WhenAll(bookmarksTask, annotsTask, formsTask, editableTask);
            if (_disposed) return;

            _loadedAnnotIndices = editableTask.Result.LoadedAnnotIndicesByPage
                .ToDictionary(kv => kv.Key, kv => (IReadOnlySet<int>)kv.Value);
            _suppressDirtyTracking = true;
            try
            {
                AnnotationsStore.LoadFromPdfSilent(editableTask.Result.Items);
            }
            finally
            {
                _suppressDirtyTracking = false;
            }
            Cache.InvalidateAll();
            VisualOptionsChanged?.Invoke();

            Bookmarks.Clear();
            foreach (var n in bookmarksTask.Result)
                Bookmarks.Add(n);

            _existingPdfAnnotations.Clear();
            _existingPdfAnnotations.AddRange(annotsTask.Result);
            RebuildAnnotationsList();

            FormFields.Clear();
            foreach (var f in formsTask.Result)
                FormFields.Add(f);
            ActiveFormFieldIndex = -1;

            ApplyPendingRecoveredFormValues();
            OnPropertyChanged(nameof(HasInteractiveFormFields));
            FormFieldsLoaded?.Invoke();
            InteractiveOverlaysChanged?.Invoke();
        }
        catch
        {
        }
    }

    public void ToggleHighlightFormFields()
    {
        HighlightFormFields = !HighlightFormFields;
        InteractiveOverlaysChanged?.Invoke();
    }

    public PdfInteractiveFormField? FocusNextFormField(int delta = 1)
    {
        if (FormFields.Count == 0) return null;
        if (ActiveFormFieldIndex < 0)
            ActiveFormFieldIndex = delta >= 0 ? 0 : FormFields.Count - 1;
        else
            ActiveFormFieldIndex = (ActiveFormFieldIndex + delta + FormFields.Count) % FormFields.Count;

        var target = FormFields[ActiveFormFieldIndex];
        CurrentPageNumber = Math.Clamp(target.PageIndex + 1, 1, Math.Max(1, PageCount));
        FormFieldFocused?.Invoke(target);
        return target;
    }

    public void ClearAllFormFields()
    {
        if (FormFields.Count == 0) return;
        var changed = false;
        foreach (var field in FormFields)
        {
            if (field.IsReadOnly) continue;
            if (field.Kind is PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton)
            {
                if (field.BoolValue)
                {
                    field.BoolValue = false;
                    field.HasUserModified = true;
                    changed = true;
                }
            }
            else if (!string.IsNullOrEmpty(field.TextValue))
            {
                field.TextValue = string.Empty;
                field.HasUserModified = true;
                changed = true;
            }
        }
        if (changed)
        {
            MarkEdited();
            InteractiveOverlaysChanged?.Invoke();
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
        CancelAndDisposeCts(ref _searchCts);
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
        CancelAndDisposeCts(ref _searchCts);
        SearchMatches.Clear();
        ActiveSearchMatchIndex = -1;
        OnPropertyChanged(nameof(SearchStatusText));
        VisualOptionsChanged?.Invoke();
    }

    private static void CancelAndDisposeCts(ref CancellationTokenSource? cts)
    {
        var current = Interlocked.Exchange(ref cts, null);
        if (current is null) return;
        try { current.Cancel(); } catch (ObjectDisposedException) { }
        current.Dispose();
    }

    [ObservableProperty]
    public partial bool IsSleeping { get; set; }

    public DateTimeOffset LastActiveUtc { get; set; } = DateTimeOffset.UtcNow;
    public (double HorizontalOffset, double VerticalOffset, float ZoomFactor, double ReflowOffset)? SavedScrollState { get; set; }
    public event Action? Sleeping;
    public event Action? WokeUp;
    public event Action<string>? WakeFailed;
    public event Action<string>? SessionCrashed;
    private int _crashReloadAttempts;
    private const int MaxCrashReloadAttempts = 3;

    private void AttachCrashHandler(IPdfDocumentSession session)
    {
        session.Crashed += OnBackingSessionCrashed;
    }

    private void DetachCrashHandler(IPdfDocumentSession session)
    {
        session.Crashed -= OnBackingSessionCrashed;
    }

    private void OnBackingSessionCrashed(string reason)
    {
        if (_disposed || IsSleeping) return;
        SessionCrashed?.Invoke(reason);
    }

    public async Task<bool> ReloadAfterCrashAsync(CancellationToken ct = default)
    {
        if (_disposed) return false;
        if (_crashReloadAttempts >= MaxCrashReloadAttempts)
        {
            WakeFailed?.Invoke($"'{DisplayTitle}' crashed repeatedly. Please close and reopen this tab.");
            return false;
        }

        _crashReloadAttempts++;
        var sourcePath = ActiveFilePath;
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            WakeFailed?.Invoke($"Could not reload '{DisplayTitle}' because the file was moved or deleted.");
            return false;
        }

        try
        {
            var oldSession = Session;
            DetachCrashHandler(oldSession);
            Cache.Dispose();
            oldSession.Dispose();

            var reopened = await PdfDocumentSessionFactory.OpenAsync(sourcePath, DocumentPassword, ct);
            if (_disposed)
            {
                reopened.Dispose();
                return false;
            }

            Session = reopened;
            AttachCrashHandler(reopened);
            ReplaceCache(reopened);
            IsSleeping = false;
            LastActiveUtc = DateTimeOffset.UtcNow;
            UpdateHeader();
            WokeUp?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            WakeFailed?.Invoke($"Could not reload '{DisplayTitle}': {ex.Message}");
            return false;
        }
    }

    public event Action<ViewportPageCache, ViewportPageCache>? CacheReplaced;

    private void ReplaceCache(IPdfDocumentSession session)
    {
        var oldCache = Cache;
        var newCache = new ViewportPageCache(
            session,
            prefetchMargin: Services.PowerEfficiencyService.ActivePrefetchMargin,
            maxCacheBytes: Services.PowerEfficiencyService.ActiveCacheBudgetBytes)
        {
            MaxRenderWidthPx = Services.PowerEfficiencyService.ActiveMaxRenderWidthPx,
            MaxRenderMegapixels = Services.PowerEfficiencyService.ActiveMaxRenderMegapixels
        };
        Cache = newCache;
        CacheReplaced?.Invoke(oldCache, newCache);
    }

    public void ApplyPowerBudget()
    {
        if (IsSleeping) return;
        Cache.PrefetchMargin = Services.PowerEfficiencyService.ActivePrefetchMargin;
        Cache.MaxCacheBytes = Services.PowerEfficiencyService.ActiveCacheBudgetBytes;
        Cache.MaxRenderWidthPx = Services.PowerEfficiencyService.ActiveMaxRenderWidthPx;
        Cache.MaxRenderMegapixels = Services.PowerEfficiencyService.ActiveMaxRenderMegapixels;
    }

    public bool Sleep(bool isSavingOrBusy = false)
    {
        if (_disposed || IsSleeping || isSavingOrBusy)
            return false;

        var sourcePath = ActiveFilePath;
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return false;

        if (HasUnsavedChanges)
        {
            FlushRecoverySnapshotSync();
        }

        CancelAndDisposeCts(ref _searchCts);
        IsSearching = false;
        Sleeping?.Invoke();
        DetachCrashHandler(Session);
        Cache.Dispose();
        Session.Dispose();
        IsSleeping = true;
        UpdateHeader();
        return true;
    }

    public async Task<bool> WakeAsync(CancellationToken ct = default)
    {
        if (_disposed || !IsSleeping)
            return true;

        var sourcePath = ActiveFilePath;
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            WakeFailed?.Invoke($"Could not wake '{DisplayTitle}' because the file was moved or deleted.");
            return false;
        }

        try
        {
            var reopened = await PdfDocumentSessionFactory.OpenAsync(sourcePath, DocumentPassword, ct);
            if (_disposed)
            {
                reopened.Dispose();
                return false;
            }

            Session = reopened;
            AttachCrashHandler(reopened);
            ReplaceCache(reopened);
            IsSleeping = false;
            LastActiveUtc = DateTimeOffset.UtcNow;
            UpdateHeader();
            WokeUp?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            WakeFailed?.Invoke($"Could not reload '{DisplayTitle}': {ex.Message}");
            return false;
        }
    }

    public override void Dispose()
    {
        if (_disposed) return;

        // Preserve crash/unexpected-close recovery unless the user explicitly saved or closed/discarded this tab
        if (DiscardRecoveryOnDispose || !HasUnsavedChanges)
        {
            CancelAndDeleteRecovery();
        }
        else
        {
            FlushRecoverySnapshotSync();
        }

        _disposed = true;
        AnnotationsStore.Changed -= OnAnnotationStoreChanged;
        AnnotationsStore.ActionRecorded -= OnAnnotationActionRecorded;
        CancelAndDisposeCts(ref _searchCts);
        lock (_recoverySync)
        {
            CancelAndDisposeCts(ref _recoveryDebounceCts);
        }
        Cache.Dispose();
        if (!IsSleeping)
        {
            Session.Dispose();
        }

        foreach (var path in _tempCacheFiles)
        {
            PdfCreatorService.TryDeleteDraftFile(path);
        }
        _tempCacheFiles.Clear();
    }
}
