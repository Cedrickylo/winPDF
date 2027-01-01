using System.Buffers;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using WinPdf.App.Services;
using WinPdf.App.ViewModels;
using WinPdf.Core.Annotations;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;

namespace WinPdf.App.Controls;

public sealed partial class PdfViewportControl : UserControl
{
    private const double SingleBasePageWidth = 820.0;
    private const double SpreadBasePageWidth = 560.0;
    private const double PageSpacing = 14.0;
    private const double SpreadGap = 12.0;
    private const double HostPaddingX = 24.0;
    private const double HostPaddingY = 18.0;
    private const double HostPaddingBottom = 32.0;

    private const int ZoomedBaseMaxWidthPx = 1280;
    private const int RegionRenderMinFullWidthPx = 1400;
    private const int LowResScrollPreviewWidthPx = 640;
    private const float MinZoom = 0.25f;
    private const float MaxZoom = 5.0f;
    private const float ZoomNoOpEpsilon = 0.0002f;
    private const float ZoomBoundaryEpsilon = 0.0005f;
    private const float ZoomBoundsTolerance = 0.0002f;
    private const float PendingZoomMatchEpsilon = 0.0005f;

    private DocumentTabViewModel? _viewModel;
    private readonly List<PageSlot> _slots = [];
    private (double Start, double Size)[] _slotAxisIntervals = [];
    private double _pagesUnscaledWidth;
    private double _pagesUnscaledHeight;
    private PendingZoomState? _pendingZoom;
    private PointerRoutedEventArgs? _lastHandledWheelArgs;
    private UIElement? _viewportScrollTemplateRoot;
    private readonly PointerEventHandler _wheelHandler;
    private float _lastViewChangedZoom = 1.0f;
    private long _lastZoomActivityTicks;
    private float _lastValidZoom = 1.0f;
    private double _lastValidH;
    private double _lastValidV;
    private bool _hasLastValidView;
    private bool _clampingOutOfBoundsZoom;
    private long _lastOutOfBoundsClampTicks;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _zoomSettleTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _scrollSettleTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _regionSettleTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _idleTrimTimer;

    private bool _isPanning;
    private Point _panStartPoint;
    private double _panStartH;
    private double _panStartV;
    private float _lastZoomRendered = 1.0f;
    private double _lastRasterizationScale;
    private XamlRoot? _subscribedXamlRoot;
    private float? _preferredZoomBeforeShrink;
    private bool _applyingAutoShrink;
    private DefaultZoomPreference? _pendingInitialZoomPreference;
    private bool _hasCompletedInitialFit;
    private bool _initialZoomDispatchPending;
    private bool _resizeAutoFitDispatchPending;
    private int _initialZoomRetryCount;
    private double _lastKnownViewportWidth;
    private bool _wasSuspended;
    private long _renderEpoch;
    private long _highlightsVersion;
    private int _lastScrollFirstVisible = -1;
    private int _lastScrollLastVisible = -1;
    private CancellationTokenSource? _reflowCts;
    private readonly Lock _renderLimiterGate = new();
    private int _activeRenderCount;
    private readonly Queue<TaskCompletionSource> _renderWaiters = [];

    // Active M2 drawing & element manipulation state (zero overhead in Read mode)
    private PageSlot? _drawingSlot;
    private uint? _activePointerId;
    private PointerDeviceType _activePointerDeviceType = PointerDeviceType.Mouse;
    private Point _dragStartLocal;
    private List<NormalizedPoint>? _activeInkStroke;
    private Polyline? _activeInkPolyline;
    private UIElement? _activeShapePreview;
    private bool _isErasing;

    // Element selection, move, corner-resize, and rotation state
    private AnnotationItem? _manipulatingItem;
    private int _resizeCorner = -1; // -2 = rotate, -1 = move, 0 = NW, 1 = NE, 2 = SW, 3 = SE
    private PdfNormalizedRect _origBounds;
    private List<List<NormalizedPoint>>? _origStrokes;
    private double _origFontSize;
    private double _origRotationDegrees;
    private double _rotateStartAngleDeg;
    private AnnotationSnapshot? _origSnapshot;
    private NormalizedPoint _dragStartNorm;
    private bool _manipulatedMoved;
    private DateTimeOffset _lastClickTime;
    private string? _lastClickedItemId;

    // Multi-touch gesture coordinator state (Read, Annotate, Edit, and Reflow)
    private enum TouchGestureState { Idle, PendingTouch, SingleTouchActive, TwoFingerGesture }
    private sealed class TouchContact(Point startPos, Point curPos, DateTimeOffset downTime, Pointer pointer, bool supportsNativePinch)
    {
        public Point StartPos { get; } = startPos;
        public Point CurrentPos { get; set; } = curPos;
        public DateTimeOffset DownTime { get; } = downTime;
        public Pointer Pointer { get; } = pointer;
        public bool SupportsNativePinch { get; } = supportsNativePinch;
        public long LastActivityTicks { get; set; } = Environment.TickCount64;
    }

    private sealed class PendingZoomState
    {
        public float TargetZoom { get; set; }
        public double ContentX { get; set; }
        public double ContentY { get; set; }
        public double AnchorX { get; set; }
        public double AnchorY { get; set; }
        public double TargetH { get; set; }
        public double TargetV { get; set; }
        public bool IsHorizontallyCentered { get; set; }
        public bool IsVerticallyCentered { get; set; }
        public int CorrectionAttempts { get; set; }
        public long TimestampTicks { get; set; }
    }

    private readonly Dictionary<uint, TouchContact> _touchContacts = [];
    private TouchGestureState _touchState = TouchGestureState.Idle;
    private double _pinchStartH;
    private double _pinchStartV;
    private float _pinchStartZoom = 1.0f;
    private Point _pinchStartMid;
    private double _pinchStartDist;
    private bool _pinchNeedsRebase;
    private static readonly object SelectionAdornerHitTag = new();
    private static readonly object MovableObjectHitTag = new();
    private bool _isTwoFingerGesture;
    private bool _usingNativeTwoFingerPinch;
    private bool _manualTwoFingerManipulationOverride;
    private bool _touchDragScrollLocked;
    private bool _suppressTouchCaptureLossRemoval;
    private bool _manipulatingSkipTouchSlop;
    private Point _manipulatingTouchStartLocal;
    private uint? _lastPageSlotTouchPointerId;
    private AnnotationItem? _touchLongPressAnnotation;
    private long _suppressTouchRightTappedUntilTicks;
    private float _reflowPinchStartZoom = 1.0f;
    private double _reflowPinchStartDist;
    private bool _activePenDown;
    private uint? _activePenPointerId;
    private AnnotationItem? _preTouchSelectedAnnotation;
    private bool _touchEraseBatchActive;
    private PageSlot? _pendingSpotSlot;
    private AnnotationToolKind _pendingSpotTool;
    private NormalizedPoint _pendingSpotNorm;
    private Point _pendingSpotStartPos;
    private uint? _pendingSpotPointerId;
    private DateTimeOffset _lastReadTapTime;
    private Point _lastReadTapPos;

    // Auto-inverting overlay scrollbar state
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _scrollbarHideTimer;
    private bool _pointerOverScrollbar;
    private bool _draggingVerticalThumb;
    private bool _draggingHorizontalThumb;
    private double _thumbDragStartPos;
    private double _thumbDragStartOffset;
    private bool _verticalThumbUseLight;
    private bool _horizontalThumbUseLight;
    private bool _verticalThumbInitialized;
    private bool _horizontalThumbInitialized;
    private static readonly SolidColorBrush LightThumbFill = new(Color.FromArgb(217, 255, 255, 255));
    private static readonly SolidColorBrush LightThumbBorder = new(Color.FromArgb(102, 0, 0, 0));
    private static readonly SolidColorBrush DarkThumbFill = new(Color.FromArgb(184, 20, 20, 24));
    private static readonly SolidColorBrush DarkThumbBorder = new(Color.FromArgb(85, 255, 255, 255));

    // Click-to-open link tracking (distinguishes crisp click from pan drag)
    private PageSlot? _linkClickSlot;
    private Point _linkClickScreenPos;
    private NormalizedPoint _linkClickNorm;

    // Embedded paperclip pin drag-to-move / click tracking (Edit & Annotate modes)
    private string? _draggingPinFileName;
    private Point _draggingPinStartLocal;
    private bool _draggingPinMoved;
    private Border? _draggingPinPreview;

    // PDF text selection state (Read, Annotate/Edit Select tool, Convert; excluded in Organize)
    private int _textSelectPageIndex = -1;
    private NormalizedPoint _textSelectStartNorm;
    private NormalizedPoint _textSelectEndNorm;
    private List<PdfNormalizedRect> _textSelectLineRects = [];
    private string _selectedText = string.Empty;
    private PageSlot? _textSelectSlot;
    private uint? _textSelectPointerId;
    private Point _textSelectStartLocal;
    private NormalizedPoint _textSelectDragStartNorm;
    private NormalizedPoint _textSelectDragEndNorm;
    private bool _textSelectDragging;
    private bool _textSelectWordSnap;
    private int _textSelectHandleDragMode; // 0 = none, 1 = start handle, 2 = end handle
    private Point _lastTextTapPos;
    private uint? _pendingTouchTextTapPointerId;
    private int _pendingTouchTextTapPageIndex = -1;
    private Point _pendingTouchTextTapStartPos;
    private DateTimeOffset _pendingTouchTextTapDownTime;
    private int _lastTouchTextTapPageIndex = -1;
    private DateTimeOffset _lastTouchTextTapReleaseTime;
    private bool _textSelectionCreatedByCurrentTouch;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _textSelectThrottleTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _textSelectAutoScrollTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _touchLongPressTimer;
    private PageSlot? _touchLongPressSlot;
    private uint? _touchLongPressPointerId;
    private Pointer? _touchLongPressPointer;
    private Point _touchLongPressStartLocal;
    private NormalizedPoint _touchLongPressNorm;
    private Point _lastTextSelectViewportPos;
    private bool _hasLastTextSelectViewportPos;
    private long _lastTextSelectQueryTicks;
    private bool _hasPendingTextSelectEnd;

    public bool HasTextSelection => _textSelectPageIndex >= 0 && _textSelectLineRects.Count > 0 && !string.IsNullOrEmpty(_selectedText);
    public int SelectedTextPageIndex => _textSelectPageIndex;
    public string SelectedText => _selectedText;
    public IReadOnlyList<PdfNormalizedRect> SelectedTextRects => _textSelectLineRects;

    public PdfViewportControl()
    {
        InitializeComponent();

        _zoomSettleTimer = DispatcherQueue.CreateTimer();
        _zoomSettleTimer.Interval = TimeSpan.FromMilliseconds(200);
        _zoomSettleTimer.IsRepeating = false;
        _zoomSettleTimer.Tick += (_, _) =>
        {
            if (IsZoomOutOfBounds(ViewportScroll.ZoomFactor)) return;
            if (!_isTwoFingerGesture)
            {
                if (GetFreshPendingZoom() is { } p && Math.Abs(ClampZoom(ViewportScroll.ZoomFactor) - p.TargetZoom) < PendingZoomMatchEpsilon)
                    _pendingZoom = null;
                if (_pendingZoom is null)
                    UpdateCurrentPageIndicator();
            }
            _ = RefreshVisiblePagesAsync(forceRerender: true, allowHighRes: true);
            if (_viewModel is { } zvm &&
                zvm.ActiveMode is AppWorkspaceMode.Annotate or AppWorkspaceMode.Edit &&
                !zvm.HideAnnotations &&
                _slots.Count > 0 &&
                zvm.LayoutMode != PageLayoutMode.Reflow)
            {
                var (firstVis, lastVis) = GetVisiblePageRange();
                for (var i = Math.Max(0, firstVis); i <= Math.Min(_slots.Count - 1, lastVis); i++)
                    PopulateInteractiveLayer(_slots[i], zvm);
            }
            RestoreTextSelectionContextMenuIfVisible();
        };

        _scrollSettleTimer = DispatcherQueue.CreateTimer();
        _scrollSettleTimer.Interval = TimeSpan.FromMilliseconds(160);
        _scrollSettleTimer.IsRepeating = false;
        _scrollSettleTimer.Tick += (_, _) =>
        {
            if (IsZoomOutOfBounds(ViewportScroll.ZoomFactor)) return;
            if (!_isTwoFingerGesture)
            {
                if (GetFreshPendingZoom() is { } p && Math.Abs(ClampZoom(ViewportScroll.ZoomFactor) - p.TargetZoom) < PendingZoomMatchEpsilon)
                    _pendingZoom = null;
                if (_pendingZoom is null)
                    UpdateCurrentPageIndicator();
            }
            _ = RefreshVisiblePagesAsync(forceRerender: false, allowHighRes: true);
            RestoreTextSelectionContextMenuIfVisible();
        };

        _regionSettleTimer = DispatcherQueue.CreateTimer();
        _regionSettleTimer.Interval = TimeSpan.FromMilliseconds(130);
        _regionSettleTimer.IsRepeating = false;

        _textSelectThrottleTimer = DispatcherQueue.CreateTimer();
        _textSelectThrottleTimer.Interval = TimeSpan.FromMilliseconds(20);
        _textSelectThrottleTimer.IsRepeating = false;
        _textSelectThrottleTimer.Tick += (_, _) => FlushPendingTextSelection();

        _textSelectAutoScrollTimer = DispatcherQueue.CreateTimer();
        _textSelectAutoScrollTimer.Interval = TimeSpan.FromMilliseconds(16);
        _textSelectAutoScrollTimer.IsRepeating = true;
        _textSelectAutoScrollTimer.Tick += (_, _) => OnTextSelectAutoScrollTick();

        _touchLongPressTimer = DispatcherQueue.CreateTimer();
        _touchLongPressTimer.Interval = TimeSpan.FromMilliseconds(TouchPinchArbitration.TouchRightClickHoldMs);
        _touchLongPressTimer.IsRepeating = false;
        _touchLongPressTimer.Tick += (_, _) => OnTouchLongPressTick();
        _regionSettleTimer.Tick += (_, _) =>
        {
            if (IsZoomOutOfBounds(ViewportScroll.ZoomFactor)) return;
            _ = RefreshZoomedRegionsAsync();
        };

        _idleTrimTimer = DispatcherQueue.CreateTimer();
        _idleTrimTimer.Interval = TimeSpan.FromSeconds(12);
        _idleTrimTimer.IsRepeating = false;
        _idleTrimTimer.Tick += (_, _) =>
        {
            var vm = _viewModel;
            if (vm is null || vm.IsSleeping || _isPanning || _isTwoFingerGesture) return;
            lock (_renderLimiterGate)
            {
                if (_activeRenderCount > 0) return;
            }
            vm.Session.TrimWorkingSet();
        };

        _scrollbarHideTimer = DispatcherQueue.CreateTimer();
        _scrollbarHideTimer.Interval = TimeSpan.FromMilliseconds(1600);
        _scrollbarHideTimer.IsRepeating = false;
        _scrollbarHideTimer.Tick += (_, _) =>
        {
            if (!_pointerOverScrollbar && !_draggingVerticalThumb && !_draggingHorizontalThumb)
            {
                OverlayVerticalBarHost.Opacity = 0.0;
                OverlayHorizontalBarHost.Opacity = 0.0;
            }
        };

        Loaded += PdfViewportControl_Loaded;
        Unloaded += PdfViewportControl_Unloaded;
        RootGrid.RightTapped += RootGrid_RightTapped;

        RefreshAnimationSettings();

        // Intercept touch contacts at RootGrid (including handled events) for rock-solid multi-touch arbitration
        RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(RootGrid_PointerPressed_MultiTouch), true);
        RootGrid.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(RootGrid_PointerMoved_MultiTouch), true);
        RootGrid.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(RootGrid_PointerReleased_MultiTouch), true);
        RootGrid.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(RootGrid_PointerCanceled_MultiTouch), true);
        RootGrid.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(RootGrid_PointerCaptureLost_MultiTouch), true);

        // Prevent focus restoration (e.g. closing text-selection or page context menus) from
        // auto-scrolling ViewportScroll to the top of a page; keep BringIntoView working for form fields.
        ViewportContentHost.BringIntoViewRequested += (_, args) =>
        {
            if (!IsInsideInteractiveFormControl(args.OriginalSource as DependencyObject, ViewportContentHost))
                args.Handled = true;
        };

        // Intercept wheel events on ViewportContentHost AND ViewportScroll's template root (inside ScrollViewer)
        // BEFORE ScrollViewer's built-in OnPointerWheelChanged class handler runs, so Ctrl+Wheel zoom and
        // Shift+Wheel horizontal scroll work identically over pages, empty margins (e.g. at 25% zoom),
        // and below the last page without fighting ScrollViewer's native wheel handler.
        _wheelHandler = new PointerEventHandler(ViewportScroll_PointerWheelChanged);
        ViewportContentHost.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        ViewportScroll.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        ViewportScroll.Loaded += (_, _) => AttachViewportScrollTemplateWheelHandler();
    }

    private void AttachViewportScrollTemplateWheelHandler()
    {
        ViewportScroll.ApplyTemplate();
        if (VisualTreeHelper.GetChildrenCount(ViewportScroll) > 0 &&
            VisualTreeHelper.GetChild(ViewportScroll, 0) is UIElement root &&
            !ReferenceEquals(root, _viewportScrollTemplateRoot))
        {
            DetachViewportScrollTemplateWheelHandler();
            _viewportScrollTemplateRoot = root;
            _viewportScrollTemplateRoot.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        }
    }

    private void DetachViewportScrollTemplateWheelHandler()
    {
        if (_viewportScrollTemplateRoot is not null)
        {
            _viewportScrollTemplateRoot.RemoveHandler(UIElement.PointerWheelChangedEvent, _wheelHandler);
            _viewportScrollTemplateRoot = null;
        }
    }

    private void RootGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.Handled || _viewModel is null) return;
        if (e.PointerDeviceType == PointerDeviceType.Touch &&
            Environment.TickCount64 < _suppressTouchRightTappedUntilTicks)
        {
            e.Handled = true;
            return;
        }
        if (HasTextSelection && _textSelectPageIndex >= 0 && _textSelectPageIndex < _slots.Count)
        {
            RequestTextSelectionContextMenu(_slots[_textSelectPageIndex]);
            e.Handled = true;
            return;
        }
        var pageIdx = Math.Clamp(_viewModel.CurrentPageNumber - 1, 0, Math.Max(0, _viewModel.PageCount - 1));
        var pos = e.GetPosition(RootGrid);
        PageContextMenuRequested?.Invoke(pageIdx, RootGrid, pos);
        e.Handled = true;
    }

    private bool _subscribedSystemEffects;

    private void OnSystemPreferencesChanged()
    {
        DispatcherQueue.TryEnqueue(RefreshAnimationSettings);
    }

    public void RefreshAnimationSettings()
    {
        var enabled = !PowerEfficiencyService.IsLowEndHardware && SystemEffectsService.EffectiveAnimationsEnabled;
        if (!enabled)
        {
            OverlayVerticalBarHost.OpacityTransition = null;
            OverlayHorizontalBarHost.OpacityTransition = null;
            OverlayVerticalThumb.BackgroundTransition = null;
            OverlayHorizontalThumb.BackgroundTransition = null;
        }
        else
        {
            OverlayVerticalBarOpacityTrans.Duration = TimeSpan.FromMilliseconds(180);
            OverlayHorizontalBarOpacityTrans.Duration = TimeSpan.FromMilliseconds(180);
            OverlayVerticalThumbBgTrans.Duration = TimeSpan.FromMilliseconds(120);
            OverlayHorizontalThumbBgTrans.Duration = TimeSpan.FromMilliseconds(120);
            OverlayVerticalBarHost.OpacityTransition = OverlayVerticalBarOpacityTrans;
            OverlayHorizontalBarHost.OpacityTransition = OverlayHorizontalBarOpacityTrans;
            OverlayVerticalThumb.BackgroundTransition = OverlayVerticalThumbBgTrans;
            OverlayHorizontalThumb.BackgroundTransition = OverlayHorizontalThumbBgTrans;
        }
    }

    private void PdfViewportControl_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribedSystemEffects)
        {
            SystemEffectsService.PreferencesChanged += OnSystemPreferencesChanged;
            _subscribedSystemEffects = true;
        }
        RefreshAnimationSettings();
        SubscribeToXamlRoot();
        AttachViewportScrollTemplateWheelHandler();
        var scale = DisplayScaleHelper.GetScaleForElement(this);
        if (_viewModel is not null && (_wasSuspended || Math.Abs(scale - _lastRasterizationScale) > 0.01))
        {
            _lastRasterizationScale = scale;
            if (_wasSuspended && PowerEfficiencyService.CurrentMode != AppPowerMode.Suspended)
            {
                _wasSuspended = false;
                ResumeIfNeeded();
            }
            else if (!_wasSuspended)
            {
                _ = RefreshVisiblePagesAsync(forceRerender: true);
            }
        }
        RestoreTextSelectionContextMenuIfVisible();
    }

    private void PdfViewportControl_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribedSystemEffects)
        {
            SystemEffectsService.PreferencesChanged -= OnSystemPreferencesChanged;
            _subscribedSystemEffects = false;
        }
        UnsubscribeFromXamlRoot();
        DetachViewportScrollTemplateWheelHandler();
        UnlockTouchDragScroll();
        ClearAllTouchContactsAfterPopup();
        TextSelectionContextMenuDismissRequested?.Invoke();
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
            if (_viewModel is not null && _viewModel.LayoutMode != PageLayoutMode.Reflow)
            {
                _ = RefreshVisiblePagesAsync(forceRerender: true);
            }
        }
    }

    public event Action<int, PdfNormalizedRect>? CommentSpotClicked;
    public event Action<int, PdfNormalizedRect>? TextBoxSpotClicked;
    public event Action<int, PdfNormalizedRect>? AddTextSpotClicked;
    public event Action<int, PdfNormalizedRect, string, double>? ExistingTextLineClicked;
    public event Action<int, PdfNormalizedRect>? ImageRectDragged;
    public event Action<int, PdfNormalizedRect>? LinkRectDragged;
    public event Action<int, double, double>? StampSpotClicked;
    public event Action<int, double, double>? FormMarkSpotClicked;
    public event Action<int, double, double>? SignatureSpotClicked;
    public event Action<int, double, double>? AttachmentSpotClicked;
    public event Action<AnnotationItem>? AnnotationDoubleClicked;
    public event Action<string?, int?>? LinkActivated;
    public event Action<AnnotationItem?, PdfAnnotationSummary?>? StickyNoteActivated;
    public event Action<string>? AttachmentPinClicked;
    public event Action<string, int, double, double>? AttachmentPinMoved;
    public event Action<string>? AttachmentPinDeleteRequested;
    public event Action<int, UIElement, Point>? PageContextMenuRequested;
    public event Action<int, UIElement, Point, Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode, Rect>? TextSelectionContextMenuRequested;
    public event Action? TextSelectionContextMenuDismissRequested;
    public event Action<AnnotationItem, UIElement, Point>? AnnotationContextMenuRequested;
    public event Action? CopyRestricted;
    public event Action? SuspectTextEncodingCopied;

    public void Attach(DocumentTabViewModel viewModel)
    {
        Detach();
        _viewModel = viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.NavigationRequested += OnNavigationRequested;
        _viewModel.SearchMatchFocused += OnSearchMatchFocused;
        _viewModel.AnnotationFocused += OnAnnotationFocused;
        _viewModel.FormFieldFocused += OnFormFieldFocused;
        _viewModel.VisualOptionsChanged += OnVisualOptionsChanged;
        _viewModel.LayoutOptionsChanged += OnLayoutOptionsChanged;
        _viewModel.DocumentReloadedPreservingView += OnDocumentReloadedPreservingView;
        _viewModel.InteractiveOverlaysChanged += OnInteractiveOverlaysChanged;
        _viewModel.CacheReplaced += OnCacheReplaced;
        _viewModel.Cache.PageEvicted += OnCachePageEvicted;

        RebuildLayout();
    }

    public void ResumeIfNeeded()
    {
        if (_viewModel is null || _viewModel.IsSleeping) return;
        if (_viewModel.LayoutMode == PageLayoutMode.Reflow)
        {
            if (ReflowHost.Children.Count == 0)
                _ = LoadReflowViewAsync();
            return;
        }

        _lastScrollFirstVisible = -1;
        _lastScrollLastVisible = -1;
        if (_slots.Count == 0 && _viewModel.PageCount > 0)
            RebuildPageSlots();
        _ = RefreshVisiblePagesAsync(forceRerender: true, allowHighRes: true);
    }

    public (double HorizontalOffset, double VerticalOffset, float ZoomFactor, double ReflowOffset) CaptureScrollState()
    {
        var pending = GetFreshPendingZoom();
        if (pending is not null)
        {
            return (
                pending.TargetH,
                pending.TargetV,
                pending.TargetZoom,
                ReflowScroll.VerticalOffset);
        }

        return (
            ViewportScroll.HorizontalOffset,
            ViewportScroll.VerticalOffset,
            ClampZoom(ViewportScroll.ZoomFactor),
            ReflowScroll.VerticalOffset);
    }

    public void RestoreScrollState((double HorizontalOffset, double VerticalOffset, float ZoomFactor, double ReflowOffset) state)
    {
        if (_viewModel is null) return;
        _pendingZoom = null;
        if (_viewModel.LayoutMode == PageLayoutMode.Reflow)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                ReflowScroll.UpdateLayout();
                ReflowScroll.ChangeView(null, state.ReflowOffset, null, disableAnimation: true);
            });
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            ViewportScroll.UpdateLayout();
            ViewportScroll.ChangeView(
                state.HorizontalOffset,
                state.VerticalOffset,
                ClampZoom(state.ZoomFactor),
                disableAnimation: true);
        });
    }

    public void ReleaseAllBitmaps()
    {
        _zoomSettleTimer.Stop();
        _scrollSettleTimer.Stop();
        _regionSettleTimer.Stop();
        _idleTrimTimer.Stop();
        _scrollbarHideTimer.Stop();
        Interlocked.Increment(ref _renderEpoch);
        foreach (var slot in _slots)
        {
            slot.Image.Source = null;
            slot.CancelPendingRenders();
            slot.RegionSurface.ClearTiles();
            slot.LastRenderedWidth = 0;
            slot.LastRegionRect = default;
            slot.LastRegionFullWidthPx = 0;
            slot.LuminanceGrid = null;
            slot.LastHighlightsVersion = -1;
        }
    }

    public void ApplyPowerMode()
    {
        var vm = _viewModel;
        if (vm is null) return;
        vm.ApplyPowerBudget();

        var desiredIdleTrim = TimeSpan.FromSeconds(PowerEfficiencyService.ActiveIdleTrimDelaySeconds);
        if (_idleTrimTimer.Interval != desiredIdleTrim)
            _idleTrimTimer.Interval = desiredIdleTrim;

        if (PowerEfficiencyService.CurrentMode == AppPowerMode.Suspended)
        {
            _wasSuspended = true;
            ReleaseAllBitmaps();
            vm.Cache.InvalidateAll();
            return;
        }

        if (_wasSuspended && !vm.IsSleeping && IsLoaded && Visibility == Visibility.Visible)
        {
            _wasSuspended = false;
            // Enqueue on the UI dispatcher so the restored window's ViewportWidth/ViewportHeight
            // are updated before computing the visible page range and high-res regions.
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_viewModel == vm && !vm.IsSleeping && PowerEfficiencyService.CurrentMode != AppPowerMode.Suspended)
                {
                    ResumeIfNeeded();
                }
            });
            return;
        }

        if ((PowerEfficiencyService.CurrentMode == AppPowerMode.Efficiency || PowerEfficiencyService.IsEnergySaverActive) &&
            !vm.IsSleeping &&
            _slots.Count > 0 &&
            vm.LayoutMode != PageLayoutMode.Reflow)
        {
            TrimOffscreenSlotsForPowerSaving(vm);
        }
    }

    private void TrimOffscreenSlotsForPowerSaving(DocumentTabViewModel vm)
    {
        var (first, last) = GetVisiblePageRange();
        if (last < first) return;

        vm.Cache.PrefetchMargin = 0;
        var evicted = vm.Cache.TrimToViewport(first, last);
        foreach (var pageIdx in evicted)
        {
            if ((uint)pageIdx < (uint)_slots.Count)
                ClearSlotBitmaps(_slots[pageIdx]);
        }

        // Also clear any off-screen UI slots whose CPU buffer was already released after WriteableBitmap upload.
        for (var i = 0; i < _slots.Count; i++)
        {
            if (i < first || i > last)
                ClearSlotBitmaps(_slots[i]);
        }

        bool isIdle;
        lock (_renderLimiterGate)
        {
            isIdle = _activeRenderCount == 0;
        }
        if (isIdle)
            vm.Session.TrimWorkingSet();
    }

    private void ClearSlotBitmaps(PageSlot slot)
    {
        slot.Image.Source = null;
        slot.CancelPendingRenders();
        slot.RegionSurface.ClearTiles();
        slot.LastRenderedWidth = 0;
        slot.LastRegionRect = default;
        slot.LastRegionFullWidthPx = 0;
        slot.LuminanceGrid = null;
        slot.LastHighlightsVersion = -1;
        slot.Highlights.Children.Clear();
        slot.Interactive.Children.Clear();
        slot.InteractivePopulated = false;
        if (_slots.Count > 16 && slot.PaperBorder.Child is not null)
            slot.PaperBorder.Child = null;
    }

    public void Detach()
    {
        UnsubscribeFromXamlRoot();
        _pendingZoom = null;
        _preferredZoomBeforeShrink = null;
        _pendingInitialZoomPreference = null;
        _hasCompletedInitialFit = false;
        _initialZoomDispatchPending = false;
        _resizeAutoFitDispatchPending = false;
        _initialZoomRetryCount = 0;
        _lastKnownViewportWidth = 0.0;
        _hasLastValidView = false;
        _lastZoomActivityTicks = 0;
        _zoomSettleTimer.Stop();
        _scrollSettleTimer.Stop();
        _regionSettleTimer.Stop();
        _idleTrimTimer.Stop();
        _scrollbarHideTimer.Stop();
        _textSelectThrottleTimer.Stop();
        _textSelectAutoScrollTimer.Stop();
        CancelTouchLongPress();
        ResetTouchTextTapTracking();
        _textSelectionCreatedByCurrentTouch = false;
        CancelAndDisposeReflowCts();
        ResetDrawingState();
        ClearTextSelection();

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.NavigationRequested -= OnNavigationRequested;
            _viewModel.SearchMatchFocused -= OnSearchMatchFocused;
            _viewModel.AnnotationFocused -= OnAnnotationFocused;
            _viewModel.FormFieldFocused -= OnFormFieldFocused;
            _viewModel.VisualOptionsChanged -= OnVisualOptionsChanged;
            _viewModel.LayoutOptionsChanged -= OnLayoutOptionsChanged;
            _viewModel.DocumentReloadedPreservingView -= OnDocumentReloadedPreservingView;
            _viewModel.InteractiveOverlaysChanged -= OnInteractiveOverlaysChanged;
            _viewModel.CacheReplaced -= OnCacheReplaced;
            _viewModel.Cache.PageEvicted -= OnCachePageEvicted;
            _viewModel = null;
        }

        ClearAllSlots();
        ReflowHost.Children.Clear();
    }

    private PendingZoomState? GetFreshPendingZoom()
    {
        var pending = _pendingZoom;
        if (pending is null) return null;

        if (!_isTwoFingerGesture && (Environment.TickCount64 - pending.TimestampTicks) > 1000)
        {
            _pendingZoom = null;
            return null;
        }

        return pending;
    }

    private static bool IsZoomOutOfBounds(float zoom) =>
        float.IsNaN(zoom) || float.IsInfinity(zoom) ||
        zoom < MinZoom - ZoomBoundsTolerance || zoom > MaxZoom + ZoomBoundsTolerance;

    private static float ClampZoom(float zoom) =>
        (float.IsNaN(zoom) || float.IsInfinity(zoom)) ? 1.0f : Math.Clamp(zoom, MinZoom, MaxZoom);

    private void ResetTouchTextTapTracking()
    {
        _pendingTouchTextTapPointerId = null;
        _pendingTouchTextTapPageIndex = -1;
        _lastTouchTextTapPageIndex = -1;
        _lastTouchTextTapReleaseTime = default;
    }

    private float GetEffectiveZoomFactor() =>
        ClampZoom(GetFreshPendingZoom()?.TargetZoom ?? ViewportScroll.ZoomFactor);

    private (double Width, double Height) GetUnscaledContentSize()
    {
        var baseW = PagesHost.ActualWidth > 1.0 ? PagesHost.ActualWidth : _pagesUnscaledWidth;
        var baseH = PagesHost.ActualHeight > 1.0 ? PagesHost.ActualHeight : _pagesUnscaledHeight;
        var w = baseW;
        var h = baseH;
        var zoom = ViewportScroll.ZoomFactor;

        // Along any axis that is currently scrollable, ScrollViewer's live Extent / ZoomFactor
        // is the exact unscaled extent ScrollViewer uses to clamp HorizontalOffset / VerticalOffset.
        // Only trust Extent / ZoomFactor while ZoomFactor is within [0.25, 5.0] and consistent with
        // PagesHost's unscaled dimensions (guards against DirectManipulation rubber-band over-zoom
        // and transient Extent/ZoomFactor desync during zoom transitions).
        if (!IsZoomOutOfBounds(zoom))
        {
            if (ViewportScroll.ScrollableWidth > 1.0 && ViewportScroll.ExtentWidth > 1.0)
            {
                var extentW = ViewportScroll.ExtentWidth / zoom;
                if (baseW <= 1.0 || (extentW >= baseW * 0.97 && extentW <= baseW * 1.03))
                    w = extentW;
            }
            if (ViewportScroll.ScrollableHeight > 1.0 && ViewportScroll.ExtentHeight > 1.0)
            {
                var extentH = ViewportScroll.ExtentHeight / zoom;
                if (baseH <= 1.0 || (extentH >= baseH * 0.97 && extentH <= baseH * 1.03))
                    h = extentH;
            }
        }

        return (Math.Max(1.0, w), Math.Max(1.0, h));
    }

    private double GetAxisLayoutScale(bool isVertical)
    {
        var (actualW, actualH) = GetUnscaledContentSize();
        var expected = isVertical ? _pagesUnscaledHeight : _pagesUnscaledWidth;
        var actual = isVertical ? actualH : actualW;
        if (expected <= 1.0 || actual <= 1.0)
            return 1.0;

        var ratio = actual / expected;
        return (double.IsNaN(ratio) || double.IsInfinity(ratio) || ratio <= 0.5 || ratio >= 2.0)
            ? 1.0
            : ratio;
    }

    private bool ApplyAnchoredZoom(
        float targetZoom,
        double contentX,
        double contentY,
        double anchorX,
        double anchorY,
        bool isVertical)
    {
        var clamped = ClampZoom(targetZoom);
        var vw = ViewportScroll.ViewportWidth;
        var vh = ViewportScroll.ViewportHeight;
        var (unscaledW, unscaledH) = GetUnscaledContentSize();

        var (nextH, nextV) = PageLuminanceGrid.ContentPointToScrollOffsets(
            contentX,
            contentY,
            clamped,
            vw,
            vh,
            unscaledW,
            unscaledH,
            anchorX,
            anchorY,
            isHorizontallyCentered: isVertical,
            isVerticallyCentered: !isVertical);

        _pendingZoom = new PendingZoomState
        {
            TargetZoom = clamped,
            ContentX = contentX,
            ContentY = contentY,
            AnchorX = anchorX,
            AnchorY = anchorY,
            TargetH = nextH,
            TargetV = nextV,
            IsHorizontallyCentered = isVertical,
            IsVerticallyCentered = !isVertical,
            CorrectionAttempts = 0,
            TimestampTicks = Environment.TickCount64
        };

        _lastZoomActivityTicks = Environment.TickCount64;
        UpdateContentHostAlignment();
        var applied = ViewportScroll.ChangeView(nextH, nextV, clamped, disableAnimation: true);
        if (!applied)
            _pendingZoom = null;
        return applied;
    }

    public void SetInitialZoomPreference(DefaultZoomPreference preference)
    {
        _pendingInitialZoomPreference = preference;
        _hasCompletedInitialFit = false;
        _initialZoomRetryCount = 0;
        _lastKnownViewportWidth = 0.0;
        SchedulePendingInitialZoom();
    }

    public void TryApplyPendingInitialZoom() => SchedulePendingInitialZoom();

    private void SchedulePendingInitialZoom()
    {
        if (!_pendingInitialZoomPreference.HasValue || _initialZoomDispatchPending)
            return;

        _initialZoomDispatchPending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _initialZoomDispatchPending = false;
            ApplyPendingInitialZoomCore();
        });
    }

    private void ApplyPendingInitialZoomCore()
    {
        if (_pendingInitialZoomPreference is not { } pref || _viewModel is null || _viewModel.IsSleeping)
            return;

        if (_viewModel.LayoutMode == PageLayoutMode.Reflow)
        {
            _pendingInitialZoomPreference = null;
            _hasCompletedInitialFit = true;
            SetZoom(pref == DefaultZoomPreference.Zoom125 ? 1.25f : 1.0f);
            return;
        }

        if (_slots.Count == 0 || !IsLoaded)
            return;

        var vw = ViewportScroll.ViewportWidth;
        var vh = ViewportScroll.ViewportHeight;
        var extentW = ViewportScroll.ExtentWidth;
        if (vw <= 40.0 || extentW <= 40.0 || (pref == DefaultZoomPreference.FitPage && vh <= 40.0))
        {
            // ScrollViewer has not finished its first measure/arrange pass yet; retry shortly.
            if (_initialZoomRetryCount < 12)
            {
                _initialZoomRetryCount++;
                _ = RetryInitialZoomAfterDelayAsync(40);
            }
            return;
        }

        var currentIdx = Math.Clamp(_viewModel.CurrentPageNumber - 1, 0, _slots.Count - 1);
        var slot = _slots[currentIdx];
        var isVertical = _viewModel.IsVerticalScrolling;
        var isSpread = _viewModel.LayoutMode is PageLayoutMode.Double or PageLayoutMode.Cover;
        var totalW = isSpread ? (slot.LogicalWidth * 2 + SpreadGap) : slot.LogicalWidth;

        var (targetZoom, preferredBaseline) = DisplayScaleMath.ComputeInitialPdfZoom(
            vw,
            vh,
            totalW,
            slot.LogicalHeight,
            pref,
            MinZoom,
            MaxZoom);

        var currentZoom = ClampZoom(ViewportScroll.ZoomFactor);
        if (Math.Abs(targetZoom - currentZoom) < 0.005f)
        {
            _preferredZoomBeforeShrink = preferredBaseline;
            _pendingInitialZoomPreference = null;
            _hasCompletedInitialFit = true;
            _lastKnownViewportWidth = vw;
            _viewModel.ZoomFactor = currentZoom;
            UpdateOverlayScrollbars();
            return;
        }

        var (unscaledW, unscaledH) = GetUnscaledContentSize();
        var layoutScale = GetAxisLayoutScale(isVertical);
        var contentX = isVertical
            ? unscaledW * 0.5
            : (slot.LeftX + totalW * 0.5) * layoutScale;
        double contentY;
        double anchorY;
        if (pref == DefaultZoomPreference.FitPage)
        {
            contentY = isVertical
                ? (slot.TopY + slot.LogicalHeight * 0.5) * layoutScale
                : unscaledH * 0.5;
            anchorY = vh * 0.5;
        }
        else
        {
            contentY = isVertical ? 0.0 : unscaledH * 0.5;
            anchorY = isVertical ? 0.0 : vh * 0.5;
        }

        bool applied;
        _applyingAutoShrink = true;
        try
        {
            _preferredZoomBeforeShrink = preferredBaseline;
            ViewportScroll.UpdateLayout();
            applied = ApplyAnchoredZoom(targetZoom, contentX, contentY, vw * 0.5, anchorY, isVertical);
        }
        finally
        {
            _applyingAutoShrink = false;
        }

        if (applied)
        {
            _lastKnownViewportWidth = vw;
            _viewModel.ZoomFactor = targetZoom;
            UpdateOverlayScrollbars();
            _ = RefreshVisiblePagesAsync(forceRerender: true);

            // WinUI 3's ScrollViewer can silently drop an early ChangeView while DirectManipulation
            // is still initializing on the first frame. Verify on a short follow-up tick and retry if needed.
            if (Math.Abs(ClampZoom(ViewportScroll.ZoomFactor) - targetZoom) < 0.005f)
            {
                _pendingInitialZoomPreference = null;
                _hasCompletedInitialFit = true;
            }
            else if (_initialZoomRetryCount < 12)
            {
                _initialZoomRetryCount++;
                _ = RetryInitialZoomAfterDelayAsync(50);
            }
            else
            {
                _pendingInitialZoomPreference = null;
                _hasCompletedInitialFit = true;
            }
        }
        else if (_initialZoomRetryCount < 12)
        {
            _initialZoomRetryCount++;
            _ = RetryInitialZoomAfterDelayAsync(50);
        }
    }

    private async Task RetryInitialZoomAfterDelayAsync(int delayMs)
    {
        try
        {
            await Task.Delay(delayMs);
        }
        catch
        {
            return;
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ApplyPendingInitialZoomCore);
    }

    public void SetZoom(float targetZoom, bool preserveAutoFitBaseline = false, Point? anchorPoint = null)
    {
        if (!preserveAutoFitBaseline)
        {
            _preferredZoomBeforeShrink = null;
            _pendingInitialZoomPreference = null;
        }

        var clamped = ClampZoom(targetZoom);
        if (_viewModel?.LayoutMode == PageLayoutMode.Reflow)
        {
            _viewModel.ZoomFactor = clamped;
            ApplyReflowFontScale();
            return;
        }

        var pending = GetFreshPendingZoom();
        var prevZoom = ClampZoom(pending?.TargetZoom ?? ViewportScroll.ZoomFactor);
        if (Math.Abs(clamped - prevZoom) < ZoomNoOpEpsilon ||
            (clamped <= MinZoom + ZoomNoOpEpsilon && prevZoom <= MinZoom + ZoomBoundaryEpsilon) ||
            (clamped >= MaxZoom - ZoomNoOpEpsilon && prevZoom >= MaxZoom - ZoomBoundaryEpsilon))
            return;

        var isVertical = _viewModel?.IsVerticalScrolling ?? true;
        var vw = ViewportScroll.ViewportWidth;
        var vh = ViewportScroll.ViewportHeight;
        var (unscaledW, unscaledH) = GetUnscaledContentSize();
        var anchorX = anchorPoint is Point ap ? Math.Clamp(ap.X, 0.0, Math.Max(0.0, vw)) : vw * 0.5;
        var anchorY = anchorPoint is Point ap2 ? Math.Clamp(ap2.Y, 0.0, Math.Max(0.0, vh)) : vh * 0.5;

        double contentX, contentY;
        if (pending is not null &&
            pending.IsHorizontallyCentered == isVertical &&
            pending.IsVerticallyCentered == !isVertical &&
            Math.Abs(anchorX - pending.AnchorX) < 0.5 &&
            Math.Abs(anchorY - pending.AnchorY) < 0.5)
        {
            contentX = pending.ContentX;
            contentY = pending.ContentY;
        }
        else
        {
            var baseH = pending?.TargetH ?? ViewportScroll.HorizontalOffset;
            var baseV = pending?.TargetV ?? ViewportScroll.VerticalOffset;
            (contentX, contentY) = PageLuminanceGrid.ViewportToContentPoint(
                baseH,
                baseV,
                prevZoom,
                vw,
                vh,
                unscaledW,
                unscaledH,
                anchorX,
                anchorY,
                isHorizontallyCentered: isVertical,
                isVerticallyCentered: !isVertical);
        }

        ApplyAnchoredZoom(clamped, contentX, contentY, anchorX, anchorY, isVertical);
    }

    public void StepZoom(float delta, Point? anchorPoint = null)
    {
        var current = _viewModel?.LayoutMode == PageLayoutMode.Reflow
            ? _viewModel.ZoomFactor
            : GetEffectiveZoomFactor();
        SetZoom(current + delta, anchorPoint: anchorPoint);
    }

    public void FitWidth()
    {
        if (_viewModel is null) return;
        if (_viewModel.LayoutMode == PageLayoutMode.Reflow) { SetZoom(1.0f); return; }
        if (_slots.Count == 0 || ViewportScroll.ViewportWidth <= 40) return;

        _preferredZoomBeforeShrink = null;
        _pendingInitialZoomPreference = null;

        var currentIdx = Math.Clamp(_viewModel.CurrentPageNumber - 1, 0, _slots.Count - 1);
        var slot = _slots[currentIdx];
        var isVertical = _viewModel.IsVerticalScrolling;
        var isSpread = _viewModel.LayoutMode is PageLayoutMode.Double or PageLayoutMode.Cover;
        var totalW = isSpread
            ? (slot.LogicalWidth * 2 + SpreadGap)
            : slot.LogicalWidth;

        var vw = ViewportScroll.ViewportWidth;
        var vh = ViewportScroll.ViewportHeight;
        var (unscaledW, unscaledH) = GetUnscaledContentSize();
        var targetZoom = Math.Clamp((float)((vw - 56.0) / Math.Max(100.0, totalW)), 0.25f, 5.0f);

        var pending = GetFreshPendingZoom();
        var baseH = pending?.TargetH ?? ViewportScroll.HorizontalOffset;
        var baseV = pending?.TargetV ?? ViewportScroll.VerticalOffset;
        var baseZoom = ClampZoom(pending?.TargetZoom ?? ViewportScroll.ZoomFactor);

        var (_, currentContentY) = PageLuminanceGrid.ViewportToContentPoint(
            baseH,
            baseV,
            baseZoom,
            vw,
            vh,
            unscaledW,
            unscaledH,
            vw * 0.5,
            vh * 0.5,
            isHorizontallyCentered: isVertical,
            isVerticallyCentered: !isVertical);

        var layoutScaleX = GetAxisLayoutScale(isVertical: false);
        var contentX = isVertical
            ? unscaledW * 0.5
            : (slot.LeftX + totalW * 0.5) * layoutScaleX;

        ApplyAnchoredZoom(targetZoom, contentX, currentContentY, vw * 0.5, vh * 0.5, isVertical);
    }

    public void FitPage()
    {
        if (_viewModel is null) return;
        if (_viewModel.LayoutMode == PageLayoutMode.Reflow) { SetZoom(1.0f); return; }
        if (_slots.Count == 0 || ViewportScroll.ViewportWidth <= 40 || ViewportScroll.ViewportHeight <= 40) return;

        _preferredZoomBeforeShrink = null;
        _pendingInitialZoomPreference = null;

        var currentIdx = Math.Clamp(_viewModel.CurrentPageNumber - 1, 0, _slots.Count - 1);
        var slot = _slots[currentIdx];
        var isVertical = _viewModel.IsVerticalScrolling;
        var isSpread = _viewModel.LayoutMode is PageLayoutMode.Double or PageLayoutMode.Cover;
        var totalW = isSpread ? (slot.LogicalWidth * 2 + SpreadGap) : slot.LogicalWidth;

        var vw = ViewportScroll.ViewportWidth;
        var vh = ViewportScroll.ViewportHeight;
        var (unscaledW, unscaledH) = GetUnscaledContentSize();
        var zx = (vw - 56.0) / Math.Max(100.0, totalW);
        var zy = (vh - 40.0) / Math.Max(100.0, slot.LogicalHeight);
        var targetZoom = Math.Clamp((float)Math.Min(zx, zy), 0.25f, 5.0f);

        var layoutScale = GetAxisLayoutScale(isVertical);
        var contentX = isVertical
            ? unscaledW * 0.5
            : (slot.LeftX + totalW * 0.5) * layoutScale;
        var contentY = isVertical
            ? (slot.TopY + slot.LogicalHeight * 0.5) * layoutScale
            : unscaledH * 0.5;

        ApplyAnchoredZoom(targetZoom, contentX, contentY, vw * 0.5, vh * 0.5, isVertical);
    }

    public void ScrollViewportByPage(int direction)
    {
        if (direction == 0 || _viewModel is null) return;
        if (_viewModel.LayoutMode == PageLayoutMode.Reflow)
        {
            var delta = direction > 0 ? 1 : -1;
            if (delta > 0) _viewModel.NextPage();
            else _viewModel.PreviousPage();
            return;
        }

        var isVertical = _viewModel.IsVerticalScrolling;
        var disableAnim = !SystemEffectsService.EffectiveAnimationsEnabled;
        if (isVertical)
        {
            var step = Math.Max(120.0, ViewportScroll.ViewportHeight * 0.90);
            var target = Math.Clamp(
                ViewportScroll.VerticalOffset + (direction > 0 ? step : -step),
                0.0,
                Math.Max(0.0, ViewportScroll.ScrollableHeight));
            ViewportScroll.ChangeView(null, target, null, disableAnimation: disableAnim);
        }
        else
        {
            var step = Math.Max(120.0, ViewportScroll.ViewportWidth * 0.90);
            var target = Math.Clamp(
                ViewportScroll.HorizontalOffset + (direction > 0 ? step : -step),
                0.0,
                Math.Max(0.0, ViewportScroll.ScrollableWidth));
            ViewportScroll.ChangeView(target, null, null, disableAnimation: disableAnim);
        }
    }

    public void ScrollToPage(int pageIndex)
    {
        _pendingZoom = null;
        _lastZoomActivityTicks = 0;
        var animateScroll = SystemEffectsService.EffectiveAnimationsEnabled;
        if (_viewModel?.LayoutMode == PageLayoutMode.Reflow)
        {
            if (pageIndex >= 0 && pageIndex < ReflowHost.Children.Count && ReflowHost.Children[pageIndex] is FrameworkElement fe)
                fe.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = animateScroll });
            return;
        }

        if ((uint)pageIndex >= (uint)_slots.Count) return;
        var slot = _slots[pageIndex];
        var zoom = ClampZoom(ViewportScroll.ZoomFactor);
        var isVertical = _viewModel?.IsVerticalScrolling != false;
        var layoutScale = GetAxisLayoutScale(isVertical);
        var (unscaledW, unscaledH) = GetUnscaledContentSize();

        if (!isVertical)
        {
            var vw = ViewportScroll.ViewportWidth;
            var leftScaled = slot.LeftX * layoutScale * zoom;
            var targetH = slot.LogicalWidth * zoom < vw * 0.65 && vw > 1.0
                ? PageLuminanceGrid.ClampScrollOffset((slot.LeftX + slot.LogicalWidth * 0.5) * layoutScale * zoom - vw * 0.5, unscaledW * zoom - vw)
                : PageLuminanceGrid.ClampScrollOffset(leftScaled - 16.0 * zoom, unscaledW * zoom - vw);
            ViewportScroll.ChangeView(targetH, null, null, disableAnimation: !animateScroll);
        }
        else
        {
            var vh = ViewportScroll.ViewportHeight;
            var topScaled = slot.TopY * layoutScale * zoom;
            var targetV = slot.LogicalHeight * zoom < vh * 0.65 && vh > 1.0
                ? PageLuminanceGrid.ClampScrollOffset((slot.TopY + slot.LogicalHeight * 0.5) * layoutScale * zoom - vh * 0.5, unscaledH * zoom - vh)
                : PageLuminanceGrid.ClampScrollOffset(topScaled - 8.0 * zoom, unscaledH * zoom - vh);
            ViewportScroll.ChangeView(null, targetV, null, disableAnimation: !animateScroll);
        }
    }

    private void OnNavigationRequested(int pageIndex) => ScrollToPage(pageIndex);

    private void OnSearchMatchFocused(SearchMatch match)
    {
        _pendingZoom = null;
        if (_viewModel?.LayoutMode == PageLayoutMode.Reflow)
        {
            ScrollToPage(match.PageIndex);
            return;
        }

        if ((uint)match.PageIndex >= (uint)_slots.Count) return;
        var slot = _slots[match.PageIndex];
        double matchOffsetY = 0;
        if (match.Rects.Count > 0)
        {
            var r = TransformRect(match.Rects[0], _viewModel?.RotationSteps ?? 0);
            matchOffsetY = r.Y * slot.LogicalHeight;
        }

        var zoom = ClampZoom(ViewportScroll.ZoomFactor);
        var isVertical = _viewModel?.IsVerticalScrolling != false;
        var layoutScale = GetAxisLayoutScale(isVertical);
        var disableAnim = !SystemEffectsService.EffectiveAnimationsEnabled;
        if (!isVertical)
            ViewportScroll.ChangeView(Math.Max(0, (slot.LeftX * layoutScale - 16.0) * zoom), null, null, disableAnimation: disableAnim);
        else
            ViewportScroll.ChangeView(null, Math.Max(0, (slot.TopY + matchOffsetY) * layoutScale * zoom - ViewportScroll.ViewportHeight * 0.35), null, disableAnimation: disableAnim);

        RedrawAllVisibleHighlights();
    }

    private void OnFormFieldFocused(PdfInteractiveFormField field)
    {
        _pendingZoom = null;
        if (_viewModel?.LayoutMode == PageLayoutMode.Reflow)
        {
            ScrollToPage(field.PageIndex);
            return;
        }

        if ((uint)field.PageIndex >= (uint)_slots.Count) return;
        var slot = _slots[field.PageIndex];
        var r = TransformRect(field.Rect, _viewModel?.RotationSteps ?? 0);
        var fieldOffsetY = r.Y * slot.LogicalHeight;
        var zoom = ClampZoom(ViewportScroll.ZoomFactor);
        var isVertical = _viewModel?.IsVerticalScrolling != false;
        var layoutScale = GetAxisLayoutScale(isVertical);
        var disableAnim = !SystemEffectsService.EffectiveAnimationsEnabled;

        if (!isVertical)
            ViewportScroll.ChangeView(Math.Max(0, (slot.LeftX * layoutScale - 16.0) * zoom), null, null, disableAnimation: disableAnim);
        else
            ViewportScroll.ChangeView(null, Math.Max(0, (slot.TopY + fieldOffsetY) * layoutScale * zoom - ViewportScroll.ViewportHeight * 0.35), null, disableAnimation: disableAnim);

        if (_viewModel is not null)
            PopulateInteractiveLayer(slot, _viewModel);

        // Give focus to the matching interactive control on the target page
        DispatcherQueue.TryEnqueue(() =>
        {
            foreach (var child in slot.Interactive.Children)
            {
                if (child is FrameworkElement fe && ReferenceEquals(fe.Tag, field))
                {
                    if (fe is Control ctrl)
                    {
                        ctrl.Focus(FocusState.Programmatic);
                        if (ctrl is TextBox tb)
                            tb.SelectAll();
                        break;
                    }
                    if (fe is Panel panel)
                    {
                        var innerCtrl = panel.Children.OfType<Control>().FirstOrDefault();
                        if (innerCtrl is not null)
                        {
                            innerCtrl.Focus(FocusState.Programmatic);
                            if (innerCtrl is TextBox innerTb)
                                innerTb.SelectAll();
                            break;
                        }
                    }
                }
            }
        });
    }

    private void OnAnnotationFocused(PdfAnnotationSummary annotation)
    {
        ScrollToPage(annotation.PageIndex);
        RedrawAllVisibleHighlights();
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentTabViewModel.ActiveAnnotationTool)
            or nameof(DocumentTabViewModel.IsCommentToolActive)
            or nameof(DocumentTabViewModel.ActiveMode)
            or nameof(DocumentTabViewModel.HideAnnotations))
        {
            if (_viewModel is { } vm &&
                (vm.ActiveMode == AppWorkspaceMode.Organize ||
                 vm.ActiveAnnotationTool != AnnotationToolKind.None ||
                 vm.IsCommentToolActive))
            {
                ClearTextSelection();
            }
            UpdateAllSlotTouchManipulationModes();
        }
    }

    private ManipulationModes GetBaseSlotManipulationMode()
    {
        var vm = _viewModel;
        if (vm is null) return ManipulationModes.System;

        var hasActiveTool = vm.ActiveAnnotationTool != AnnotationToolKind.None || vm.IsCommentToolActive;
        // Disable DirectManipulation on page surfaces while an annotation/edit tool is active so
        // single-finger touch draws, highlights, erases, and places items cleanly while our RootGrid
        // multi-touch coordinator handles 2-finger scroll & pinch-to-zoom seamlessly in every mode.
        return hasActiveTool ? ManipulationModes.None : ManipulationModes.System;
    }

    private ManipulationModes GetDesiredSlotManipulationMode() =>
        _manualTwoFingerManipulationOverride
            ? ManipulationModes.None
            : GetBaseSlotManipulationMode();

    private void UpdateAllSlotTouchManipulationModes()
    {
        var mode = GetDesiredSlotManipulationMode();
        var hostMode = _manualTwoFingerManipulationOverride
            ? ManipulationModes.None
            : ManipulationModes.System;

        if (ViewportContentHost is not null)
            ViewportContentHost.ManipulationMode = hostMode;
        if (PagesHost is not null)
            PagesHost.ManipulationMode = hostMode;

        foreach (var slot in _slots)
        {
            slot.Grid.ManipulationMode = mode;
            slot.Interactive.ManipulationMode = mode;
        }
    }

    private static bool IsSelectionAdornerHitElement(UIElement ui) =>
        ui is FrameworkElement fe && ReferenceEquals(fe.Tag, SelectionAdornerHitTag);

    private static bool IsInteractiveFormRootElement(UIElement ui) =>
        ui is FrameworkElement fe && fe.Tag is PdfInteractiveFormField;

    private void LockTouchDragScroll()
    {
        if (_touchDragScrollLocked || ViewportScroll is null) return;
        _touchDragScrollLocked = true;
        ViewportScroll.HorizontalScrollMode = ScrollMode.Disabled;
        ViewportScroll.VerticalScrollMode = ScrollMode.Disabled;
    }

    private void UnlockTouchDragScroll()
    {
        if (!_touchDragScrollLocked || ViewportScroll is null) return;
        _touchDragScrollLocked = false;
        ViewportScroll.HorizontalScrollMode = ScrollMode.Enabled;
        ViewportScroll.VerticalScrollMode = ScrollMode.Enabled;
    }

    private void EndManualTwoFingerManipulationOverride()
    {
        if (!_manualTwoFingerManipulationOverride) return;
        _manualTwoFingerManipulationOverride = false;
        _suppressTouchCaptureLossRemoval = true;
        try
        {
            RootGrid.ReleasePointerCaptures();
        }
        finally
        {
            _suppressTouchCaptureLossRemoval = false;
        }
        UpdateAllSlotTouchManipulationModes();
    }

    private void OnInteractiveOverlaysChanged()
    {
        UpdateAllSlotTouchManipulationModes();
        if (_viewModel is null || _slots.Count == 0 || _viewModel.LayoutMode == PageLayoutMode.Reflow) return;
        var (first, last) = GetVisiblePageRange();
        for (var i = Math.Max(0, first - 1); i <= Math.Min(_slots.Count - 1, last + 1); i++)
        {
            PopulateInteractiveLayer(_slots[i], _viewModel);
        }
    }

    private void OnLayoutOptionsChanged()
    {
        var currentPage = Math.Max(0, (_viewModel?.CurrentPageNumber ?? 1) - 1);
        RebuildLayout();
        ScrollToPage(currentPage);

        if (_viewModel is not null &&
            _viewModel.LayoutMode != PageLayoutMode.Reflow &&
            _slots.Count > 0 &&
            ViewportScroll.ViewportWidth > 60 &&
            !_applyingAutoShrink &&
            !_isTwoFingerGesture)
        {
            var slot = _slots[Math.Clamp(currentPage, 0, _slots.Count - 1)];
            var isSpread = _viewModel.LayoutMode is PageLayoutMode.Double or PageLayoutMode.Cover;
            var totalW = isSpread ? (slot.LogicalWidth * 2 + SpreadGap) : slot.LogicalWidth;
            var availableW = Math.Max(80.0, ViewportScroll.ViewportWidth - 48.0);
            var currentZoom = GetEffectiveZoomFactor();
            if (totalW * currentZoom > availableW + 4.0)
            {
                var fitZoom = (float)Math.Clamp(availableW / Math.Max(100.0, totalW), MinZoom, MaxZoom);
                _preferredZoomBeforeShrink ??= currentZoom;
                _applyingAutoShrink = true;
                try
                {
                    SetZoom(fitZoom, preserveAutoFitBaseline: true);
                }
                finally
                {
                    _applyingAutoShrink = false;
                }
            }
        }
    }

    private void OnDocumentReloadedPreservingView()
    {
        if (_viewModel is null) return;

        if (_viewModel.LayoutMode == PageLayoutMode.Reflow)
        {
            var savedReflowOffset = ReflowScroll.VerticalOffset;
            _viewModel.Cache.InvalidateAll();
            _ = LoadReflowViewAsync().ContinueWith(_ =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    ReflowScroll.UpdateLayout();
                    ReflowScroll.ChangeView(null, savedReflowOffset, null, disableAnimation: true);
                });
            }, TaskScheduler.Default);
            return;
        }

        // Fast path: when page count hasn't changed, refresh rendered bitmaps & overlays in place
        // without clearing PagesHost, keeping the exact scroll position and zoom with zero jump.
        if (_slots.Count == _viewModel.Session.Pages.Count && _slots.Count > 0)
        {
            _viewModel.Cache.InvalidateAll();
            foreach (var slot in _slots)
            {
                slot.LastRenderedWidth = 0;
                ClearSlotRegion(slot);
            }

            RedrawAllVisibleHighlights();
            OnInteractiveOverlaysChanged();
            _ = RefreshVisiblePagesAsync(forceRerender: true);
            return;
        }

        // Fallback when page count changed: rebuild slots and restore the exact scroll offset/zoom.
        ClearTextSelection();
        var (savedH, savedV, savedZoom, _) = CaptureScrollState();
        _pendingZoom = null;
        RebuildLayout();
        DispatcherQueue.TryEnqueue(() =>
        {
            ViewportScroll.UpdateLayout();
            ViewportScroll.ChangeView(savedH, savedV, ClampZoom(savedZoom), disableAnimation: true);
        });
    }

    private void OnVisualOptionsChanged()
    {
        ApplyThemeBackground();
        if (_viewModel is null) return;

        if (_viewModel.LayoutMode == PageLayoutMode.Reflow)
        {
            ApplyReflowTheme();
            return;
        }

        foreach (var slot in _slots)
        {
            slot.PaperBorder.Background = GetPaperBrush(_viewModel.ReadingTheme, _viewModel.CustomColorPalette);
            slot.LastRenderedWidth = 0;
            ClearSlotRegion(slot);
        }

        RedrawAllVisibleHighlights();
        _ = RefreshVisiblePagesAsync(forceRerender: true);
    }

    private void RebuildLayout()
    {
        ApplyThemeBackground();
        if (_viewModel is null) return;

        if (_viewModel.LayoutMode == PageLayoutMode.Reflow)
        {
            ViewportScroll.Visibility = Visibility.Collapsed;
            ReflowScroll.Visibility = Visibility.Visible;
            ClearTextSelection();
            ClearAllSlots();
            _viewModel.Cache.InvalidateAll();
            _ = LoadReflowViewAsync();
            return;
        }

        CancelAndDisposeReflowCts();
        ReflowScroll.Visibility = Visibility.Collapsed;
        ViewportScroll.Visibility = Visibility.Visible;

        RebuildPageSlots();
        RedrawTextSelection();
        _ = RefreshVisiblePagesAsync(forceRerender: true);
    }

    private void CancelAndDisposeReflowCts()
    {
        var current = Interlocked.Exchange(ref _reflowCts, null);
        if (current is null) return;
        try { current.Cancel(); } catch (ObjectDisposedException) { }
        current.Dispose();
    }

    private async Task LoadReflowViewAsync()
    {
        var vm = _viewModel;
        if (vm is null) return;

        CancelAndDisposeReflowCts();
        _reflowCts = new CancellationTokenSource();
        var ct = _reflowCts.Token;

        ReflowHost.Children.Clear();
        var paper = GetPaperBrush(vm.ReadingTheme, vm.CustomColorPalette);
        var fg = GetForegroundBrush(vm.ReadingTheme, vm.CustomColorPalette);
        var borderBrush = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128));
        var fontSize = Math.Clamp(15.0 * vm.ZoomFactor, 11.0, 32.0);

        for (var i = 0; i < vm.PageCount; i++)
        {
            if (ct.IsCancellationRequested || _viewModel != vm) return;
            var text = await vm.Session.ExtractPageTextAsync(i, ct);
            if (ct.IsCancellationRequested || _viewModel != vm) return;

            var card = new Border
            {
                Background = paper,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(28, 22, 28, 24)
            };

            var stack = new StackPanel { Spacing = 10 };
            stack.Children.Add(new TextBlock
            {
                Text = $"Page {i + 1}",
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Opacity = 0.6,
                Foreground = fg
            });

            stack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(text) ? "(No selectable text on this page)" : text.Trim(),
                FontSize = fontSize,
                LineHeight = fontSize * 1.55,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = fg,
                Tag = "ReflowBody"
            });

            card.Child = stack;
            ReflowHost.Children.Add(card);
        }
    }

    private void ApplyReflowTheme()
    {
        if (_viewModel is null) return;
        var paper = GetPaperBrush(_viewModel.ReadingTheme, _viewModel.CustomColorPalette);
        var fg = GetForegroundBrush(_viewModel.ReadingTheme, _viewModel.CustomColorPalette);

        foreach (var child in ReflowHost.Children.OfType<Border>())
        {
            child.Background = paper;
            if (child.Child is StackPanel sp)
            {
                foreach (var tb in sp.Children.OfType<TextBlock>())
                    tb.Foreground = fg;
            }
        }
    }

    private void ApplyReflowFontScale()
    {
        if (_viewModel is null) return;
        var fontSize = Math.Clamp(15.0 * _viewModel.ZoomFactor, 11.0, 32.0);
        foreach (var child in ReflowHost.Children.OfType<Border>())
        {
            if (child.Child is StackPanel sp)
            {
                foreach (var tb in sp.Children.OfType<TextBlock>())
                {
                    if (tb.Tag as string == "ReflowBody")
                    {
                        tb.FontSize = fontSize;
                        tb.LineHeight = fontSize * 1.55;
                    }
                }
            }
        }
    }

    private void ApplyThemeBackground()
    {
        // Keep the viewport backdrop transparent so the window's Mica/MicaAlt/Acrylic
        // material stays unchanged across Light, Dark, Sepia, and Custom reading modes.
        RootGrid.ClearValue(Panel.BackgroundProperty);
    }

    private static SolidColorBrush GetPaperBrush(ReadingTheme theme, ReadingColorPalette custom) => theme switch
    {
        ReadingTheme.Dark => new SolidColorBrush(Color.FromArgb(255, 30, 30, 30)),
        ReadingTheme.Sepia => new SolidColorBrush(Color.FromArgb(255, 246, 237, 217)),
        ReadingTheme.Custom => new SolidColorBrush(FromArgb(custom.BackgroundArgb)),
        _ => new SolidColorBrush(Colors.White)
    };

    private static SolidColorBrush GetForegroundBrush(ReadingTheme theme, ReadingColorPalette custom) => theme switch
    {
        ReadingTheme.Dark => new SolidColorBrush(Color.FromArgb(255, 230, 230, 230)),
        ReadingTheme.Sepia => new SolidColorBrush(Color.FromArgb(255, 58, 46, 32)),
        ReadingTheme.Custom => new SolidColorBrush(FromArgb(custom.ForegroundArgb)),
        _ => new SolidColorBrush(Color.FromArgb(255, 28, 28, 30))
    };

    private static Color FromArgb(uint argb, double opacity = 1.0)
    {
        var baseA = (argb >> 24) & 0xFF;
        if (baseA == 0) baseA = 255;
        return Color.FromArgb(
            (byte)Math.Clamp(baseA * opacity, 0, 255),
            (byte)((argb >> 16) & 0xFF),
            (byte)((argb >> 8) & 0xFF),
            (byte)(argb & 0xFF));
    }

    private static Color DarkenColor(Color c, double factor) => Color.FromArgb(
        255,
        (byte)Math.Clamp(c.R * factor, 0, 255),
        (byte)Math.Clamp(c.G * factor, 0, 255),
        (byte)Math.Clamp(c.B * factor, 0, 255));

    private void RebuildPageSlots()
    {
        ClearAllSlots();
        if (_viewModel is null) return;

        var rotOdd = (_viewModel.RotationSteps & 1) == 1;
        var isVertical = _viewModel.IsVerticalScrolling;
        var layout = _viewModel.LayoutMode;
        var baseWidth = layout is PageLayoutMode.Double or PageLayoutMode.Cover
            ? SpreadBasePageWidth
            : SingleBasePageWidth;

        PagesHost.Orientation = isVertical ? Orientation.Vertical : Orientation.Horizontal;
        UpdateContentHostAlignment();

        var paperBrush = GetPaperBrush(_viewModel.ReadingTheme, _viewModel.CustomColorPalette);
        var borderBrush = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128));

        var groups = new List<List<int>>();
        var total = _viewModel.Session.Pages.Count;
        var i = 0;
        if (layout == PageLayoutMode.Cover && total > 0)
        {
            groups.Add([0]);
            i = 1;
        }

        while (i < total)
        {
            if (layout is PageLayoutMode.Double or PageLayoutMode.Cover && i + 1 < total)
            {
                groups.Add([i, i + 1]);
                i += 2;
            }
            else
            {
                groups.Add([i]);
                i += 1;
            }
        }

        double cursorX = HostPaddingX;
        double cursorY = HostPaddingY;
        double maxRowW = 0.0;
        double maxColH = 0.0;

        foreach (var group in groups)
        {
            if (group.Count == 1)
            {
                var slot = CreateSlot(group[0], baseWidth, rotOdd, paperBrush, borderBrush, cursorX, cursorY);
                PagesHost.Children.Add(slot.PaperBorder);
                _slots.Add(slot);

                if (isVertical)
                {
                    maxRowW = Math.Max(maxRowW, slot.LogicalWidth);
                    cursorY += slot.LogicalHeight + PageSpacing;
                }
                else
                {
                    maxColH = Math.Max(maxColH, slot.LogicalHeight);
                    cursorX += slot.LogicalWidth + PageSpacing;
                }
            }
            else
            {
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Spacing = SpreadGap
                };

                var leftSlot = CreateSlot(group[0], baseWidth, rotOdd, paperBrush, borderBrush, cursorX, cursorY);
                var rightSlot = CreateSlot(group[1], baseWidth, rotOdd, paperBrush, borderBrush, cursorX + leftSlot.LogicalWidth + SpreadGap, cursorY);

                row.Children.Add(leftSlot.PaperBorder);
                row.Children.Add(rightSlot.PaperBorder);
                PagesHost.Children.Add(row);

                _slots.Add(leftSlot);
                _slots.Add(rightSlot);

                var groupH = Math.Max(leftSlot.LogicalHeight, rightSlot.LogicalHeight);
                var groupW = leftSlot.LogicalWidth + SpreadGap + rightSlot.LogicalWidth;
                if (isVertical)
                {
                    maxRowW = Math.Max(maxRowW, groupW);
                    cursorY += groupH + PageSpacing;
                }
                else
                {
                    maxColH = Math.Max(maxColH, groupH);
                    cursorX += groupW + PageSpacing;
                }
            }
        }

        if (isVertical)
        {
            _pagesUnscaledWidth = maxRowW + HostPaddingX * 2.0;
            _pagesUnscaledHeight = (groups.Count > 0 ? cursorY - PageSpacing : HostPaddingY) + HostPaddingBottom;
        }
        else
        {
            _pagesUnscaledWidth = (groups.Count > 0 ? cursorX - PageSpacing : HostPaddingX) + HostPaddingX;
            _pagesUnscaledHeight = maxColH + HostPaddingY + HostPaddingBottom;
        }

        _slotAxisIntervals = new (double Start, double Size)[_slots.Count];
        for (var idx = 0; idx < _slots.Count; idx++)
        {
            var s = _slots[idx];
            _slotAxisIntervals[idx] = isVertical
                ? (s.TopY, s.LogicalHeight)
                : (s.LeftX, s.LogicalWidth);
        }

        UpdateContentHostAlignment();
    }

    private PageSlot CreateSlot(
        int pageIndex,
        double baseWidth,
        bool rotOdd,
        Brush paperBrush,
        Brush borderBrush,
        double leftX,
        double topY)
    {
        var info = _viewModel!.Session.Pages[pageIndex];
        var logicalW = Math.Max(1.0, rotOdd ? info.HeightPoints : info.WidthPoints);
        var logicalH = Math.Max(1.0, rotOdd ? info.WidthPoints : info.HeightPoints);
        var ratio = logicalH / logicalW;

        var width = Math.Max(1.0, baseWidth);
        var height = Math.Max(1.0, Math.Round(width * ratio));

        var img = new Image
        {
            Width = width,
            Height = height,
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };

        var regionSurface = new PdfTiledPageSurface
        {
            Width = width,
            Height = height,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };

        var slotManipulationMode = GetDesiredSlotManipulationMode();
        var textSelection = new Canvas { IsHitTestVisible = true, Width = width, Height = height };
        var highlights = new Canvas { IsHitTestVisible = false, Width = width, Height = height };
        var interactive = new Canvas { Width = width, Height = height, ManipulationMode = slotManipulationMode };
        var preview = new Canvas { IsHitTestVisible = false, Width = width, Height = height };
        var pageOutline = new Border
        {
            Width = width,
            Height = height,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false
        };

        var grid = new Grid
        {
            Width = width,
            Height = height,
            Background = new SolidColorBrush(Colors.Transparent),
            ManipulationMode = slotManipulationMode
        };
        grid.Children.Add(img);
        grid.Children.Add(regionSurface);
        grid.Children.Add(textSelection);
        grid.Children.Add(highlights);
        grid.Children.Add(interactive);
        grid.Children.Add(preview);
        grid.Children.Add(pageOutline);

        var virtualize = (_viewModel?.Session.Pages.Count ?? 0) > 16;
        var border = new Border
        {
            Width = width,
            Height = height,
            Background = paperBrush,
            BorderThickness = new Thickness(0),
            Child = virtualize ? null : grid
        };

        var slot = new PageSlot(pageIndex, leftX, topY, width, height, rotOdd, border, grid, img, regionSurface, textSelection, highlights, interactive, preview);

        regionSurface.Loaded += (_, _) =>
        {
            if (_viewModel is null ||
                _viewModel.LayoutMode == PageLayoutMode.Reflow ||
                _viewModel.CropMargins ||
                _isPanning ||
                _isTwoFingerGesture ||
                PowerEfficiencyService.CurrentMode == AppPowerMode.Suspended)
                return;

            if (ClampZoom(ViewportScroll.ZoomFactor) > 1.25f)
            {
                _regionSettleTimer.Stop();
                _regionSettleTimer.Start();
            }
        };

        regionSurface.DeviceLost += (_, _) =>
        {
            slot.LastRegionRect = default;
            slot.LastRegionFullWidthPx = 0;
            if (_viewModel is null ||
                _viewModel.LayoutMode == PageLayoutMode.Reflow ||
                _viewModel.CropMargins ||
                PowerEfficiencyService.CurrentMode == AppPowerMode.Suspended)
                return;

            if (ClampZoom(ViewportScroll.ZoomFactor) > 1.25f)
            {
                _regionSettleTimer.Stop();
                _regionSettleTimer.Start();
            }
        };

        grid.PointerPressed += (_, e) => PageSlot_PointerPressed(slot, e);
        grid.PointerMoved += (_, e) => PageSlot_PointerMoved(slot, e);
        grid.PointerReleased += (_, e) => PageSlot_PointerReleased(slot, e);
        grid.PointerCanceled += (_, e) => PageSlot_PointerCanceled(slot, e);
        grid.PointerCaptureLost += (_, e) => PageSlot_PointerCanceled(slot, e);
        grid.RightTapped += (_, e) => PageSlot_RightTapped(slot, e);

        return slot;
    }

    private void PageSlot_RightTapped(PageSlot slot, RightTappedRoutedEventArgs e)
    {
        var vm = _viewModel;
        if (vm is null) return;

        // Avoid duplicate system RightTapped right after our snappy 350ms touch hold already opened the menu
        if (e.PointerDeviceType == PointerDeviceType.Touch &&
            Environment.TickCount64 < _suppressTouchRightTappedUntilTicks)
        {
            e.Handled = true;
            return;
        }

        // Leave native text-box menus alone inside interactive AcroForm fields
        if (IsInsideInteractiveFormControl(e.OriginalSource as DependencyObject, slot.Interactive))
            return;

        if (HasTextSelection && _textSelectPageIndex >= 0 && _textSelectPageIndex < _slots.Count)
        {
            RequestTextSelectionContextMenu(_slots[_textSelectPageIndex]);
            e.Handled = true;
            return;
        }

        var pos = e.GetPosition(slot.Grid);
        var normPt = ToUnrotatedNormalized(
            Math.Clamp(pos.X / Math.Max(1.0, slot.LogicalWidth), 0, 1),
            Math.Clamp(pos.Y / Math.Max(1.0, slot.LogicalHeight), 0, 1),
            vm.RotationSteps);

        vm.CurrentPageNumber = Math.Clamp(slot.PageIndex + 1, 1, Math.Max(1, vm.PageCount));

        if (!vm.HideAnnotations)
        {
            var hit = HitTestAnnotationAt(vm, slot.PageIndex, normPt.X, normPt.Y, isTouch: e.PointerDeviceType == PointerDeviceType.Touch);
            if (hit is not null)
            {
                vm.SelectedAnnotation = hit;
                AnnotationContextMenuRequested?.Invoke(hit, slot.Grid, pos);
                e.Handled = true;
                return;
            }
        }

        PageContextMenuRequested?.Invoke(slot.PageIndex, slot.Grid, pos);
        e.Handled = true;
    }

    // =========================================================================
    // M2 Interactive Drawing / Highlight / Shapes / TextBox / Note / Signature / Eraser
    // =========================================================================

    private void PageSlot_PointerPressed(PageSlot slot, PointerRoutedEventArgs e)
    {
        var vm = _viewModel;
        if (vm is null) return;

        var tool = vm.ActiveAnnotationTool;
        if (tool == AnnotationToolKind.None && vm.IsCommentToolActive)
            tool = AnnotationToolKind.StickyNote;

        var pt = e.GetCurrentPoint(slot.Grid);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
            return;

        // Track active Pen for palm rejection
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen)
        {
            _activePenDown = true;
            _activePenPointerId = e.Pointer.PointerId;
        }
        else if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
        {
            PruneStaleTouchContacts();
            _lastPageSlotTouchPointerId = e.Pointer.PointerId;

            // Palm rejection while stylus is down, and ignore all single-finger actions during 2-finger gesture.
            var isExistingContact = _touchContacts.ContainsKey(e.Pointer.PointerId);
            if (TouchPinchArbitration.ShouldIgnoreSingleFingerTouchStart(
                    _activePenDown,
                    _isTwoFingerGesture,
                    _touchContacts.Count,
                    isExistingContact))
            {
                return;
            }
        }

        // Ignore secondary touch/palm contacts while an active pointer stroke or drag is in progress
        if (_activePointerId.HasValue && _activePointerId.Value != e.Pointer.PointerId)
            return;

        // Avoid hijacking clicks inside an interactive PDF AcroForm field (including inner child visuals)
        if (IsInsideInteractiveFormControl(e.OriginalSource as DependencyObject, slot.Interactive))
            return;

        var isTouch = e.Pointer.PointerDeviceType == PointerDeviceType.Touch;
        if (isTouch)
            _preTouchSelectedAnnotation = vm.SelectedAnnotation;
        var pos = pt.Position;
        var normPt = ToUnrotatedNormalized(pos.X / slot.LogicalWidth, pos.Y / slot.LogicalHeight, vm.RotationSteps);

        // Select / Move / Resize added elements when using the Select tool in Annotate or Edit mode,
        // OR open links / select text in Read, Annotate, Edit (Select), and Convert modes
        if (tool == AnnotationToolKind.None)
        {
            var ctrlHeld = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

            if (vm.ActiveMode == AppWorkspaceMode.Organize)
                return;

            // 0. Hit-test active PDF text selection start/end handles (touch & mouse)
            var handleHit = HitTestTextSelectionHandle(slot, pos, vm.RotationSteps, isTouch);
            if (handleHit != 0)
            {
                BeginTextSelectionHandleDrag(slot, handleHit, pos, normPt, e.Pointer);
                e.Handled = true;
                return;
            }

            if (vm.ActiveMode == AppWorkspaceMode.Read || ctrlHeld)
            {
                if (ctrlHeld)
                {
                    if (TryActivateLinkAt(vm, slot.PageIndex, normPt.X, normPt.Y))
                    {
                        _linkClickSlot = null;
                        e.Handled = true;
                        return;
                    }
                }
                if (isTouch && vm.ActiveMode == AppWorkspaceMode.Read)
                {
                    _linkClickSlot = slot;
                    _linkClickScreenPos = e.GetCurrentPoint(ViewportScroll).Position;
                    _linkClickNorm = normPt;
                }
            }

            if (vm.ActiveMode is AppWorkspaceMode.Annotate or AppWorkspaceMode.Edit && !vm.HideAnnotations)
            {
                var interactiveZoom = GetInteractiveZoomFactor();
                // 1. Check rotation handle & 4 corner resize handles of currently selected element first
                if (vm.SelectedAnnotation is { } currentSel &&
                    currentSel.PageIndex == slot.PageIndex)
                {
                    if (AnnotationRotationMath.IsRotatableKind(currentSel.Kind) &&
                        HitTestRotationHandle(slot, currentSel, pos, vm.RotationSteps, isTouch, interactiveZoom))
                    {
                        BeginRotateElement(slot, currentSel, pos, e.Pointer, e.OriginalSource as UIElement);
                        e.Handled = true;
                        return;
                    }

                    if (IsResizableKind(currentSel.Kind))
                    {
                        var corner = HitTestResizeHandle(slot, currentSel, pos, vm.RotationSteps, isTouch, interactiveZoom);
                        if (corner >= 0)
                        {
                            BeginManipulateElement(slot, currentSel, corner, normPt, pos, e.Pointer, e.OriginalSource as UIElement, skipTouchSlop: true);
                            e.Handled = true;
                            return;
                        }
                    }
                }

                // 2. Hit-test embedded paperclip pins (click opens full manager; drag moves pin!)
                var hitPin = HitTestEmbeddedAttachmentPin(vm, slot.PageIndex, normPt.X, normPt.Y);
                if (hitPin is not null)
                {
                    _drawingSlot = slot;
                    _activePointerId = e.Pointer.PointerId;
                    _activePointerDeviceType = e.Pointer.PointerDeviceType;
                    _draggingPinFileName = ExtractAttachmentFileName(hitPin);
                    _draggingPinStartLocal = pos;
                    _draggingPinMoved = false;
                    _draggingPinPreview = null;
                    if (isTouch) LockTouchDragScroll();
                    (e.OriginalSource as UIElement)?.CancelDirectManipulations();
                    slot.Grid.CancelDirectManipulations();
                    slot.Grid.CapturePointer(e.Pointer);
                    e.Handled = true;
                    return;
                }

                // 3. Hit-test existing added annotations (topmost first)
                var hit = HitTestAnnotationAt(vm, slot.PageIndex, normPt.X, normPt.Y, isTouch);
                if (hit is not null)
                {
                    var now = DateTimeOffset.UtcNow;
                    var isDoubleClick = string.Equals(_lastClickedItemId, hit.Id, StringComparison.Ordinal) &&
                        (now - _lastClickTime).TotalMilliseconds < 420;
                    _lastClickTime = now;
                    _lastClickedItemId = hit.Id;

                    vm.SelectedAnnotation = hit;

                    if (isDoubleClick && hit.Kind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox or AnnotationToolKind.Stamp or AnnotationToolKind.StickyNote or AnnotationToolKind.Link)
                    {
                        if (isTouch)
                            ClearAllTouchContactsAfterPopup();
                        AnnotationDoubleClicked?.Invoke(hit);
                        e.Handled = true;
                        return;
                    }

                    if (IsMovableKind(hit.Kind))
                    {
                        BeginManipulateElement(slot, hit, -1, normPt, pos, e.Pointer, e.OriginalSource as UIElement);
                    }

                    if (isTouch)
                    {
                        // Snappy 350ms touch hold (without moving) opens the element right-click menu
                        ArmTouchLongPress(slot, e.Pointer, pos, normPt, hit);
                    }

                    e.Handled = true;
                    return;
                }
            }

            // Double-click on page text:
            // - In Edit mode: keep existing in-place text edit (mouse/pen)
            // - In Read/Annotate(Select)/Convert: select word and enter word-snap drag mode
            if (!isTouch)
            {
                // Clicking outside any selected annotation (mouse/touchpad/pen) immediately acts like Esc
                if (vm.SelectedAnnotation is not null)
                    vm.SelectedAnnotation = null;
                var now = DateTimeOffset.UtcNow;
                var clickKey = $"__text_p{slot.PageIndex}";
                var isDoubleClick = string.Equals(_lastClickedItemId, clickKey, StringComparison.Ordinal) &&
                    (now - _lastClickTime).TotalMilliseconds < 420;
                _lastClickTime = now;
                _lastClickedItemId = clickKey;

                if (isDoubleClick)
                {
                    if (vm.ActiveMode == AppWorkspaceMode.Edit)
                    {
                        var lineHit = vm.Session.GetTextLineAtPoint(slot.PageIndex, normPt.X, normPt.Y);
                        if (lineHit is { } lh)
                        {
                            ClearTextSelection();
                            ExistingTextLineClicked?.Invoke(slot.PageIndex, lh.Bounds, lh.Text, lh.EstimatedFontSize);
                            e.Handled = true;
                            return;
                        }
                    }
                    else if (TrySelectWordAt(slot, normPt))
                    {
                        vm.CurrentPageNumber = Math.Clamp(slot.PageIndex + 1, 1, Math.Max(1, vm.PageCount));
                        if (vm.SelectedAnnotation is not null)
                            vm.SelectedAnnotation = null;

                        _textSelectSlot = slot;
                        _textSelectPointerId = e.Pointer.PointerId;
                        _textSelectStartLocal = pos;
                        _textSelectDragStartNorm = normPt;
                        _textSelectDragEndNorm = normPt;
                        _textSelectDragging = false;
                        _textSelectWordSnap = true;
                        _textSelectHandleDragMode = 0;
                        _hasPendingTextSelectEnd = false;
                        slot.Grid.CancelDirectManipulations();
                        slot.Grid.CapturePointer(e.Pointer);
                        e.Handled = true;
                        return;
                    }
                }

                // Begin mouse/pen text-selection drag candidate (>=4px threshold on move)
                _textSelectSlot = slot;
                _textSelectPointerId = e.Pointer.PointerId;
                _textSelectStartLocal = pos;
                _textSelectDragStartNorm = normPt;
                _textSelectDragEndNorm = normPt;
                _textSelectDragging = false;
                _textSelectWordSnap = false;
                _textSelectHandleDragMode = 0;
                _hasPendingTextSelectEnd = false;
                slot.Grid.CancelDirectManipulations();
                slot.Grid.CapturePointer(e.Pointer);
                e.Handled = true;
                return;
            }

            // Touch text selection in Read / Annotate(Select) / Convert modes:
            // 1. Real single-finger double-tap (1st tap committed on clean single-finger release) -> word-snap drag mode
            // 2. Single-finger long-press (~450ms, <8px move) -> select word & drag; otherwise ScrollViewer pans normally
            if (vm.ActiveMode is AppWorkspaceMode.Read or AppWorkspaceMode.Annotate or AppWorkspaceMode.Convert)
            {
                var now = DateTimeOffset.UtcNow;
                var isDoubleTap = _lastTouchTextTapPageIndex == slot.PageIndex &&
                    (now - _lastTouchTextTapReleaseTime).TotalMilliseconds < 420 &&
                    Math.Abs(pos.X - _lastTextTapPos.X) < 36 &&
                    Math.Abs(pos.Y - _lastTextTapPos.Y) < 36;

                if (isDoubleTap)
                {
                    ResetTouchTextTapTracking();
                    if (TrySelectWordAt(slot, normPt))
                    {
                        CancelTouchLongPress();
                        _textSelectionCreatedByCurrentTouch = true;
                        _linkClickSlot = null;
                        vm.CurrentPageNumber = Math.Clamp(slot.PageIndex + 1, 1, Math.Max(1, vm.PageCount));
                        if (vm.SelectedAnnotation is not null)
                            vm.SelectedAnnotation = null;

                        _textSelectSlot = slot;
                        _textSelectPointerId = e.Pointer.PointerId;
                        _textSelectStartLocal = pos;
                        _textSelectDragStartNorm = normPt;
                        _textSelectDragEndNorm = normPt;
                        _textSelectDragging = false;
                        _textSelectWordSnap = true;
                        _textSelectHandleDragMode = 0;
                        _hasPendingTextSelectEnd = false;
                        slot.Grid.CancelDirectManipulations();
                        slot.Grid.CapturePointer(e.Pointer);
                        e.Handled = true;
                        return;
                    }
                }
                else
                {
                    _pendingTouchTextTapPointerId = e.Pointer.PointerId;
                    _pendingTouchTextTapPageIndex = slot.PageIndex;
                    _pendingTouchTextTapStartPos = pos;
                    _pendingTouchTextTapDownTime = now;
                }

                ArmTouchLongPress(slot, e.Pointer, pos, normPt);
            }
            else if (vm.ActiveMode == AppWorkspaceMode.Edit)
            {
                // Snappy 350ms touch hold on blank Edit-mode page opens the page right-click menu
                ArmTouchLongPress(slot, e.Pointer, pos, normPt);
            }

            // Tapping outside the selected item acts like Esc and immediately removes the selection highlight
            // (if a 2nd finger lands to pinch, RollbackActiveTouchAction restores _preTouchSelectedAnnotation).
            if (vm.SelectedAnnotation is not null)
                vm.SelectedAnnotation = null;
            return;
        }

        // Defer spot-placement tools on touch until confirmed single-finger release so a 2-finger pinch never drops a stray item
        if (isTouch && tool is AnnotationToolKind.StickyNote or AnnotationToolKind.TextBox or AnnotationToolKind.AddText
            or AnnotationToolKind.Stamp or AnnotationToolKind.FormMark or AnnotationToolKind.Signature or AnnotationToolKind.FileAttachment)
        {
            _pendingSpotSlot = slot;
            _pendingSpotTool = tool;
            _pendingSpotNorm = normPt;
            _pendingSpotStartPos = pos;
            _pendingSpotPointerId = e.Pointer.PointerId;
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.StickyNote)
        {
            CommentSpotClicked?.Invoke(slot.PageIndex, new PdfNormalizedRect(
                Math.Clamp(normPt.X, 0.01, 0.94),
                Math.Clamp(normPt.Y, 0.01, 0.94),
                0.035,
                0.035));
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.TextBox)
        {
            TextBoxSpotClicked?.Invoke(slot.PageIndex, new PdfNormalizedRect(
                Math.Clamp(normPt.X, 0.02, 0.72),
                Math.Clamp(normPt.Y, 0.02, 0.90),
                0.26,
                0.08));
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.AddText)
        {
            var existingTextAnnot = HitTestAnnotationAt(vm, slot.PageIndex, normPt.X, normPt.Y, isTouch);
            if (existingTextAnnot is { Kind: AnnotationToolKind.AddText or AnnotationToolKind.TextBox })
            {
                vm.SelectedAnnotation = existingTextAnnot;
                AnnotationDoubleClicked?.Invoke(existingTextAnnot);
                e.Handled = true;
                return;
            }

            var lineHit = vm.Session.GetTextLineAtPoint(slot.PageIndex, normPt.X, normPt.Y);
            if (lineHit is { } lh)
            {
                ExistingTextLineClicked?.Invoke(slot.PageIndex, lh.Bounds, lh.Text, lh.EstimatedFontSize);
                e.Handled = true;
                return;
            }

            AddTextSpotClicked?.Invoke(slot.PageIndex, new PdfNormalizedRect(
                Math.Clamp(normPt.X, 0.02, 0.72),
                Math.Clamp(normPt.Y, 0.02, 0.90),
                0.28,
                0.06));
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.Stamp)
        {
            StampSpotClicked?.Invoke(slot.PageIndex, normPt.X, normPt.Y);
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.FormMark)
        {
            FormMarkSpotClicked?.Invoke(slot.PageIndex, normPt.X, normPt.Y);
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.Signature)
        {
            SignatureSpotClicked?.Invoke(slot.PageIndex, normPt.X, normPt.Y);
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.FileAttachment)
        {
            AttachmentSpotClicked?.Invoke(slot.PageIndex, normPt.X, normPt.Y);
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.Eraser)
        {
            _drawingSlot = slot;
            _activePointerId = e.Pointer.PointerId;
            _activePointerDeviceType = e.Pointer.PointerDeviceType;
            _isErasing = true;
            _touchEraseBatchActive = isTouch;
            vm.AnnotationsStore.BeginBatch("Erase");
            slot.Grid.CancelDirectManipulations();
            slot.Grid.CapturePointer(e.Pointer);
            TryEraseAt(slot, normPt.X, normPt.Y, isTouch);
            e.Handled = true;
            return;
        }

        // Drag-based tools: Ink, Highlight, Underline, Strikethrough, Rectangle, Ellipse, Line, Arrow
        _drawingSlot = slot;
        _activePointerId = e.Pointer.PointerId;
        _activePointerDeviceType = e.Pointer.PointerDeviceType;
        _dragStartLocal = pos;
        slot.Preview.Children.Clear();
        slot.Grid.CancelDirectManipulations();
        slot.Grid.CapturePointer(e.Pointer);

        if (tool == AnnotationToolKind.Ink)
        {
            _activeInkStroke = [new NormalizedPoint(normPt.X, normPt.Y, pt.Properties.Pressure)];
            _activeInkPolyline = new Polyline
            {
                Stroke = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, vm.ActiveAnnotationOpacity)),
                StrokeThickness = Math.Max(1.2, vm.ActiveStrokeWidth),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            _activeInkPolyline.Points.Add(pos);
            slot.Preview.Children.Add(_activeInkPolyline);
        }
        else
        {
            UpdateShapePreview(slot, tool, pos, pos);
        }

        e.Handled = true;
    }

    private void PageSlot_PointerMoved(PageSlot slot, PointerRoutedEventArgs e)
    {
        var vm = _viewModel;
        if (vm is null) return;

        if (_pendingTouchTextTapPointerId.HasValue && e.Pointer.PointerId == _pendingTouchTextTapPointerId.Value)
        {
            if (_isTwoFingerGesture || _touchContacts.Count >= 2)
            {
                _pendingTouchTextTapPointerId = null;
                _pendingTouchTextTapPageIndex = -1;
            }
            else if (slot.PageIndex == _pendingTouchTextTapPageIndex)
            {
                var tapCur = e.GetCurrentPoint(slot.Grid).Position;
                var tdx = tapCur.X - _pendingTouchTextTapStartPos.X;
                var tdy = tapCur.Y - _pendingTouchTextTapStartPos.Y;
                if (tdx * tdx + tdy * tdy > 196.0)
                {
                    _pendingTouchTextTapPointerId = null;
                    _pendingTouchTextTapPageIndex = -1;
                }
            }
        }

        if (_touchLongPressPointerId.HasValue && e.Pointer.PointerId == _touchLongPressPointerId.Value)
        {
            if (_isTwoFingerGesture || _touchContacts.Count >= 2)
            {
                CancelTouchLongPress();
            }
            else if (ReferenceEquals(_touchLongPressSlot, slot))
            {
                var lpCur = e.GetCurrentPoint(slot.Grid).Position;
                var ldx = lpCur.X - _touchLongPressStartLocal.X;
                var ldy = lpCur.Y - _touchLongPressStartLocal.Y;
                if (ldx * ldx + ldy * ldy > 64.0)
                    CancelTouchLongPress();
            }
        }

        if (ReferenceEquals(_textSelectSlot, slot) &&
            _textSelectPointerId.HasValue &&
            e.Pointer.PointerId == _textSelectPointerId.Value)
        {
            if (_isTwoFingerGesture || _touchContacts.Count >= 2)
            {
                slot.Grid.ReleasePointerCapture(e.Pointer);
                ResetTextSelectionDragState();
                return;
            }

            var cur = e.GetCurrentPoint(slot.Grid).Position;
            cur = new Point(Math.Clamp(cur.X, 0, slot.LogicalWidth), Math.Clamp(cur.Y, 0, slot.LogicalHeight));
            var dx = cur.X - _textSelectStartLocal.X;
            var dy = cur.Y - _textSelectStartLocal.Y;
            if (!_textSelectDragging)
            {
                if (dx * dx + dy * dy < 16.0)
                {
                    e.Handled = true;
                    return;
                }
                _textSelectDragging = true;
                TextSelectionContextMenuDismissRequested?.Invoke();
            }

            _lastTextSelectViewportPos = e.GetCurrentPoint(ViewportScroll).Position;
            _hasLastTextSelectViewportPos = true;
            UpdateTextSelectAutoScrollTimerState();

            var queryY = _textSelectHandleDragMode != 0 ? Math.Clamp(cur.Y - 6.0, 0, slot.LogicalHeight) : cur.Y;
            var endNorm = ToUnrotatedNormalized(cur.X / slot.LogicalWidth, queryY / slot.LogicalHeight, vm.RotationSteps);
            _textSelectDragEndNorm = endNorm;
            var elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(_lastTextSelectQueryTicks).TotalMilliseconds;
            if (elapsedMs >= 20.0)
            {
                _textSelectThrottleTimer.Stop();
                _hasPendingTextSelectEnd = false;
                UpdateTextSelectionRange(slot, _textSelectDragStartNorm, endNorm, expandToWord: _textSelectWordSnap, preserveOnEmpty: true);
            }
            else
            {
                _hasPendingTextSelectEnd = true;
                if (!_textSelectThrottleTimer.IsRunning)
                    _textSelectThrottleTimer.Start();
            }
            e.Handled = true;
            return;
        }

        if (!ReferenceEquals(_drawingSlot, slot)) return;
        if (_activePointerId.HasValue && e.Pointer.PointerId != _activePointerId.Value) return;

        // Live drag-to-move for embedded paperclip pin
        if (!string.IsNullOrEmpty(_draggingPinFileName))
        {
            var cur = e.GetCurrentPoint(slot.Grid).Position;
            cur = new Point(Math.Clamp(cur.X, 0, slot.LogicalWidth), Math.Clamp(cur.Y, 0, slot.LogicalHeight));
            var dx = cur.X - _draggingPinStartLocal.X;
            var dy = cur.Y - _draggingPinStartLocal.Y;
            if (dx * dx + dy * dy >= 25.0)
            {
                _draggingPinMoved = true;
                if (_draggingPinPreview is null)
                {
                    _draggingPinPreview = CreatePaperclipPinVisual($"Moving {_draggingPinFileName}");
                    _draggingPinPreview.Opacity = 0.85;
                    slot.Preview.Children.Add(_draggingPinPreview);
                }
                Canvas.SetLeft(_draggingPinPreview, cur.X - 13);
                Canvas.SetTop(_draggingPinPreview, cur.Y - 13);
            }
            e.Handled = true;
            return;
        }

        // Live move / corner-resize / rotation of selected element
        if (_manipulatingItem is not null)
        {
            if (_activePointerDeviceType == PointerDeviceType.Touch &&
                (_isTwoFingerGesture || _touchContacts.Count >= 2))
            {
                return;
            }

            var cur = e.GetCurrentPoint(slot.Grid).Position;
            cur = new Point(Math.Clamp(cur.X, 0, slot.LogicalWidth), Math.Clamp(cur.Y, 0, slot.LogicalHeight));

            if (_activePointerDeviceType == PointerDeviceType.Touch && !_manipulatedMoved && !_manipulatingSkipTouchSlop)
            {
                var tdx = cur.X - _manipulatingTouchStartLocal.X;
                var tdy = cur.Y - _manipulatingTouchStartLocal.Y;
                if (!TouchPinchArbitration.HasExceededBodyTouchMoveSlop(tdx, tdy))
                {
                    e.Handled = true;
                    return;
                }
            }

            var norm = ToUnrotatedNormalized(cur.X / slot.LogicalWidth, cur.Y / slot.LogicalHeight, vm.RotationSteps);

            if (_resizeCorner == -2)
            {
                _manipulatedMoved = true;
                var tr = TransformRect(_origBounds, vm.RotationSteps);
                var cx = (tr.X + tr.Width * 0.5) * slot.LogicalWidth;
                var cy = (tr.Y + tr.Height * 0.5) * slot.LogicalHeight;
                var curAngle = Math.Atan2(cur.Y - cy, cur.X - cx) * 180.0 / Math.PI;
                var shiftHeld = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                var snapped = AnnotationRotationMath.SnapAngle(_origRotationDegrees + (curAngle - _rotateStartAngleDeg), shiftHeld);
                _manipulatingItem.RotationDegrees = snapped;
                ShowRotationBadge(slot, cur, snapped);
            }
            else if (_resizeCorner < 0)
            {
                var dx = norm.X - _dragStartNorm.X;
                var dy = norm.Y - _dragStartNorm.Y;
                if (Math.Abs(dx) > 0.001 || Math.Abs(dy) > 0.001)
                    _manipulatedMoved = true;

                var clampedX = Math.Clamp(_origBounds.X + dx, 0.005, Math.Max(0.005, 0.995 - _origBounds.Width));
                var clampedY = Math.Clamp(_origBounds.Y + dy, 0.005, Math.Max(0.005, 0.995 - _origBounds.Height));
                var actualDx = clampedX - _origBounds.X;
                var actualDy = clampedY - _origBounds.Y;

                _manipulatingItem.Bounds = new PdfNormalizedRect(clampedX, clampedY, _origBounds.Width, _origBounds.Height);
                if (_origStrokes is not null && _manipulatingItem.Strokes.Count == _origStrokes.Count)
                {
                    for (var s = 0; s < _origStrokes.Count; s++)
                    {
                        var src = _origStrokes[s];
                        var dst = _manipulatingItem.Strokes[s];
                        for (var p = 0; p < src.Count; p++)
                            dst[p] = new NormalizedPoint(src[p].X + actualDx, src[p].Y + actualDy, src[p].Pressure);
                    }
                }
            }
            else
            {
                _manipulatedMoved = true;
                var isTextResizable = _manipulatingItem.Kind is AnnotationToolKind.AddText or AnnotationToolKind.TextBox
                    || (_manipulatingItem.Kind == AnnotationToolKind.Link && !string.IsNullOrWhiteSpace(_manipulatingItem.LinkDisplayText));

                if (isTextResizable && _origBounds.Height > 0.005)
                {
                    ResizeTextAnnotationAnchored(slot, vm, _manipulatingItem, _origBounds, _origFontSize, _origRotationDegrees, _resizeCorner, norm);
                }
                else
                {
                    var newRect = ComputeResizedRect(_origBounds, _resizeCorner, norm, _origRotationDegrees);
                    _manipulatingItem.Bounds = newRect;

                    if (_origStrokes is not null && _manipulatingItem.Strokes.Count == _origStrokes.Count &&
                        _origBounds.Width > 0.0001 && _origBounds.Height > 0.0001)
                    {
                        for (var s = 0; s < _origStrokes.Count; s++)
                        {
                            var src = _origStrokes[s];
                            var dst = _manipulatingItem.Strokes[s];
                            for (var p = 0; p < src.Count; p++)
                            {
                                var u = (src[p].X - _origBounds.X) / _origBounds.Width;
                                var v = (src[p].Y - _origBounds.Y) / _origBounds.Height;
                                dst[p] = new NormalizedPoint(newRect.X + u * newRect.Width, newRect.Y + v * newRect.Height, src[p].Pressure);
                            }
                        }
                    }
                }
            }

            PopulateInteractiveLayer(slot, vm);
            e.Handled = true;
            return;
        }

        var tool = vm.ActiveAnnotationTool;
        if (_isErasing && tool == AnnotationToolKind.Eraser)
        {
            var cur = e.GetCurrentPoint(slot.Grid).Position;
            var norm = ToUnrotatedNormalized(cur.X / slot.LogicalWidth, cur.Y / slot.LogicalHeight, vm.RotationSteps);
            ShowEraserBrushPreview(slot, cur);
            TryEraseAt(slot, norm.X, norm.Y, e.Pointer.PointerDeviceType == PointerDeviceType.Touch);
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.Ink && _activeInkStroke is not null && _activeInkPolyline is not null)
        {
            var intermediates = e.GetIntermediatePoints(slot.Grid);
            for (var i = intermediates.Count - 1; i >= 0; i--)
            {
                var p = intermediates[i];
                var pos = p.Position;
                if (pos.X < 0 || pos.Y < 0 || pos.X > slot.LogicalWidth || pos.Y > slot.LogicalHeight)
                    continue;

                var lastUi = _activeInkPolyline.Points[^1];
                var dx = pos.X - lastUi.X;
                var dy = pos.Y - lastUi.Y;
                if (dx * dx + dy * dy < 2.25) continue;

                _activeInkPolyline.Points.Add(pos);
                var norm = ToUnrotatedNormalized(pos.X / slot.LogicalWidth, pos.Y / slot.LogicalHeight, vm.RotationSteps);
                _activeInkStroke.Add(new NormalizedPoint(norm.X, norm.Y, p.Properties.Pressure));
            }
            e.Handled = true;
            return;
        }

        var end = e.GetCurrentPoint(slot.Grid).Position;
        end = new Point(Math.Clamp(end.X, 0, slot.LogicalWidth), Math.Clamp(end.Y, 0, slot.LogicalHeight));
        UpdateShapePreview(slot, tool, _dragStartLocal, end);
        e.Handled = true;
    }

    private void PageSlot_PointerCanceled(PageSlot slot, PointerRoutedEventArgs e)
    {
        var vm = _viewModel;
        if (vm is null) return;

        if (_pendingTouchTextTapPointerId.HasValue && e.Pointer.PointerId == _pendingTouchTextTapPointerId.Value)
        {
            _pendingTouchTextTapPointerId = null;
            _pendingTouchTextTapPageIndex = -1;
        }

        if (_touchLongPressPointerId.HasValue && e.Pointer.PointerId == _touchLongPressPointerId.Value)
            CancelTouchLongPress();

        if (ReferenceEquals(_textSelectSlot, slot) &&
            _textSelectPointerId.HasValue &&
            e.Pointer.PointerId == _textSelectPointerId.Value)
        {
            ResetTextSelectionDragState();
            slot.Grid.ReleasePointerCapture(e.Pointer);
            return;
        }

        if (!ReferenceEquals(_drawingSlot, slot)) return;
        if (_activePointerId.HasValue && e.Pointer.PointerId != _activePointerId.Value) return;

        // If an in-progress ink stroke already captured real points before a cancel/capture-loss, keep it;
        // otherwise cancel cleanly without creating bogus zero-size marks.
        if (vm.ActiveAnnotationTool == AnnotationToolKind.Ink && _activeInkStroke is { Count: >= 2 })
        {
            PageSlot_PointerReleased(slot, e);
            return;
        }

        if (_manipulatingItem is not null && _manipulatedMoved)
        {
            var item = _manipulatingItem;
            var origSnapshot = _origSnapshot;
            var label = _resizeCorner == -2 ? $"Rotate {item.DisplayKind}" : _resizeCorner < 0 ? $"Move {item.DisplayKind}" : $"Resize {item.DisplayKind}";
            slot.Grid.ReleasePointerCapture(e.Pointer);
            ResetDrawingState();
            if (origSnapshot is not null)
                vm.AnnotationsStore.RecordMutation(item, origSnapshot, label);
            else
                vm.AnnotationsStore.NotifyItemMutated(item);
            if (ReferenceEquals(vm.SelectedAnnotation, item))
                vm.ActiveFontSize = item.FontSize;
            return;
        }

        if (_isErasing)
            vm.AnnotationsStore.CommitBatch();

        slot.Grid.ReleasePointerCapture(e.Pointer);
        ResetDrawingState();
    }

    private void PageSlot_PointerReleased(PageSlot slot, PointerRoutedEventArgs e)
    {
        var vm = _viewModel;
        if (vm is null) return;

        if (_pendingTouchTextTapPointerId.HasValue && e.Pointer.PointerId == _pendingTouchTextTapPointerId.Value)
        {
            var tapPageIndex = _pendingTouchTextTapPageIndex;
            var tapStartPos = _pendingTouchTextTapStartPos;
            var tapDownTime = _pendingTouchTextTapDownTime;
            _pendingTouchTextTapPointerId = null;
            _pendingTouchTextTapPageIndex = -1;

            if (!_isTwoFingerGesture &&
                _touchState != TouchGestureState.TwoFingerGesture &&
                _touchContacts.Count <= 1 &&
                slot.PageIndex == tapPageIndex)
            {
                var now = DateTimeOffset.UtcNow;
                var releasePos = e.GetCurrentPoint(slot.Grid).Position;
                var tdx = releasePos.X - tapStartPos.X;
                var tdy = releasePos.Y - tapStartPos.Y;
                if ((now - tapDownTime).TotalMilliseconds < 320 && tdx * tdx + tdy * tdy <= 196.0)
                {
                    _lastTouchTextTapPageIndex = slot.PageIndex;
                    _lastTextTapPos = releasePos;
                    _lastTouchTextTapReleaseTime = now;
                }
                else
                {
                    _lastTouchTextTapPageIndex = -1;
                    _lastTouchTextTapReleaseTime = default;
                }
            }
            else
            {
                _lastTouchTextTapPageIndex = -1;
                _lastTouchTextTapReleaseTime = default;
            }
        }

        if (_touchLongPressPointerId.HasValue && e.Pointer.PointerId == _touchLongPressPointerId.Value)
            CancelTouchLongPress();

        if (ReferenceEquals(_textSelectSlot, slot) &&
            _textSelectPointerId.HasValue &&
            e.Pointer.PointerId == _textSelectPointerId.Value)
        {
            // Snapshot state and reset BEFORE ReleasePointerCapture, because ReleasePointerCapture
            // synchronously raises PointerCaptureLost -> PageSlot_PointerCanceled in WinUI 3.
            _textSelectionCreatedByCurrentTouch = false;
            var wasDragging = _textSelectDragging;
            var wasWordSnap = _textSelectWordSnap;
            var handleDragMode = _textSelectHandleDragMode;
            var startNorm = _textSelectDragStartNorm;
            var endPos = e.GetCurrentPoint(slot.Grid).Position;
            endPos = new Point(Math.Clamp(endPos.X, 0, slot.LogicalWidth), Math.Clamp(endPos.Y, 0, slot.LogicalHeight));
            var queryY = handleDragMode != 0 ? Math.Clamp(endPos.Y - 6.0, 0, slot.LogicalHeight) : endPos.Y;
            var endNorm = ToUnrotatedNormalized(endPos.X / slot.LogicalWidth, queryY / slot.LogicalHeight, vm.RotationSteps);
            ResetTextSelectionDragState();
            slot.Grid.ReleasePointerCapture(e.Pointer);

            if (wasDragging)
            {
                UpdateTextSelectionRange(slot, startNorm, endNorm, expandToWord: wasWordSnap, preserveOnEmpty: true);
                vm.CurrentPageNumber = Math.Clamp(slot.PageIndex + 1, 1, Math.Max(1, vm.PageCount));
                if (HasTextSelection)
                {
                    if (vm.SelectedAnnotation is not null)
                        vm.SelectedAnnotation = null;
                    RequestTextSelectionContextMenu(slot);
                }
            }
            else if (wasWordSnap)
            {
                // Crisp release after double-click/double-tap or long-press: preserve the selected word
                vm.CurrentPageNumber = Math.Clamp(slot.PageIndex + 1, 1, Math.Max(1, vm.PageCount));
                if (HasTextSelection)
                {
                    if (vm.SelectedAnnotation is not null)
                        vm.SelectedAnnotation = null;
                    RequestTextSelectionContextMenu(slot);
                }
            }
            else
            {
                // Crisp click (<4px): clear active text selection and fall through to link / sticky note / deselect
                ClearTextSelection();
                if (!TryActivateStickyNoteAt(vm, slot.PageIndex, endNorm.X, endNorm.Y) &&
                    vm.ActiveMode == AppWorkspaceMode.Read)
                {
                    TryActivateLinkAt(vm, slot.PageIndex, endNorm.X, endNorm.Y);
                }
                if (vm.SelectedAnnotation is not null)
                    vm.SelectedAnnotation = null;
            }

            e.Handled = true;
            return;
        }

        if (!ReferenceEquals(_drawingSlot, slot)) return;
        if (_activePointerId.HasValue && e.Pointer.PointerId != _activePointerId.Value) return;

        // Snapshot drawing/manipulation state and reset BEFORE ReleasePointerCapture, because
        // ReleasePointerCapture synchronously raises PointerCaptureLost -> PageSlot_PointerCanceled in WinUI 3.
        var pinName = _draggingPinFileName;
        var pinDidMove = _draggingPinMoved;
        var manipItem = _manipulatingItem;
        var manipMoved = _manipulatedMoved;
        var origSnapshot = _origSnapshot;
        var resizeCorner = _resizeCorner;
        var wasErasing = _isErasing;
        var activeInkStroke = _activeInkStroke;
        var activeDeviceType = _activePointerDeviceType;
        var dragStartLocal = _dragStartLocal;

        ResetDrawingState();
        slot.Grid.ReleasePointerCapture(e.Pointer);

        if (!string.IsNullOrEmpty(pinName))
        {
            var end = e.GetCurrentPoint(slot.Grid).Position;
            end = new Point(Math.Clamp(end.X, 0, slot.LogicalWidth), Math.Clamp(end.Y, 0, slot.LogicalHeight));
            var endNorm = ToUnrotatedNormalized(end.X / slot.LogicalWidth, end.Y / slot.LogicalHeight, vm.RotationSteps);

            if (pinDidMove)
                AttachmentPinMoved?.Invoke(pinName, slot.PageIndex, endNorm.X, endNorm.Y);
            else if (!(activeDeviceType == PointerDeviceType.Touch && _isTwoFingerGesture))
                AttachmentPinClicked?.Invoke(pinName);

            e.Handled = true;
            return;
        }

        if (manipItem is not null)
        {
            var label = resizeCorner == -2 ? $"Rotate {manipItem.DisplayKind}" : resizeCorner < 0 ? $"Move {manipItem.DisplayKind}" : $"Resize {manipItem.DisplayKind}";
            if (manipMoved)
            {
                if (origSnapshot is not null)
                    vm.AnnotationsStore.RecordMutation(manipItem, origSnapshot, label);
                else
                    vm.AnnotationsStore.NotifyItemMutated(manipItem);
                if (ReferenceEquals(vm.SelectedAnnotation, manipItem))
                    vm.ActiveFontSize = manipItem.FontSize;
            }
            e.Handled = true;
            return;
        }

        var tool = vm.ActiveAnnotationTool;

        if (wasErasing)
        {
            vm.AnnotationsStore.CommitBatch();
            e.Handled = true;
            return;
        }

        if (tool == AnnotationToolKind.Ink && activeInkStroke is not null && activeInkStroke.Count >= 2)
        {
            var minX = activeInkStroke.Min(p => p.X);
            var minY = activeInkStroke.Min(p => p.Y);
            var maxX = activeInkStroke.Max(p => p.X);
            var maxY = activeInkStroke.Max(p => p.Y);

            vm.AnnotationsStore.Add(new AnnotationItem
            {
                PageIndex = slot.PageIndex,
                Kind = AnnotationToolKind.Ink,
                Bounds = new PdfNormalizedRect(minX, minY, Math.Max(0.005, maxX - minX), Math.Max(0.005, maxY - minY)),
                ColorArgb = vm.ActiveAnnotationColorArgb,
                StrokeWidth = vm.ActiveStrokeWidth,
                Opacity = vm.ActiveAnnotationOpacity,
                Strokes = [activeInkStroke]
            });
        }
        else if (tool is AnnotationToolKind.Highlight or AnnotationToolKind.AreaHighlight or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough
            or AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse or AnnotationToolKind.Line or AnnotationToolKind.Arrow
            or AnnotationToolKind.Redact or AnnotationToolKind.Image or AnnotationToolKind.Link)
        {
            var end = e.GetCurrentPoint(slot.Grid).Position;
            end = new Point(Math.Clamp(end.X, 0, slot.LogicalWidth), Math.Clamp(end.Y, 0, slot.LogicalHeight));
            var dx = Math.Abs(end.X - dragStartLocal.X);
            var dy = Math.Abs(end.Y - dragStartLocal.Y);

            var p0 = ToUnrotatedNormalized(dragStartLocal.X / slot.LogicalWidth, dragStartLocal.Y / slot.LogicalHeight, vm.RotationSteps);
            var p1 = ToUnrotatedNormalized(end.X / slot.LogicalWidth, end.Y / slot.LogicalHeight, vm.RotationSteps);

            if (tool == AnnotationToolKind.Image)
            {
                var rect = (dx >= 10 && dy >= 10)
                    ? new PdfNormalizedRect(Math.Min(p0.X, p1.X), Math.Min(p0.Y, p1.Y), Math.Abs(p1.X - p0.X), Math.Abs(p1.Y - p0.Y))
                    : new PdfNormalizedRect(Math.Clamp(p0.X - 0.15, 0.02, 0.68), Math.Clamp(p0.Y - 0.11, 0.02, 0.76), 0.30, 0.22);
                ImageRectDragged?.Invoke(slot.PageIndex, rect);
            }
            else if (tool == AnnotationToolKind.Link)
            {
                var rect = (dx >= 8 || dy >= 8)
                    ? new PdfNormalizedRect(Math.Min(p0.X, p1.X), Math.Min(p0.Y, p1.Y), Math.Max(0.05, Math.Abs(p1.X - p0.X)), Math.Max(0.022, Math.Abs(p1.Y - p0.Y)))
                    : new PdfNormalizedRect(Math.Clamp(p0.X, 0.02, 0.78), Math.Clamp(p0.Y, 0.02, 0.94), 0.18, 0.032);
                LinkRectDragged?.Invoke(slot.PageIndex, rect);
            }
            else if (tool is AnnotationToolKind.Highlight or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough)
            {
                // Strictly text-snapped markup: ONLY apply to actual PDF text characters!
                if (dx >= 3 || dy >= 3)
                {
                    var sel = vm.Session.GetTextSelection(slot.PageIndex, p0.X, p0.Y, p1.X, p1.Y);
                    if (sel.LineRects.Count > 0)
                    {
                        var minX = sel.LineRects.Min(r => r.X);
                        var minY = sel.LineRects.Min(r => r.Y);
                        var maxX = sel.LineRects.Max(r => r.X + r.Width);
                        var maxY = sel.LineRects.Max(r => r.Y + r.Height);

                        vm.AnnotationsStore.Add(new AnnotationItem
                        {
                            PageIndex = slot.PageIndex,
                            Kind = tool,
                            Bounds = new PdfNormalizedRect(minX, minY, Math.Max(0.005, maxX - minX), Math.Max(0.005, maxY - minY)),
                            ColorArgb = vm.ActiveAnnotationColorArgb,
                            StrokeWidth = vm.ActiveStrokeWidth,
                            Opacity = vm.ActiveAnnotationOpacity,
                            Text = sel.SelectedText,
                            TextRects = [.. sel.LineRects]
                        });
                    }
                }
            }
            else if (dx >= 4 || dy >= 4)
            {
                var x = Math.Min(p0.X, p1.X);
                var y = Math.Min(p0.Y, p1.Y);
                var w = Math.Max(0.008, Math.Abs(p1.X - p0.X));
                var h = Math.Max(0.008, Math.Abs(p1.Y - p0.Y));

                var item = new AnnotationItem
                {
                    PageIndex = slot.PageIndex,
                    Kind = tool,
                    Bounds = new PdfNormalizedRect(x, y, w, h),
                    ColorArgb = tool == AnnotationToolKind.Redact ? 0xFF000000 : vm.ActiveAnnotationColorArgb,
                    StrokeWidth = vm.ActiveStrokeWidth,
                    Opacity = tool == AnnotationToolKind.Redact ? 1.0 : vm.ActiveAnnotationOpacity
                };

                if (tool is AnnotationToolKind.Line or AnnotationToolKind.Arrow)
                {
                    item.Strokes.Add([new NormalizedPoint(p0.X, p0.Y), new NormalizedPoint(p1.X, p1.Y)]);
                }

                vm.AnnotationsStore.Add(item);
            }
        }

        slot.Preview.Children.Clear();
        e.Handled = true;
    }

    private void UpdateShapePreview(PageSlot slot, AnnotationToolKind tool, Point start, Point end)
    {
        var vm = _viewModel;
        if (vm is null) return;

        slot.Preview.Children.Clear();
        var x = Math.Min(start.X, end.X);
        var y = Math.Min(start.Y, end.Y);
        var w = Math.Max(4, Math.Abs(end.X - start.X));
        var h = Math.Max(4, Math.Abs(end.Y - start.Y));

        if (tool is AnnotationToolKind.Highlight or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough)
        {
            // Live preview snapped strictly to PDF text characters under the drag!
            var p0 = ToUnrotatedNormalized(start.X / slot.LogicalWidth, start.Y / slot.LogicalHeight, vm.RotationSteps);
            var p1 = ToUnrotatedNormalized(end.X / slot.LogicalWidth, end.Y / slot.LogicalHeight, vm.RotationSteps);
            var sel = vm.Session.GetTextSelection(slot.PageIndex, p0.X, p0.Y, p1.X, p1.Y);

            foreach (var raw in sel.LineRects)
            {
                var tr = TransformRect(raw, vm.RotationSteps);
                var lx = tr.X * slot.LogicalWidth;
                var ly = tr.Y * slot.LogicalHeight;
                var lw = Math.Max(3, tr.Width * slot.LogicalWidth);
                var lh = Math.Max(6, tr.Height * slot.LogicalHeight);

                if (tool == AnnotationToolKind.Highlight)
                {
                    var rect = new Rectangle
                    {
                        Width = lw,
                        Height = lh,
                        Fill = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, Math.Clamp(vm.ActiveAnnotationOpacity * 0.36, 0.14, 0.55))),
                        RadiusX = 1.5,
                        RadiusY = 1.5
                    };
                    Canvas.SetLeft(rect, lx);
                    Canvas.SetTop(rect, ly);
                    slot.Preview.Children.Add(rect);
                }
                else
                {
                    var lineY = tool == AnnotationToolKind.Underline ? ly + lh : ly + lh * 0.52;
                    var line = new Line
                    {
                        X1 = lx,
                        Y1 = lineY,
                        X2 = lx + lw,
                        Y2 = lineY,
                        Stroke = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, vm.ActiveAnnotationOpacity)),
                        StrokeThickness = Math.Max(1.6, vm.ActiveStrokeWidth * 0.65),
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round
                    };
                    slot.Preview.Children.Add(line);
                }
            }
            return;
        }
        else if (tool == AnnotationToolKind.AreaHighlight)
        {
            var rect = new Rectangle
            {
                Width = w,
                Height = h,
                Fill = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, Math.Clamp(vm.ActiveAnnotationOpacity * 0.30, 0.12, 0.55))),
                Stroke = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, 0.9)),
                StrokeThickness = 1.2
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            _activeShapePreview = rect;
            slot.Preview.Children.Add(rect);
        }
        else if (tool == AnnotationToolKind.Redact)
        {
            var rect = new Rectangle
            {
                Width = w,
                Height = h,
                Fill = new SolidColorBrush(Color.FromArgb(200, 12, 12, 14)),
                Stroke = new SolidColorBrush(Color.FromArgb(240, 217, 48, 37)),
                StrokeThickness = 1.5
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            _activeShapePreview = rect;
            slot.Preview.Children.Add(rect);
        }
        else if (tool is AnnotationToolKind.Image or AnnotationToolKind.Link)
        {
            var rect = new Rectangle
            {
                Width = w,
                Height = h,
                Fill = new SolidColorBrush(Color.FromArgb(40, 0, 120, 212)),
                Stroke = new SolidColorBrush(Color.FromArgb(220, 0, 120, 212)),
                StrokeThickness = 1.5,
                StrokeDashArray = [4, 2]
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            _activeShapePreview = rect;
            slot.Preview.Children.Add(rect);
        }
        else if (tool is AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough)
        {
            var lineY = tool == AnnotationToolKind.Underline ? y + Math.Max(14, h) : y + Math.Max(14, h) * 0.5;
            var line = new Line
            {
                X1 = x,
                Y1 = lineY,
                X2 = x + w,
                Y2 = lineY,
                Stroke = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, vm.ActiveAnnotationOpacity)),
                StrokeThickness = Math.Max(2.0, vm.ActiveStrokeWidth * 0.8),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            _activeShapePreview = line;
            slot.Preview.Children.Add(line);
        }
        else if (tool == AnnotationToolKind.Rectangle)
        {
            var rect = new Rectangle
            {
                Width = w,
                Height = h,
                Stroke = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, vm.ActiveAnnotationOpacity)),
                StrokeThickness = Math.Max(1.2, vm.ActiveStrokeWidth)
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            _activeShapePreview = rect;
            slot.Preview.Children.Add(rect);
        }
        else if (tool == AnnotationToolKind.Ellipse)
        {
            var el = new Ellipse
            {
                Width = w,
                Height = h,
                Stroke = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, vm.ActiveAnnotationOpacity)),
                StrokeThickness = Math.Max(1.2, vm.ActiveStrokeWidth)
            };
            Canvas.SetLeft(el, x);
            Canvas.SetTop(el, y);
            _activeShapePreview = el;
            slot.Preview.Children.Add(el);
        }
        else if (tool is AnnotationToolKind.Line or AnnotationToolKind.Arrow)
        {
            var line = new Line
            {
                X1 = start.X,
                Y1 = start.Y,
                X2 = end.X,
                Y2 = end.Y,
                Stroke = new SolidColorBrush(FromArgb(vm.ActiveAnnotationColorArgb, vm.ActiveAnnotationOpacity)),
                StrokeThickness = Math.Max(1.5, vm.ActiveStrokeWidth),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            _activeShapePreview = line;
            slot.Preview.Children.Add(line);
        }
    }

    private void ShowEraserBrushPreview(PageSlot slot, Point localPos)
    {
        var vm = _viewModel;
        if (vm is null || vm.ActiveEraserMode != EraserMode.Brush)
        {
            slot.Preview.Children.Clear();
            return;
        }

        var size = Math.Clamp(vm.ActiveEraserBrushSize, AnnotationLimits.MinEraserBrushSize, AnnotationLimits.MaxEraserBrushSize);
        var ellipse = new Ellipse
        {
            Width = size,
            Height = size,
            Stroke = new SolidColorBrush(Color.FromArgb(200, 120, 120, 128)),
            StrokeThickness = 1.5,
            Fill = new SolidColorBrush(Color.FromArgb(40, 200, 200, 210)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(ellipse, localPos.X - size * 0.5);
        Canvas.SetTop(ellipse, localPos.Y - size * 0.5);
        slot.Preview.Children.Clear();
        slot.Preview.Children.Add(ellipse);
    }

    private void TryEraseAt(PageSlot slot, double normX, double normY, bool isTouch = false)
    {
        var vm = _viewModel;
        if (vm is null) return;

        var isBrushMode = vm.ActiveEraserMode == EraserMode.Brush;
        var brushDiameterPx = Math.Clamp(vm.ActiveEraserBrushSize, AnnotationLimits.MinEraserBrushSize, AnnotationLimits.MaxEraserBrushSize);
        var radiusNormX = isBrushMode
            ? (brushDiameterPx * 0.5) / Math.Max(1.0, slot.LogicalWidth)
            : (isTouch ? 0.022 : 0.014);
        var radiusNormY = isBrushMode
            ? (brushDiameterPx * 0.5) / Math.Max(1.0, slot.LogicalHeight)
            : (isTouch ? 0.022 : 0.014);

        var pageItems = vm.AnnotationsStore.GetForPage(slot.PageIndex);
        for (var i = pageItems.Count - 1; i >= 0; i--)
        {
            var item = pageItems[i];
            var b = item.Bounds;
            if (normX < b.X - radiusNormX || normX > b.X + b.Width + radiusNormX ||
                normY < b.Y - radiusNormY || normY > b.Y + b.Height + radiusNormY)
            {
                continue;
            }

            if (item.Kind is AnnotationToolKind.Ink or AnnotationToolKind.Signature && item.Strokes.Count > 0)
            {
                if (isBrushMode)
                {
                    if (TryEraseStrokesWithBrush(vm, item, normX, normY, radiusNormX, radiusNormY))
                        continue;
                }
                else
                {
                    if (IsPointNearAnyStroke(item, normX, normY, radiusNormX, radiusNormY))
                    {
                        vm.AnnotationsStore.RemoveById(item.Id);
                        return;
                    }
                    continue;
                }
            }
            else
            {
                vm.AnnotationsStore.RemoveById(item.Id);
                return;
            }
        }

        // Also allow erasing/unpinning embedded paperclip pins with the Eraser tool
        var hitPin = HitTestEmbeddedAttachmentPin(vm, slot.PageIndex, normX, normY);
        if (hitPin is not null)
        {
            _isErasing = false;
            AttachmentPinDeleteRequested?.Invoke(ExtractAttachmentFileName(hitPin));
        }
    }

    private static bool IsPointNearAnyStroke(AnnotationItem item, double nx, double ny, double rx, double ry)
    {
        var invRx = 1.0 / Math.Max(0.0001, rx);
        var invRy = 1.0 / Math.Max(0.0001, ry);
        foreach (var stroke in item.Strokes)
        {
            if (stroke.Count == 1)
            {
                var dx = (stroke[0].X - nx) * invRx;
                var dy = (stroke[0].Y - ny) * invRy;
                if (dx * dx + dy * dy <= 1.0) return true;
                continue;
            }
            for (var s = 0; s < stroke.Count - 1; s++)
            {
                var ax = (stroke[s].X - nx) * invRx;
                var ay = (stroke[s].Y - ny) * invRy;
                var bx = (stroke[s + 1].X - nx) * invRx;
                var by = (stroke[s + 1].Y - ny) * invRy;
                if (PointToSegmentDistSq(0, 0, ax, ay, bx, by) <= 1.0)
                    return true;
            }
        }
        return false;
    }

    private static bool TryEraseStrokesWithBrush(
        DocumentTabViewModel vm,
        AnnotationItem item,
        double nx,
        double ny,
        double rx,
        double ry)
    {
        var invRx = 1.0 / Math.Max(0.0001, rx);
        var invRy = 1.0 / Math.Max(0.0001, ry);
        var changed = false;
        var newStrokes = new List<List<NormalizedPoint>>();

        foreach (var stroke in item.Strokes)
        {
            var current = new List<NormalizedPoint>();
            foreach (var pt in stroke)
            {
                var dx = (pt.X - nx) * invRx;
                var dy = (pt.Y - ny) * invRy;
                var inside = (dx * dx + dy * dy) <= 1.0;
                if (inside)
                {
                    changed = true;
                    if (current.Count >= 2)
                        newStrokes.Add(current);
                    current = [];
                }
                else
                {
                    current.Add(pt);
                }
            }
            if (current.Count >= 2)
                newStrokes.Add(current);
            else if (current.Count == 1 && stroke.Count == 1)
                newStrokes.Add(current);
        }

        if (!changed) return false;

        if (newStrokes.Count == 0)
        {
            vm.AnnotationsStore.RemoveById(item.Id);
            return true;
        }

        var before = AnnotationStore.CaptureSnapshot(item);
        item.Strokes.Clear();
        item.Strokes.AddRange(newStrokes);

        var minX = double.MaxValue;
        var minY = double.MaxValue;
        var maxX = double.MinValue;
        var maxY = double.MinValue;
        foreach (var st in item.Strokes)
        {
            foreach (var p in st)
            {
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
        }
        item.Bounds = new PdfNormalizedRect(minX, minY, Math.Max(0.005, maxX - minX), Math.Max(0.005, maxY - minY));
        vm.AnnotationsStore.RecordMutation(item, before, "Erase brush");
        return true;
    }

    private static double PointToSegmentDistSq(double px, double py, double ax, double ay, double bx, double by)
    {
        var abx = bx - ax;
        var aby = by - ay;
        var lenSq = abx * abx + aby * aby;
        if (lenSq < 1e-12)
        {
            var dx = px - ax;
            var dy = py - ay;
            return dx * dx + dy * dy;
        }
        var t = Math.Clamp(((px - ax) * abx + (py - ay) * aby) / lenSq, 0.0, 1.0);
        var projX = ax + t * abx;
        var projY = ay + t * aby;
        var ddx = px - projX;
        var ddy = py - projY;
        return ddx * ddx + ddy * ddy;
    }

    private void ResetDrawingState()
    {
        if (_drawingSlot is not null)
            _drawingSlot.Preview.Children.Clear();
        _drawingSlot = null;
        _activePointerId = null;
        _activeInkStroke = null;
        _activeInkPolyline = null;
        _activeShapePreview = null;
        _isErasing = false;
        _touchEraseBatchActive = false;
        _manipulatingItem = null;
        _resizeCorner = -1;
        _origStrokes = null;
        _origSnapshot = null;
        _manipulatedMoved = false;
        _manipulatingSkipTouchSlop = false;
        _draggingPinFileName = null;
        _draggingPinMoved = false;
        _draggingPinPreview = null;
        HideRotationBadge();
        UnlockTouchDragScroll();
    }

    private static bool IsEmbeddedAttachment(PdfAnnotationSummary annot) =>
        annot.AnnotIndex >= 0 &&
        (string.Equals(annot.Subtype, "Attachment", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(annot.Subtype, "FileAttachment", StringComparison.OrdinalIgnoreCase) ||
         annot.Contents.StartsWith("Attached file:", StringComparison.OrdinalIgnoreCase));

    private static string ExtractAttachmentFileName(PdfAnnotationSummary annot)
    {
        const string prefix = "Attached file:";
        var raw = annot.Contents ?? string.Empty;
        return raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? raw[prefix.Length..].Trim()
            : raw.Trim();
    }

    private static PdfAnnotationSummary? HitTestEmbeddedAttachmentPin(DocumentTabViewModel vm, int pageIndex, double normX, double normY)
    {
        for (var i = vm.Annotations.Count - 1; i >= 0; i--)
        {
            var annot = vm.Annotations[i];
            if (annot.PageIndex != pageIndex || !IsEmbeddedAttachment(annot)) continue;
            var b = annot.Rect;
            var w = Math.Max(0.036, b.Width);
            var h = Math.Max(0.036, b.Height);
            if (normX >= b.X - 0.015 && normX <= b.X + w + 0.015 &&
                normY >= b.Y - 0.015 && normY <= b.Y + h + 0.015)
            {
                return annot;
            }
        }
        return null;
    }

    private static Border CreatePaperclipPinVisual(string tooltip)
    {
        var clipPin = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = new SolidColorBrush(Color.FromArgb(245, 232, 243, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0, 120, 212)),
            BorderThickness = new Thickness(1.5),
            IsHitTestVisible = false,
            Child = new FontIcon
            {
                Glyph = "\uE723",
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 96, 178)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        ToolTipService.SetToolTip(clipPin, tooltip);
        return clipPin;
    }

    private static bool IsMovableKind(AnnotationToolKind kind) =>
        kind is not (AnnotationToolKind.Highlight or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough);

    private static bool IsResizableKind(AnnotationToolKind kind) =>
        kind is not (AnnotationToolKind.Highlight or AnnotationToolKind.Underline or AnnotationToolKind.Strikethrough
            or AnnotationToolKind.StickyNote or AnnotationToolKind.FileAttachment);

    private void BeginManipulateElement(
        PageSlot slot,
        AnnotationItem item,
        int resizeCorner,
        NormalizedPoint startNorm,
        Point startLocal,
        Pointer pointer,
        UIElement? originalSource = null,
        bool skipTouchSlop = false)
    {
        _drawingSlot = slot;
        _activePointerId = pointer.PointerId;
        _activePointerDeviceType = pointer.PointerDeviceType;
        _manipulatingItem = item;
        _resizeCorner = resizeCorner;
        _origBounds = item.Bounds;
        _origFontSize = item.FontSize;
        _origRotationDegrees = item.RotationDegrees;
        _origSnapshot = AnnotationStore.CaptureSnapshot(item);
        _dragStartNorm = startNorm;
        _manipulatingTouchStartLocal = startLocal;
        _manipulatingSkipTouchSlop = skipTouchSlop;
        _manipulatedMoved = false;
        _origStrokes = item.Strokes.Count > 0
            ? item.Strokes.Select(s => new List<NormalizedPoint>(s)).ToList()
            : null;
        if (pointer.PointerDeviceType == PointerDeviceType.Touch)
            LockTouchDragScroll();
        originalSource?.CancelDirectManipulations();
        slot.Grid.CancelDirectManipulations();
        slot.Grid.CapturePointer(pointer);
    }

    private void BeginRotateElement(PageSlot slot, AnnotationItem item, Point localPos, Pointer pointer, UIElement? originalSource = null)
    {
        var vm = _viewModel;
        if (vm is null) return;

        var tr = TransformRect(item.Bounds, vm.RotationSteps);
        var cx = (tr.X + tr.Width * 0.5) * slot.LogicalWidth;
        var cy = (tr.Y + tr.Height * 0.5) * slot.LogicalHeight;

        _drawingSlot = slot;
        _activePointerId = pointer.PointerId;
        _activePointerDeviceType = pointer.PointerDeviceType;
        _manipulatingItem = item;
        _resizeCorner = -2;
        _origBounds = item.Bounds;
        _origFontSize = item.FontSize;
        _origRotationDegrees = item.RotationDegrees;
        _rotateStartAngleDeg = Math.Atan2(localPos.Y - cy, localPos.X - cx) * 180.0 / Math.PI;
        _origSnapshot = AnnotationStore.CaptureSnapshot(item);
        _origStrokes = item.Strokes.Count > 0
            ? item.Strokes.Select(s => new List<NormalizedPoint>(s)).ToList()
            : null;
        _manipulatingTouchStartLocal = localPos;
        _manipulatingSkipTouchSlop = true;
        _manipulatedMoved = false;
        if (pointer.PointerDeviceType == PointerDeviceType.Touch)
            LockTouchDragScroll();
        originalSource?.CancelDirectManipulations();
        slot.Grid.CancelDirectManipulations();
        slot.Grid.CapturePointer(pointer);
        ShowRotationBadge(slot, localPos, item.RotationDegrees);
    }

    private void ShowRotationBadge(PageSlot slot, Point slotPos, double degrees)
    {
        var rootPos = slot.Grid.TransformToVisual(RootGrid).TransformPoint(slotPos);
        RotationBadgeText.Text = $"{Math.Round(degrees):0}°";
        RotationBadge.Margin = new Thickness(
            Math.Clamp(rootPos.X + 16, 8, Math.Max(8, RootGrid.ActualWidth - 56)),
            Math.Clamp(rootPos.Y - 32, 8, Math.Max(8, RootGrid.ActualHeight - 32)),
            0, 0);
        RotationBadge.Visibility = Visibility.Visible;
    }

    private void HideRotationBadge()
    {
        RotationBadge.Visibility = Visibility.Collapsed;
    }

    private static AnnotationItem? HitTestAnnotationAt(DocumentTabViewModel vm, int pageIndex, double nx, double ny, bool isTouch = false)
    {
        var pad = isTouch ? 0.024 : 0.012;
        var textPad = isTouch ? 0.012 : 0.005;
        var items = vm.AnnotationsStore.GetForPage(pageIndex);
        for (var i = items.Count - 1; i >= 0; i--)
        {
            var item = items[i];
            if (item.TextRects.Count > 0)
            {
                foreach (var tr in item.TextRects)
                {
                    if (nx >= tr.X - textPad && nx <= tr.X + tr.Width + textPad &&
                        ny >= tr.Y - textPad && ny <= tr.Y + tr.Height + textPad)
                        return item;
                }
            }

            var b = item.Bounds;
            var hitW = Math.Max(0.032, b.Width);
            var hitH = Math.Max(0.026, b.Height);
            var (tx, ty) = Math.Abs(item.RotationDegrees) > 0.05 && AnnotationRotationMath.IsRotatableKind(item.Kind)
                ? AnnotationRotationMath.RotatePoint(nx, ny, b.X + hitW * 0.5, b.Y + hitH * 0.5, -item.RotationDegrees)
                : (nx, ny);

            if (tx >= b.X - pad && tx <= b.X + hitW + pad &&
                ty >= b.Y - pad && ty <= b.Y + hitH + pad)
            {
                return item;
            }
        }
        return null;
    }

    private static bool HitTestRotationHandle(PageSlot slot, AnnotationItem item, Point localPos, int rotationSteps, bool isTouch = false, double zoomFactor = 1.0)
    {
        var tr = TransformRect(item.Bounds, rotationSteps);
        var w = Math.Max(14, tr.Width * slot.LogicalWidth);
        var h = Math.Max(14, tr.Height * slot.LogicalHeight);
        var left = tr.X * slot.LogicalWidth;
        var top = tr.Y * slot.LogicalHeight;
        var cx = left + w * 0.5;
        var cy = top + h * 0.5;
        var metrics = TouchPinchArbitration.ComputeAdornerTouchMetrics(zoomFactor, isTouch);
        var (hx, hy) = AnnotationRotationMath.RotatePoint(cx, top - metrics.StemLen, cx, cy, item.RotationDegrees);

        var dx = localPos.X - hx;
        var dy = localPos.Y - hy;
        return dx * dx + dy * dy <= metrics.RotHitRadius * metrics.RotHitRadius;
    }

    private static int HitTestResizeHandle(PageSlot slot, AnnotationItem item, Point localPos, int rotationSteps, bool isTouch = false, double zoomFactor = 1.0)
    {
        var tr = TransformRect(item.Bounds, rotationSteps);
        var w = Math.Max(14, tr.Width * slot.LogicalWidth);
        var h = Math.Max(14, tr.Height * slot.LogicalHeight);
        var left = tr.X * slot.LogicalWidth;
        var top = tr.Y * slot.LogicalHeight;
        var right = left + w;
        var bottom = top + h;
        var cx = left + w * 0.5;
        var cy = top + h * 0.5;

        var (lx, ly) = Math.Abs(item.RotationDegrees) > 0.05 && AnnotationRotationMath.IsRotatableKind(item.Kind)
            ? AnnotationRotationMath.RotatePoint(localPos.X, localPos.Y, cx, cy, -item.RotationDegrees)
            : (localPos.X, localPos.Y);

        Point[] corners =
        [
            new Point(left, top),
            new Point(right, top),
            new Point(left, bottom),
            new Point(right, bottom)
        ];

        var metrics = TouchPinchArbitration.ComputeAdornerTouchMetrics(zoomFactor, isTouch);
        var radiusSq = metrics.HandleHitRadius * metrics.HandleHitRadius;
        for (var i = 0; i < corners.Length; i++)
        {
            var dx = lx - corners[i].X;
            var dy = ly - corners[i].Y;
            if (dx * dx + dy * dy <= radiusSq)
                return i;
        }
        return -1;
    }

    private static PdfNormalizedRect ComputeResizedRect(PdfNormalizedRect orig, int corner, NormalizedPoint cur, double rotationDegrees = 0.0)
    {
        var cx = orig.X + orig.Width * 0.5;
        var cy = orig.Y + orig.Height * 0.5;
        var (curX, curY) = Math.Abs(rotationDegrees) > 0.05
            ? AnnotationRotationMath.RotatePoint(cur.X, cur.Y, cx, cy, -rotationDegrees)
            : (cur.X, cur.Y);

        var left = orig.X;
        var top = orig.Y;
        var right = orig.X + orig.Width;
        var bottom = orig.Y + orig.Height;
        const double minW = 0.022;
        const double minH = 0.018;

        switch (corner)
        {
            case 0: // NW
                left = Math.Clamp(curX, 0.005, right - minW);
                top = Math.Clamp(curY, 0.005, bottom - minH);
                break;
            case 1: // NE
                right = Math.Clamp(curX, left + minW, 0.995);
                top = Math.Clamp(curY, 0.005, bottom - minH);
                break;
            case 2: // SW
                left = Math.Clamp(curX, 0.005, right - minW);
                bottom = Math.Clamp(curY, top + minH, 0.995);
                break;
            case 3: // SE
                right = Math.Clamp(curX, left + minW, 0.995);
                bottom = Math.Clamp(curY, top + minH, 0.995);
                break;
        }

        return new PdfNormalizedRect(left, top, Math.Max(minW, right - left), Math.Max(minH, bottom - top));
    }

    private static void ResizeTextAnnotationAnchored(
        PageSlot slot,
        DocumentTabViewModel vm,
        AnnotationItem item,
        PdfNormalizedRect origBounds,
        double origFontSize,
        double origRotationDegrees,
        int corner,
        NormalizedPoint norm)
    {
        var scale = AnnotationResizeMath.ComputeAnchoredTextScale(origBounds, corner, norm, origRotationDegrees);
        var minFs = Math.Min(AnnotationLimits.SliderMinFontSize, origFontSize);
        var maxFs = Math.Max(AnnotationLimits.SliderMaxFontSize, origFontSize);
        var desiredFontSize = Math.Clamp(origFontSize * scale, minFs, maxFs);

        var pageInfo = (uint)slot.PageIndex < (uint)vm.Session.Pages.Count ? vm.Session.Pages[slot.PageIndex] : null;
        var normRot = ((vm.RotationSteps % 4) + 4) % 4;
        var visualPageWidthPt = pageInfo is null
            ? 612.0
            : (normRot is 1 or 3 ? pageInfo.HeightPoints : pageInfo.WidthPoints);
        var ptToDip = slot.LogicalWidth / Math.Max(1.0, visualPageWidthPt);

        double maxMeasureW;
        if (normRot == 0)
        {
            var availNormW = (corner is 0 or 2)
                ? Math.Max(0.06, (origBounds.X + origBounds.Width) - 0.004)
                : Math.Max(0.06, 0.996 - origBounds.X);
            maxMeasureW = Math.Max(40.0, availNormW * slot.LogicalWidth - 4.0);
        }
        else
        {
            maxMeasureW = Math.Max(40.0, slot.LogicalWidth * 0.94);
        }

        // Allow shrinking even if the original box started closer to the page border than the default 0.004 margin.
        var (origMinX, origMinY, origAabbW, origAabbH) = AnnotationRotationMath.ComputeRotatedAabb(
            origBounds.X, origBounds.Y, origBounds.Width, origBounds.Height, origRotationDegrees);
        var minXLimit = Math.Min(0.004, origMinX);
        var minYLimit = Math.Min(0.004, origMinY);
        var maxXLimit = Math.Max(0.996, origMinX + origAabbW);
        var maxYLimit = Math.Max(0.996, origMinY + origAabbH);

        bool TryComputeForFont(double candidateFs, out PdfNormalizedRect rect)
        {
            var (mw, mh) = MeasureTextAnnotationNormalizedSize(slot, item, candidateFs, maxMeasureW, ptToDip, vm.RotationSteps);
            rect = AnnotationResizeMath.ComputeAnchoredRect(origBounds, corner, mw, mh, origRotationDegrees);
            var (rx, ry, rw, rh) = AnnotationRotationMath.ComputeRotatedAabb(rect.X, rect.Y, rect.Width, rect.Height, origRotationDegrees);
            return rx >= minXLimit && ry >= minYLimit && (rx + rw) <= maxXLimit && (ry + rh) <= maxYLimit;
        }

        if (TryComputeForFont(desiredFontSize, out var fittedRect))
        {
            item.FontSize = desiredFontSize;
            item.Bounds = fittedRect;
            return;
        }

        // Binary-search the largest font size that fits within page boundaries while keeping the opposite corner strictly anchored.
        var lo = minFs;
        var hi = desiredFontSize;
        var bestFs = lo;
        TryComputeForFont(lo, out var bestRect);
        if (desiredFontSize > lo)
        {
            for (var iter = 0; iter < 9; iter++)
            {
                var mid = (lo + hi) * 0.5;
                if (TryComputeForFont(mid, out var midRect))
                {
                    bestFs = mid;
                    bestRect = midRect;
                    lo = mid;
                }
                else
                {
                    hi = mid;
                }
            }
        }

        item.FontSize = bestFs;
        item.Bounds = bestRect;
    }

    private static (double NormWidth, double NormHeight) MeasureTextAnnotationNormalizedSize(
        PageSlot slot,
        AnnotationItem item,
        double fontSize,
        double maxWidthDip,
        double ptToDip,
        int rotationSteps)
    {
        var clampedFs = Math.Clamp(fontSize, AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize);
        Size desired;
        if (item.Kind == AnnotationToolKind.TextBox)
        {
            var padX = 4.5 * ptToDip;
            var padY = 3.0 * ptToDip;
            var tb = new TextBlock
            {
                Text = item.Text,
                FontFamily = new FontFamily("Arial"),
                FontSize = clampedFs * ptToDip,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = maxWidthDip
            };
            var box = new Border
            {
                BorderThickness = new Thickness(Math.Max(0.75, 1.0 * ptToDip)),
                Padding = new Thickness(padX, padY, padX, padY),
                Child = tb
            };
            box.Measure(new Size(maxWidthDip + padX * 2.0 + 4.0, double.PositiveInfinity));
            desired = box.DesiredSize;
        }
        else
        {
            var text = item.Kind == AnnotationToolKind.Link ? (item.LinkDisplayText ?? string.Empty) : item.Text;
            var tb = new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Arial"),
                FontSize = clampedFs * ptToDip,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = maxWidthDip
            };
            tb.Measure(new Size(maxWidthDip, double.PositiveInfinity));
            desired = tb.DesiredSize;
        }

        if (desired.Width <= 1 || desired.Height <= 1 || slot.LogicalWidth <= 10 || slot.LogicalHeight <= 10)
            return (item.Bounds.Width, item.Bounds.Height);

        var normRot = ((rotationSteps % 4) + 4) % 4;
        var nw = Math.Clamp((desired.Width + 4.0) / slot.LogicalWidth, 0.015, 0.96);
        var nh = Math.Clamp((desired.Height + 2.0) / slot.LogicalHeight, 0.014, 0.92);
        if (normRot is 1 or 3)
            (nw, nh) = (nh, nw);
        return (nw, nh);
    }

    private void ClearAllSlots()
    {
        _pendingZoom = null;
        _hasLastValidView = false;
        _lastZoomActivityTicks = 0;
        UnlockTouchDragScroll();
        ClearAllTouchContactsAfterPopup();
        ResetDrawingState();
        foreach (var slot in _slots)
        {
            slot.Image.Source = null;
            slot.CancelPendingRenders();
            slot.RegionSurface.ClearTiles();
            slot.LastRegionRect = default;
            slot.LastRegionFullWidthPx = 0;
            slot.LastHighlightsVersion = -1;
            slot.Highlights.Children.Clear();
            slot.Interactive.Children.Clear();
            slot.Preview.Children.Clear();
        }
        _slots.Clear();
        _slotAxisIntervals = [];
        _lastScrollFirstVisible = -1;
        _lastScrollLastVisible = -1;
        PagesHost.Children.Clear();
    }

    private void ViewportScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_viewModel is null || _slots.Count == 0 || _viewModel.LayoutMode == PageLayoutMode.Reflow) return;

        var rawZoom = ViewportScroll.ZoomFactor;
        var clampedZoom = ClampZoom(rawZoom);
        var isOutOfZoomBounds = IsZoomOutOfBounds(rawZoom);
        if (Math.Abs(_viewModel.ZoomFactor - clampedZoom) > 0.002f)
            _viewModel.ZoomFactor = clampedZoom;

        // Guard against DirectManipulation rubber-band over-zoom past [0.25, 5.0]:
        // cancel DirectManipulation immediately (even while IsIntermediate) and clamp back
        // to the anchored valid view so the last page never shrinks/jumps out of view past 25%
        // and over-zoom past 500% never triggers redundant high-res re-renders.
        if (isOutOfZoomBounds)
        {
            _pendingZoom = null;
            var nowTicks = Environment.TickCount64;
            _lastZoomActivityTicks = nowTicks;
            if (!_clampingOutOfBoundsZoom && (!e.IsIntermediate || (nowTicks - _lastOutOfBoundsClampTicks) >= 16))
            {
                _clampingOutOfBoundsZoom = true;
                _lastOutOfBoundsClampTicks = nowTicks;
                try
                {
                    ViewportScroll.CancelDirectManipulations();
                    var vw = ViewportScroll.ViewportWidth;
                    var vh = ViewportScroll.ViewportHeight;
                    var (unscaledW, unscaledH) = GetUnscaledContentSize();
                    var isVertical = _viewModel.IsVerticalScrolling;
                    double safeH, safeV;
                    if (_hasLastValidView && vw > 1.0 && vh > 1.0)
                    {
                        (safeH, safeV, _) = PageLuminanceGrid.ComputeZoomAnchor(
                            _lastValidH,
                            _lastValidV,
                            _lastValidZoom,
                            clampedZoom,
                            vw,
                            vh,
                            unscaledW,
                            unscaledH,
                            vw * 0.5,
                            vh * 0.5,
                            isHorizontallyCentered: isVertical,
                            isVerticallyCentered: !isVertical);
                    }
                    else
                    {
                        var maxH = Math.Max(0.0, unscaledW * clampedZoom - vw);
                        var maxV = Math.Max(0.0, unscaledH * clampedZoom - vh);
                        safeH = PageLuminanceGrid.ClampScrollOffset(ViewportScroll.HorizontalOffset, maxH);
                        safeV = PageLuminanceGrid.ClampScrollOffset(ViewportScroll.VerticalOffset, maxV);
                    }
                    ViewportScroll.ChangeView(safeH, safeV, clampedZoom, disableAnimation: true);
                }
                finally
                {
                    _clampingOutOfBoundsZoom = false;
                }
            }
            return;
        }

        var now = Environment.TickCount64;
        var zoomMovedThisEvent = Math.Abs(clampedZoom - _lastViewChangedZoom) > PendingZoomMatchEpsilon;
        _lastViewChangedZoom = clampedZoom;
        if (zoomMovedThisEvent)
            _lastZoomActivityTicks = now;

        var suppressPageIndicator = false;
        var pending = GetFreshPendingZoom();
        if (pending is not null)
        {
            if (_isTwoFingerGesture)
            {
                if (Math.Abs(clampedZoom - pending.TargetZoom) >= PendingZoomMatchEpsilon ||
                    Math.Abs(ViewportScroll.HorizontalOffset - pending.TargetH) > 4.0 ||
                    Math.Abs(ViewportScroll.VerticalOffset - pending.TargetV) > 4.0)
                {
                    suppressPageIndicator = true;
                }
            }
            else
            {
                var zoomMatches = Math.Abs(clampedZoom - pending.TargetZoom) < PendingZoomMatchEpsilon;
                if (zoomMatches)
                {
                    var vw = ViewportScroll.ViewportWidth;
                    var vh = ViewportScroll.ViewportHeight;
                    var (unscaledW, unscaledH) = GetUnscaledContentSize();
                    var (desiredH, desiredV) = PageLuminanceGrid.ContentPointToScrollOffsets(
                        pending.ContentX,
                        pending.ContentY,
                        clampedZoom,
                        vw,
                        vh,
                        unscaledW,
                        unscaledH,
                        pending.AnchorX,
                        pending.AnchorY,
                        pending.IsHorizontallyCentered,
                        pending.IsVerticallyCentered);

                    var errH = Math.Abs(ViewportScroll.HorizontalOffset - desiredH);
                    var errV = Math.Abs(ViewportScroll.VerticalOffset - desiredV);
                    if ((errH > 1.5 || errV > 1.5) && pending.CorrectionAttempts < 3)
                    {
                        pending.CorrectionAttempts++;
                        pending.TargetH = desiredH;
                        pending.TargetV = desiredV;
                        pending.TimestampTicks = now;
                        _lastZoomActivityTicks = now;
                        ViewportScroll.ChangeView(desiredH, desiredV, null, disableAnimation: true);
                        return;
                    }

                    if (!e.IsIntermediate)
                        _pendingZoom = null;
                    else if (errH > 1.5 || errV > 1.5)
                        suppressPageIndicator = true;
                }
                else if (!e.IsIntermediate && (now - pending.TimestampTicks) >= 120)
                {
                    if (pending.CorrectionAttempts < 2)
                    {
                        pending.CorrectionAttempts++;
                        pending.TimestampTicks = now;
                        _lastZoomActivityTicks = now;
                        ViewportScroll.ChangeView(pending.TargetH, pending.TargetV, pending.TargetZoom, disableAnimation: true);
                        return;
                    }
                    _pendingZoom = null;
                }
                else
                {
                    // ZoomFactor has not yet reached pending.TargetZoom; offsets are still
                    // transient so updating CurrentPageNumber here would glitch the nav pane.
                    suppressPageIndicator = true;
                }
            }
        }

        // Record the last known clean in-bounds view so rubber-band recovery (especially on the
        // last page at 25%) anchors cleanly back without pushing content out of view.
        if (!suppressPageIndicator && ViewportScroll.ViewportWidth > 1.0 && ViewportScroll.ViewportHeight > 1.0)
        {
            _lastValidZoom = clampedZoom;
            _lastValidH = ViewportScroll.HorizontalOffset;
            _lastValidV = ViewportScroll.VerticalOffset;
            _hasLastValidView = true;
        }

        // Defer CurrentPageNumber updates while actively zooming (DirectManipulation touchpad pinch,
        // rapid Ctrl+Wheel bursts, or 2-finger touch pinch); settle timers refresh it once zoom stops.
        var sinceZoomMs = now - _lastZoomActivityTicks;
        var isActivelyZooming =
            _isTwoFingerGesture ||
            _pendingZoom is not null ||
            zoomMovedThisEvent ||
            sinceZoomMs < 180 ||
            (e.IsIntermediate && sinceZoomMs < 260);

        if (!suppressPageIndicator && !isActivelyZooming)
            UpdateCurrentPageIndicator();
        UpdateOverlayScrollbars();

        var zoomChanged = Math.Abs(clampedZoom - _lastZoomRendered) > 0.06f;
        if (zoomChanged)
        {
            TextSelectionContextMenuDismissRequested?.Invoke();
            // Scale already-rendered bitmaps smoothly on the GPU during wheel/pinch bursts
            // and re-render crisp resolution only after zooming settles.
            _scrollSettleTimer.Stop();
            _regionSettleTimer.Stop();
            _zoomSettleTimer.Stop();
            _zoomSettleTimer.Start();
            return;
        }

        if (e.IsIntermediate)
        {
            TextSelectionContextMenuDismissRequested?.Invoke();
            // Xodo-style smooth scrolling: keep low-res previews only while scrolling
            // and defer high-res / clipped-region rasterization until scrolling stops.
            // Skip redundant refreshes when the visible page range has not changed.
            _regionSettleTimer.Stop();
            var (firstVis, lastVis) = GetVisiblePageRange();
            if (firstVis != _lastScrollFirstVisible || lastVis != _lastScrollLastVisible)
            {
                _lastScrollFirstVisible = firstVis;
                _lastScrollLastVisible = lastVis;
                _ = RefreshVisiblePagesAsync(forceRerender: false, allowHighRes: false);
            }
            _scrollSettleTimer.Stop();
            _scrollSettleTimer.Start();
            return;
        }

        var (settledFirst, settledLast) = GetVisiblePageRange();
        _lastScrollFirstVisible = settledFirst;
        _lastScrollLastVisible = settledLast;
        _ = RefreshVisiblePagesAsync(forceRerender: false, allowHighRes: false);
        RestoreTextSelectionContextMenuIfVisible();
        _scrollSettleTimer.Stop();
        _scrollSettleTimer.Start();
        if (clampedZoom > 1.25f)
        {
            _regionSettleTimer.Stop();
            _regionSettleTimer.Start();
        }
    }

    private void UpdateContentHostAlignment()
    {
        if (ViewportContentHost is null) return;
        var isVertical = _viewModel?.IsVerticalScrolling ?? true;
        var desiredH = isVertical ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        var desiredV = isVertical ? VerticalAlignment.Top : VerticalAlignment.Center;

        if (ViewportContentHost.HorizontalAlignment != desiredH)
            ViewportContentHost.HorizontalAlignment = desiredH;
        if (ViewportContentHost.VerticalAlignment != desiredV)
            ViewportContentHost.VerticalAlignment = desiredV;
        if (PagesHost.HorizontalAlignment != desiredH)
            PagesHost.HorizontalAlignment = desiredH;
        if (PagesHost.VerticalAlignment != desiredV)
            PagesHost.VerticalAlignment = desiredV;
    }

    private void ViewportScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_viewModel is null || _slots.Count == 0 || _viewModel.LayoutMode == PageLayoutMode.Reflow)
            return;

        UpdateOverlayScrollbars();

        if (_pendingInitialZoomPreference.HasValue)
        {
            TryApplyPendingInitialZoom();
            _ = RefreshVisiblePagesAsync(forceRerender: false);
            return;
        }

        if (e.NewSize.Width > 60 && !_applyingAutoShrink && !_isTwoFingerGesture)
        {
            ScheduleResizeAutoFit();
        }

        _ = RefreshVisiblePagesAsync(forceRerender: false);
    }

    private void ScheduleResizeAutoFit()
    {
        if (_resizeAutoFitDispatchPending)
            return;

        _resizeAutoFitDispatchPending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _resizeAutoFitDispatchPending = false;
            ApplyResizeAutoFitCore();
        });
    }

    private void ApplyResizeAutoFitCore()
    {
        if (_viewModel is null || _slots.Count == 0 || _viewModel.LayoutMode == PageLayoutMode.Reflow || !IsLoaded)
            return;
        if (_applyingAutoShrink || _isTwoFingerGesture || _pendingInitialZoomPreference.HasValue)
            return;

        var settledWidth = ViewportScroll.ViewportWidth > 40.0 ? ViewportScroll.ViewportWidth : ViewportScroll.ActualWidth;
        if (settledWidth <= 60.0)
            return;

        var previousWidth = _lastKnownViewportWidth;
        var isFirstFit = !_hasCompletedInitialFit;
        var widthChanged = Math.Abs(settledWidth - previousWidth) > 2.0;

        if (isFirstFit || widthChanged)
        {
            var currentIdx = Math.Clamp(_viewModel.CurrentPageNumber - 1, 0, _slots.Count - 1);
            var slot = _slots[currentIdx];
            var isSpread = _viewModel.LayoutMode is PageLayoutMode.Double or PageLayoutMode.Cover;
            var totalW = isSpread ? (slot.LogicalWidth * 2 + SpreadGap) : slot.LogicalWidth;
            var availableW = Math.Max(80.0, settledWidth - 48.0);
            var fitZoom = (float)Math.Clamp(availableW / Math.Max(100.0, totalW), MinZoom, MaxZoom);
            var currentZoom = GetEffectiveZoomFactor();

            var shrank = previousWidth > 1.0 && settledWidth < previousWidth - 2.0;
            var widened = previousWidth > 1.0 && settledWidth > previousWidth + 2.0;

            if ((isFirstFit || shrank) && totalW * currentZoom > availableW + 4.0)
            {
                // Shrink PDF smoothly beside the opened inspector, narrower window, or initial small window
                _preferredZoomBeforeShrink ??= currentZoom;
                _applyingAutoShrink = true;
                try
                {
                    SetZoom(fitZoom, preserveAutoFitBaseline: true);
                }
                finally
                {
                    _applyingAutoShrink = false;
                }
            }
            else if (widened && _preferredZoomBeforeShrink is float targetZoom)
            {
                // Expand PDF smoothly back toward user's preferred zoom when inspector closes or window widens
                var nextZoom = Math.Min(targetZoom, fitZoom);
                if (nextZoom > currentZoom + 0.01f)
                {
                    _applyingAutoShrink = true;
                    try
                    {
                        SetZoom(nextZoom, preserveAutoFitBaseline: true);
                    }
                    finally
                    {
                        _applyingAutoShrink = false;
                    }
                }
                if (nextZoom >= targetZoom - 0.01f)
                    _preferredZoomBeforeShrink = null;
            }
        }

        _hasCompletedInitialFit = true;
        _lastKnownViewportWidth = settledWidth;
        _ = RefreshVisiblePagesAsync(forceRerender: false);
    }

    private void ViewportScroll_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(e, _lastHandledWheelArgs)) return;

        var isCtrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) ||
                         InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.LeftControl).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) ||
                         InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.RightControl).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (!isCtrlDown && e.Handled) return;

        var pointerPoint = e.GetCurrentPoint(ViewportScroll);
        var props = pointerPoint.Properties;
        var delta = props.MouseWheelDelta;
        if (delta == 0) return;

        if (isCtrlDown)
        {
            if (e.Handled && (ReferenceEquals(sender, ViewportContentHost) || ReferenceEquals(sender, _viewportScrollTemplateRoot)))
                return;
            if (IsInsideInteractiveFormControl(e.OriginalSource as DependencyObject, ViewportScroll))
                return;

            var step = Math.Clamp(AppSettingsStore.Current.WheelZoomStep, 0.05f, 0.30f);
            var currentZoom = _viewModel?.LayoutMode == PageLayoutMode.Reflow
                ? ClampZoom(_viewModel.ZoomFactor)
                : GetEffectiveZoomFactor();
            if ((delta < 0 && currentZoom <= MinZoom + ZoomBoundaryEpsilon) ||
                (delta > 0 && currentZoom >= MaxZoom - ZoomBoundaryEpsilon))
            {
                _lastHandledWheelArgs = e;
                e.Handled = true;
                return;
            }

            var nextZoom = PageLuminanceGrid.ComputeWheelZoomTarget(currentZoom, delta, step, MinZoom, MaxZoom);
            if (Math.Abs(nextZoom - currentZoom) < ZoomNoOpEpsilon)
            {
                _lastHandledWheelArgs = e;
                e.Handled = true;
                return;
            }

            SetZoom(nextZoom, anchorPoint: pointerPoint.Position);
            _lastHandledWheelArgs = e;
            e.Handled = true;
            return;
        }

        _pendingZoom = null;
        _lastZoomActivityTicks = 0;

        var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        var isHorizontalWheel = props.IsHorizontalMouseWheel;
        var isShiftDown = shiftState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) ||
                          InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.LeftShift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) ||
                          InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.RightShift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (isHorizontalWheel || isShiftDown || _viewModel?.IsVerticalScrolling == false)
        {
            var scrollStep = isHorizontalWheel ? delta * 1.1 : -delta * 1.1;
            var nextH = PageLuminanceGrid.ClampScrollOffset(ViewportScroll.HorizontalOffset + scrollStep, ViewportScroll.ScrollableWidth);
            ViewportScroll.ChangeView(nextH, null, null, disableAnimation: true);
            _lastHandledWheelArgs = e;
            e.Handled = true;
        }
    }

    private void ViewportScroll_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_viewModel is null) return;
        if ((e.OriginalSource is Control && !ReferenceEquals(e.OriginalSource, ViewportScroll)) ||
            IsInsideInteractiveFormControl(e.OriginalSource as DependencyObject, ViewportScroll))
            return;

        // Clicking outside any page (gray viewport margin) with mouse, touchpad, or pen acts like Esc
        // and clears the active annotation highlight / text selection.
        if (e.Pointer.PointerDeviceType is PointerDeviceType.Mouse or PointerDeviceType.Pen)
        {
            var pt = e.GetCurrentPoint(ViewportScroll);
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
                return;

            if (_viewModel.SelectedAnnotation is not null)
                _viewModel.SelectedAnnotation = null;
            if (HasTextSelection)
                ClearTextSelection();

            if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
                return;
            if (_viewModel.ActiveAnnotationTool != AnnotationToolKind.None || _viewModel.IsCommentToolActive)
                return;

            _pendingZoom = null;
            _lastZoomActivityTicks = 0;
            _isPanning = true;
            _panStartPoint = pt.Position;
            _panStartH = ViewportScroll.HorizontalOffset;
            _panStartV = ViewportScroll.VerticalOffset;
            ViewportScroll.CapturePointer(e.Pointer);
        }
    }

    private void ViewportScroll_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPanning) return;
        var pt = e.GetCurrentPoint(ViewportScroll).Position;
        ViewportScroll.ChangeView(
            Math.Max(0, _panStartH - (pt.X - _panStartPoint.X)),
            Math.Max(0, _panStartV - (pt.Y - _panStartPoint.Y)),
            null,
            disableAnimation: true);
    }

    private void ViewportScroll_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_linkClickSlot is not null && _viewModel is not null && !_isTwoFingerGesture)
        {
            var endPos = e.GetCurrentPoint(ViewportScroll).Position;
            var dx = endPos.X - _linkClickScreenPos.X;
            var dy = endPos.Y - _linkClickScreenPos.Y;
            var slot = _linkClickSlot;
            var norm = _linkClickNorm;
            _linkClickSlot = null;

            var isTouch = e.Pointer.PointerDeviceType == PointerDeviceType.Touch;
            var tapThresholdSq = isTouch ? 144.0 : 25.0;
            if (dx * dx + dy * dy <= tapThresholdSq)
            {
                if (!TryActivateStickyNoteAt(_viewModel, slot.PageIndex, norm.X, norm.Y) &&
                    !TryActivateLinkAt(_viewModel, slot.PageIndex, norm.X, norm.Y) &&
                    isTouch && _viewModel.ActiveMode == AppWorkspaceMode.Read)
                {
                    var now = DateTimeOffset.UtcNow;
                    var dt = (now - _lastReadTapTime).TotalMilliseconds;
                    var ddx = endPos.X - _lastReadTapPos.X;
                    var ddy = endPos.Y - _lastReadTapPos.Y;
                    if (dt > 40 && dt < 360 && ddx * ddx + ddy * ddy < 1600.0)
                    {
                        _lastReadTapTime = default;
                        if (GetEffectiveZoomFactor() > 1.35f)
                            FitWidth();
                        else
                            SetZoom(2.0f, anchorPoint: endPos);
                    }
                    else
                    {
                        _lastReadTapTime = now;
                        _lastReadTapPos = endPos;
                    }
                }
            }
        }

        if (!_isPanning) return;
        _isPanning = false;
        ViewportScroll.ReleasePointerCapture(e.Pointer);
    }

    private bool TryActivateStickyNoteAt(DocumentTabViewModel vm, int pageIndex, double normX, double normY)
    {
        if (vm.HideAnnotations) return false;

        // 1. Check newly added in-memory Sticky Notes & File Attachments first
        var items = vm.AnnotationsStore.GetForPage(pageIndex);
        for (var i = items.Count - 1; i >= 0; i--)
        {
            var item = items[i];
            if (item.Kind is not (AnnotationToolKind.StickyNote or AnnotationToolKind.FileAttachment)) continue;
            var b = item.Bounds;
            var w = Math.Max(0.036, b.Width);
            var h = Math.Max(0.036, b.Height);
            if (normX >= b.X - 0.012 && normX <= b.X + w + 0.012 &&
                normY >= b.Y - 0.012 && normY <= b.Y + h + 0.012)
            {
                StickyNoteActivated?.Invoke(item, null);
                return true;
            }
        }

        // 2. Check existing embedded PDF file attachments & sticky notes
        var hitPin = HitTestEmbeddedAttachmentPin(vm, pageIndex, normX, normY);
        if (hitPin is not null)
        {
            AttachmentPinClicked?.Invoke(ExtractAttachmentFileName(hitPin));
            return true;
        }

        for (var i = vm.Annotations.Count - 1; i >= 0; i--)
        {
            var annot = vm.Annotations[i];
            if (annot.PageIndex != pageIndex || annot.AnnotIndex < 0 || IsEmbeddedAttachment(annot)) continue;
            var isNoteLike = annot.Subtype is "Note" or "Comment" or "Text" or "Popup" || !string.IsNullOrWhiteSpace(annot.Contents);
            if (!isNoteLike) continue;

            var b = annot.Rect;
            var w = Math.Max(0.036, b.Width);
            var h = Math.Max(0.036, b.Height);
            if (normX >= b.X - 0.015 && normX <= b.X + w + 0.015 &&
                normY >= b.Y - 0.015 && normY <= b.Y + h + 0.015)
            {
                StickyNoteActivated?.Invoke(null, annot);
                return true;
            }
        }

        return false;
    }

    private bool TryActivateLinkAt(DocumentTabViewModel vm, int pageIndex, double normX, double normY)
    {
        // 1. Check newly added in-memory WinPDF Link annotations first (works even before saving!)
        var items = vm.AnnotationsStore.GetForPage(pageIndex);
        for (var i = items.Count - 1; i >= 0; i--)
        {
            var item = items[i];
            if (item.Kind != AnnotationToolKind.Link) continue;
            var b = item.Bounds;
            if (normX >= b.X - 0.004 && normX <= b.X + Math.Max(0.02, b.Width) + 0.004 &&
                normY >= b.Y - 0.004 && normY <= b.Y + Math.Max(0.016, b.Height) + 0.004)
            {
                LinkActivated?.Invoke(item.LinkUrl, item.LinkPageIndex);
                return true;
            }
        }

        // 2. Check native embedded PDF links via PDFium
        var hit = vm.Session.GetLinkAtPoint(pageIndex, normX, normY);
        if (hit is not null && (!string.IsNullOrWhiteSpace(hit.Url) || hit.TargetPageIndex.HasValue))
        {
            LinkActivated?.Invoke(hit.Url, hit.TargetPageIndex);
            return true;
        }

        return false;
    }

    private (int First, int Last) GetVisiblePageRange()
    {
        if (_slots.Count == 0) return (0, -1);

        var zoom = ClampZoom(ViewportScroll.ZoomFactor);
        var isVertical = _viewModel?.IsVerticalScrolling != false;
        var layoutScale = GetAxisLayoutScale(isVertical);

        if (isVertical)
        {
            var vh = ViewportScroll.ViewportHeight > 1.0 ? ViewportScroll.ViewportHeight : 400.0;
            var topUnscaled = (ViewportScroll.VerticalOffset / zoom) / layoutScale;
            var bottomUnscaled = ((ViewportScroll.VerticalOffset + vh) / zoom) / layoutScale;

            int first = -1, last = -1;
            for (var i = 0; i < _slots.Count; i++)
            {
                var s = _slots[i];
                if (s.TopY + s.LogicalHeight >= topUnscaled && s.TopY <= bottomUnscaled)
                {
                    if (first == -1) first = i;
                    last = i;
                }
                else if (first != -1 && s.TopY > bottomUnscaled) break;
            }
            return first == -1 ? (0, Math.Min(1, _slots.Count - 1)) : (first, last);
        }
        else
        {
            var vw = ViewportScroll.ViewportWidth > 1.0 ? ViewportScroll.ViewportWidth : 400.0;
            var leftUnscaled = (ViewportScroll.HorizontalOffset / zoom) / layoutScale;
            var rightUnscaled = ((ViewportScroll.HorizontalOffset + vw) / zoom) / layoutScale;

            int first = -1, last = -1;
            for (var i = 0; i < _slots.Count; i++)
            {
                var s = _slots[i];
                if (s.LeftX + s.LogicalWidth >= leftUnscaled && s.LeftX <= rightUnscaled)
                {
                    if (first == -1) first = i;
                    last = i;
                }
                else if (first != -1 && s.LeftX > rightUnscaled) break;
            }
            return first == -1 ? (0, Math.Min(1, _slots.Count - 1)) : (first, last);
        }
    }

    private void UpdateCurrentPageIndicator()
    {
        if (_viewModel is null || _slots.Count == 0) return;

        var rawZoom = ViewportScroll.ZoomFactor;
        if (IsZoomOutOfBounds(rawZoom)) return;

        var clampedZoom = ClampZoom(rawZoom);
        var isVertical = _viewModel.IsVerticalScrolling;
        var layoutScale = GetAxisLayoutScale(isVertical);
        var offset = isVertical ? ViewportScroll.VerticalOffset : ViewportScroll.HorizontalOffset;
        var viewportExtent = isVertical ? ViewportScroll.ViewportHeight : ViewportScroll.ViewportWidth;
        if (viewportExtent <= 1.0) return;

        var (unscaledW, unscaledH) = GetUnscaledContentSize();
        var contentExtent = isVertical ? unscaledH : unscaledW;
        var expectedScrollable = Math.Max(0.0, contentExtent * clampedZoom - viewportExtent);
        var liveScrollable = isVertical ? ViewportScroll.ScrollableHeight : ViewportScroll.ScrollableWidth;
        var scrollableExtent = liveScrollable > 1.0 && expectedScrollable > 1.0 &&
            liveScrollable >= expectedScrollable * 0.97 && liveScrollable <= expectedScrollable * 1.03
            ? liveScrollable
            : expectedScrollable;

        var idx = PageLuminanceGrid.ResolveCurrentPageIndex(
            _slotAxisIntervals,
            offset,
            viewportExtent,
            scrollableExtent,
            clampedZoom,
            layoutScale);

        var oneBased = Math.Clamp(idx + 1, 1, _slots.Count);
        if (_viewModel.CurrentPageNumber != oneBased)
            _viewModel.CurrentPageNumber = oneBased;
    }

    private async Task RefreshVisiblePagesAsync(bool forceRerender, bool allowHighRes = true)
    {
        var vm = _viewModel;
        if (vm is null || _slots.Count == 0 || vm.LayoutMode == PageLayoutMode.Reflow) return;
        if (PowerEfficiencyService.CurrentMode == AppPowerMode.Suspended) return;

        vm.ApplyPowerBudget();
        var (first, last) = GetVisiblePageRange();
        if (last < first) return;

        var scale = DisplayScaleHelper.GetScaleForElement(this);
        var zoom = ClampZoom(ViewportScroll.ZoomFactor);
        _lastRasterizationScale = scale;
        if (forceRerender) _lastZoomRendered = zoom;

        var maxMargin = PowerEfficiencyService.ActivePrefetchMargin;
        var prefetchMargin = zoom > 1.25f ? 0 : maxMargin;
        vm.Cache.PrefetchMargin = prefetchMargin;

        var evicted = vm.Cache.TrimToViewport(first, last);
        foreach (var pageIdx in evicted)
        {
            if ((uint)pageIdx < (uint)_slots.Count)
            {
                var slot = _slots[pageIdx];
                slot.Image.Source = null;
                slot.CancelPendingRenders();
                slot.RegionSurface.ClearTiles();
                slot.LastRenderedWidth = 0;
                slot.LastRegionRect = default;
                slot.LastRegionFullWidthPx = 0;
                slot.LuminanceGrid = null;
                slot.LastHighlightsVersion = -1;
                slot.Highlights.Children.Clear();
                slot.Interactive.Children.Clear();
                slot.InteractivePopulated = false;
                if (_slots.Count > 16 && slot.PaperBorder.Child is not null)
                    slot.PaperBorder.Child = null;
            }
        }

        var theme = vm.ReadingTheme;
        var palette = vm.CustomColorPalette;
        var rotation = vm.RotationSteps;
        var crop = vm.CropMargins;
        var hideAnnots = vm.HideAnnotations || vm.RenderWithoutPdfAnnotations;
        var epoch = Interlocked.Increment(ref _renderEpoch);

        var start = Math.Max(0, first - prefetchMargin);
        var end = Math.Min(_slots.Count - 1, last + prefetchMargin);

        for (var idx = start; idx <= end; idx++)
        {
            if (_viewModel != vm) return;

            var slot = _slots[idx];
            if (slot.PaperBorder.Child is null)
                slot.PaperBorder.Child = slot.Grid;
            var rawTargetWidthPx = DisplayScaleMath.ComputePdfRenderWidthPx(
                slot.LogicalWidth,
                zoom,
                scale,
                minWidthPx: 240,
                maxWidthPx: PowerEfficiencyService.ActiveMaxRenderWidthPx);
            var fullUnboundedWidthPx = DisplayScaleMath.ComputePdfRenderWidthPx(
                slot.LogicalWidth,
                zoom,
                scale,
                minWidthPx: 240,
                maxWidthPx: 16384);
            var useClippedRegion = zoom > 1.25f && fullUnboundedWidthPx > RegionRenderMinFullWidthPx && !crop;

            var baseTargetWidthPx = useClippedRegion
                ? Math.Min(ZoomedBaseMaxWidthPx, rawTargetWidthPx)
                : (rawTargetWidthPx > 768
                    ? Math.Min(PowerEfficiencyService.ActiveMaxRenderWidthPx, ((rawTargetWidthPx + 64) / 128) * 128)
                    : rawTargetWidthPx);

            DrawHighlightsForSlot(slot, vm, _highlightsVersion);
            if (!slot.InteractivePopulated)
                PopulateInteractiveLayer(slot, vm);

            if (!useClippedRegion || idx < first || idx > last)
            {
                ClearSlotRegion(slot);
            }

            if (!allowHighRes)
            {
                // During active scrolling, only fill completely blank pages with a lightweight low-res preview.
                if (slot.Image.Source is null)
                {
                    var previewWidthPx = Math.Min(LowResScrollPreviewWidthPx, baseTargetWidthPx);
                    _ = RenderSlotAsync(vm, slot, previewWidthPx, theme, palette, rotation, crop, hideAnnots, epoch, computeLuminanceGrid: false);
                }
                continue;
            }

            if (slot.Image.Source is null ||
                Math.Abs(slot.LastRenderedWidth - baseTargetWidthPx) > ViewportPageCache.RenderWidthTolerancePx ||
                ShouldForceVisualRefresh(slot, theme, rotation))
            {
                var needLuminance = slot.LuminanceGrid is null || slot.LastRenderedTheme != theme || slot.LastRenderedRotation != rotation;
                _ = RenderSlotAsync(vm, slot, baseTargetWidthPx, theme, palette, rotation, crop, hideAnnots, epoch, needLuminance);
            }

            if (useClippedRegion && idx >= first && idx <= last)
            {
                _ = RenderSlotRegionIfNeededAsync(vm, slot, fullUnboundedWidthPx, theme, palette, rotation, hideAnnots, epoch, force: forceRerender);
            }
        }
    }

    private double GetInteractiveZoomFactor() =>
        ViewportScroll is not null ? ClampZoom(ViewportScroll.ZoomFactor) : 1.0;

    private void PopulateInteractiveLayer(PageSlot slot, DocumentTabViewModel vm) =>
        PopulateInteractiveLayerCore(slot, vm, GetInteractiveZoomFactor());

    private static void PopulateInteractiveLayerCore(
        PageSlot slot,
        DocumentTabViewModel vm,
        double zoomFactor)
    {
        slot.Interactive.Children.Clear();
        slot.InteractivePopulated = true;

        // 1. Committed M2 Annotations on this page (respect Hide Annotations toggle)
        if (!vm.HideAnnotations)
        {
            var showEditorGuides = vm.ActiveMode is AppWorkspaceMode.Annotate or AppWorkspaceMode.Edit;
            var pageInfo = (uint)slot.PageIndex < (uint)vm.Session.Pages.Count ? vm.Session.Pages[slot.PageIndex] : null;
            var visualPageWidthPt = pageInfo is null
                ? 612.0
                : ((vm.RotationSteps & 1) == 1 ? pageInfo.HeightPoints : pageInfo.WidthPoints);
            var ptToDip = slot.LogicalWidth / Math.Max(1.0, visualPageWidthPt);

            foreach (var item in vm.AnnotationsStore.GetForPage(slot.PageIndex))
            {
                RenderAnnotationToCanvas(slot, item, vm.RotationSteps, showEditorGuides, ptToDip, zoomFactor);
            }

            // Hover tooltips & visible paperclip badges for existing embedded PDF sticky notes and file attachments
            foreach (var annot in vm.Annotations)
            {
                if (annot.PageIndex != slot.PageIndex || annot.AnnotIndex < 0) continue;
                var isAttachment = IsEmbeddedAttachment(annot);
                if (!isAttachment && annot.Subtype is not ("Note" or "Comment" or "Text") && string.IsNullOrWhiteSpace(annot.Contents))
                    continue;
                if (annot.Rect.Width <= 0 && annot.Rect.Height <= 0) continue;

                var tr = TransformRect(annot.Rect, vm.RotationSteps);
                if (isAttachment)
                {
                    var tip = showEditorGuides
                        ? $"{annot.SummaryLine} (Click to manage, drag to move)"
                        : $"{annot.SummaryLine} (Click to open or save)";
                    var clipPin = CreatePaperclipPinVisual(tip);
                    clipPin.IsHitTestVisible = true;
                    if (showEditorGuides)
                        clipPin.ManipulationMode = ManipulationModes.None;
                    Canvas.SetLeft(clipPin, tr.X * slot.LogicalWidth);
                    Canvas.SetTop(clipPin, tr.Y * slot.LogicalHeight);
                    slot.Interactive.Children.Add(clipPin);
                }
                else
                {
                    var tipOverlay = new Border
                    {
                        Width = Math.Max(22, tr.Width * slot.LogicalWidth),
                        Height = Math.Max(22, tr.Height * slot.LogicalHeight),
                        Background = new SolidColorBrush(Colors.Transparent),
                        ManipulationMode = slot.Interactive.ManipulationMode
                    };
                    var preview = string.IsNullOrWhiteSpace(annot.Author)
                        ? annot.SummaryLine
                        : $"{annot.Author}: {annot.SummaryLine}";
                    ToolTipService.SetToolTip(tipOverlay, $"{preview} (Click to view)");
                    Canvas.SetLeft(tipOverlay, tr.X * slot.LogicalWidth);
                    Canvas.SetTop(tipOverlay, tr.Y * slot.LogicalHeight);
                    slot.Interactive.Children.Add(tipOverlay);
                }
            }

            // Selection box & 4 corner resize handles for currently selected added element
            if (showEditorGuides && vm.SelectedAnnotation is { } sel && sel.PageIndex == slot.PageIndex)
            {
                RenderSelectionAdorner(slot, sel, vm.RotationSteps, zoomFactor);
            }
        }

        // 2. Interactive PDF AcroForm fields (Windows 11 native Fluent controls sized pixel-exact to PDF /Rect)
        var canFillForms = vm.Permissions.CanAnnotateOrFillForms;
        var highlightFields = vm.HighlightFormFields;
        var accent = GetSystemAccentColor();
        var formPageInfo = vm.Session.Pages[Math.Clamp(slot.PageIndex, 0, Math.Max(0, vm.Session.Pages.Count - 1))];
        var formRotOdd = ((vm.RotationSteps % 4) + 4) % 4 is 1 or 3;
        var formVisualWidthPt = Math.Max(1.0, formRotOdd ? formPageInfo.HeightPoints : formPageInfo.WidthPoints);
        var formPtToDip = slot.LogicalWidth / formVisualWidthPt;
        var textBoxStyle = Application.Current?.Resources.TryGetValue("PdfFormTextBoxStyle", out var tbsObj) == true ? tbsObj as Style : null;
        var inlineBtnStyle = Application.Current?.Resources.TryGetValue("PdfFormInlineButtonStyle", out var ibsObj) == true ? ibsObj as Style : null;
        var compactToggleMenuStyle = Application.Current?.Resources.TryGetValue("CompactToggleMenuFlyoutItemStyle", out var ctmObj) == true ? ctmObj as Style : null;
        var transparentBrush = new SolidColorBrush(Colors.Transparent);

        var radioVisualSyncByGroup = new Dictionary<string, List<Action>>(StringComparer.Ordinal);

        foreach (var field in vm.FormFields)
        {
            if (field.PageIndex != slot.PageIndex) continue;

            var r = TransformRect(field.Rect, vm.RotationSteps);
            var x = r.X * slot.LogicalWidth;
            var y = r.Y * slot.LogicalHeight;
            var w = Math.Max(4.0, r.Width * slot.LogicalWidth);
            var h = Math.Max(4.0, r.Height * slot.LogicalHeight);
            var fieldEditable = !field.IsReadOnly && canFillForms;
            var scaledFontSize = ResolveFormFieldFontSize(field, h, formPtToDip);
            var textBrush = CreateColorBrush(field.TextColorArgb);
            var highlightBrush = CreateFormHighlightBrush(field, highlightFields, accent);
            var maskBrush = CreateFormMaskBrush(field, highlightFields, accent);
            var textAlign = field.Alignment switch
            {
                1 => TextAlignment.Center,
                2 => TextAlignment.Right,
                _ => TextAlignment.Left
            };

            if (field.Kind == PdfFormFieldKind.CheckBox)
            {
                var markCanvas = BuildFormMarkVisual(w, h, field.CheckSymbol, textBrush);
                var btn = new Button
                {
                    Tag = field,
                    Style = inlineBtnStyle,
                    Width = w,
                    Height = h,
                    IsEnabled = fieldEditable,
                    Content = markCanvas
                };
                AutomationProperties.SetName(btn, field.DisplayLabel);
                ToolTipService.SetToolTip(btn, field.DisplayLabel);

                void SyncCheckVisual()
                {
                    var useOverlay = field.HasUserModified || !field.HasExistingAppearance || field.BoolValue;
                    btn.Background = useOverlay ? maskBrush : highlightBrush;
                    markCanvas.Visibility = (useOverlay && field.BoolValue) ? Visibility.Visible : Visibility.Collapsed;
                }

                SyncCheckVisual();
                btn.Click += (_, _) =>
                {
                    if (!fieldEditable) return;
                    field.BoolValue = !field.BoolValue;
                    field.HasUserModified = true;
                    SyncCheckVisual();
                    vm.MarkEdited();
                };

                Canvas.SetLeft(btn, x);
                Canvas.SetTop(btn, y);
                slot.Interactive.Children.Add(btn);
            }
            else if (field.Kind == PdfFormFieldKind.RadioButton)
            {
                var dotVisual = BuildFormMarkVisual(w, h, "circle", textBrush);
                var btn = new Button
                {
                    Tag = field,
                    Style = inlineBtnStyle,
                    Width = w,
                    Height = h,
                    IsEnabled = fieldEditable,
                    Content = dotVisual
                };
                AutomationProperties.SetName(btn, field.DisplayLabel);
                ToolTipService.SetToolTip(btn, field.DisplayLabel);

                void SyncRadioVisual()
                {
                    var useOverlay = field.HasUserModified || !field.HasExistingAppearance || field.BoolValue;
                    btn.Background = useOverlay ? maskBrush : highlightBrush;
                    dotVisual.Visibility = (useOverlay && field.BoolValue) ? Visibility.Visible : Visibility.Collapsed;
                }

                if (!radioVisualSyncByGroup.TryGetValue(field.EffectiveFieldName, out var groupSyncs))
                {
                    groupSyncs = [];
                    radioVisualSyncByGroup[field.EffectiveFieldName] = groupSyncs;
                }
                groupSyncs.Add(SyncRadioVisual);
                SyncRadioVisual();

                btn.Click += (_, _) =>
                {
                    if (!fieldEditable) return;
                    foreach (var sibling in vm.FormFields)
                    {
                        if (sibling.Kind == PdfFormFieldKind.RadioButton &&
                            string.Equals(sibling.EffectiveFieldName, field.EffectiveFieldName, StringComparison.Ordinal))
                        {
                            sibling.BoolValue = ReferenceEquals(sibling, field);
                            sibling.HasUserModified = true;
                        }
                    }
                    foreach (var sync in groupSyncs)
                        sync();
                    vm.MarkEdited();
                };

                Canvas.SetLeft(btn, x);
                Canvas.SetTop(btn, y);
                slot.Interactive.Children.Add(btn);
            }
            else if (field.Kind == PdfFormFieldKind.ListBox && field.Options.Count > 0)
            {
                var lb = new ListBox
                {
                    Tag = field,
                    Width = w,
                    Height = h,
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = new Thickness(1),
                    FontSize = scaledFontSize,
                    IsEnabled = fieldEditable,
                    ItemsSource = field.Options,
                    SelectedItem = field.Options.FirstOrDefault(o => string.Equals(o, field.TextValue, StringComparison.Ordinal)),
                    Background = maskBrush,
                    Foreground = textBrush,
                    BorderBrush = new SolidColorBrush(Color.FromArgb(60, accent.R, accent.G, accent.B)),
                    BorderThickness = new Thickness(1)
                };
                AutomationProperties.SetName(lb, field.DisplayLabel);
                ToolTipService.SetToolTip(lb, field.DisplayLabel);
                lb.SelectionChanged += (_, _) =>
                {
                    if (lb.SelectedItem is string val && !string.Equals(field.TextValue, val, StringComparison.Ordinal))
                    {
                        field.TextValue = val;
                        field.HasUserModified = true;
                        vm.MarkEdited();
                    }
                };
                Canvas.SetLeft(lb, x);
                Canvas.SetTop(lb, y);
                slot.Interactive.Children.Add(lb);
            }
            else if (field.Kind == PdfFormFieldKind.Choice && field.Options.Count > 0)
            {
                var arrowZoneW = Math.Clamp(h, 12.0, 20.0);

                MenuFlyout BuildChoiceFlyout(Action<string> onSelected)
                {
                    var flyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
                    foreach (var option in field.Options)
                    {
                        var opt = option;
                        var item = new ToggleMenuFlyoutItem
                        {
                            Text = opt,
                            IsChecked = string.Equals(field.TextValue, opt, StringComparison.Ordinal),
                            MinWidth = Math.Clamp(w, 110.0, 320.0)
                        };
                        if (compactToggleMenuStyle is not null)
                            item.Style = compactToggleMenuStyle;
                        item.Click += (_, _) => onSelected(opt);
                        flyout.Items.Add(item);
                    }
                    SystemEffectsService.ApplyToFlyout(flyout);
                    return flyout;
                }

                if (field.IsEditableChoice && w > arrowZoneW + 16.0)
                {
                    var container = new Grid { Tag = field, Width = w, Height = h };
                    container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(arrowZoneW) });

                    // Single seamless 1px-inset backdrop spanning both text + dropdown arrow (no seam between columns)
                    var sharedBg = new Border { Margin = new Thickness(1), IsHitTestVisible = false };
                    Grid.SetColumnSpan(sharedBg, 2);
                    container.Children.Add(sharedBg);

                    var opticalBottomPad = Math.Round(Math.Clamp(scaledFontSize * 0.18, 1.0, 8.0), 1);
                    var editBox = new TextBox
                    {
                        Tag = field,
                        Style = textBoxStyle,
                        Width = w - arrowZoneW,
                        Height = h,
                        FontSize = scaledFontSize,
                        TextAlignment = textAlign,
                        Text = field.TextValue,
                        IsReadOnly = !fieldEditable,
                        MaxLength = field.MaxLength,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Padding = new Thickness(4, 0, 2, opticalBottomPad),
                        Background = transparentBrush,
                        Clip = new RectangleGeometry { Rect = new Rect(0, 0, Math.Max(0, w - arrowZoneW), h) }
                    };
                    AutomationProperties.SetName(editBox, field.DisplayLabel);
                    ToolTipService.SetToolTip(editBox, field.DisplayLabel);

                    var chevronIcon = new FontIcon
                    {
                        Glyph = "\uE70D",
                        FontSize = Math.Clamp(h * 0.44, 8.5, 11.5),
                        Foreground = textBrush,
                        Opacity = 0.78,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var dropBtn = new Button
                    {
                        Tag = field,
                        Style = inlineBtnStyle,
                        Width = arrowZoneW,
                        Height = h,
                        IsEnabled = fieldEditable,
                        Background = transparentBrush,
                        Content = chevronIcon
                    };
                    AutomationProperties.SetName(dropBtn, $"{field.DisplayLabel} options");

                    // Always mask the small right-edge chevron zone so our crisp Windows 11 chevron never overlaps a faint PDF arrow
                    var arrowBg = new Border { Margin = new Thickness(0, 1, 1, 1), Background = maskBrush, IsHitTestVisible = false };
                    Grid.SetColumn(arrowBg, 1);
                    container.Children.Add(arrowBg);

                    var needsOpaqueMask = field.HasExistingAppearance && !string.IsNullOrEmpty(field.InitialTextValue);
                    void SyncEditableChoiceVisual(bool focused)
                    {
                        var showLive = focused || field.HasUserModified || !field.HasExistingAppearance || !string.IsNullOrEmpty(field.TextValue);
                        sharedBg.Background = (showLive && needsOpaqueMask) ? maskBrush : highlightBrush;
                        editBox.Foreground = showLive ? textBrush : transparentBrush;
                        chevronIcon.Opacity = focused ? 1.0 : 0.78;
                    }

                    SyncEditableChoiceVisual(focused: false);
                    editBox.GotFocus += (_, _) => SyncEditableChoiceVisual(true);
                    editBox.LostFocus += (_, _) => SyncEditableChoiceVisual(false);
                    dropBtn.PointerEntered += (_, _) => chevronIcon.Opacity = 1.0;
                    dropBtn.PointerExited += (_, _) => chevronIcon.Opacity = editBox.FocusState != FocusState.Unfocused ? 1.0 : 0.78;
                    editBox.TextChanged += (_, _) =>
                    {
                        if (!string.Equals(field.TextValue, editBox.Text, StringComparison.Ordinal))
                        {
                            field.TextValue = editBox.Text;
                            field.HasUserModified = true;
                            SyncEditableChoiceVisual(true);
                            vm.MarkEdited();
                        }
                    };
                    dropBtn.Click += (_, _) =>
                    {
                        if (!fieldEditable) return;
                        var flyout = BuildChoiceFlyout(opt =>
                        {
                            var changed = !string.Equals(field.TextValue, opt, StringComparison.Ordinal);
                            field.TextValue = opt;
                            field.HasUserModified = true;
                            editBox.Text = opt;
                            SyncEditableChoiceVisual(false);
                            if (changed)
                                vm.MarkEdited();
                        });
                        flyout.ShowAt(container);
                    };

                    Grid.SetColumn(editBox, 0);
                    Grid.SetColumn(dropBtn, 1);
                    container.Children.Add(editBox);
                    container.Children.Add(dropBtn);
                    Canvas.SetLeft(container, x);
                    Canvas.SetTop(container, y);
                    slot.Interactive.Children.Add(container);
                }
                else
                {
                    var contentGrid = new Grid { Width = w, Height = h };
                    contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(arrowZoneW) });

                    var choiceBottomNudge = Math.Round(Math.Clamp(scaledFontSize * 0.14, 0.8, 6.0), 1);
                    var valueText = new TextBlock
                    {
                        Text = field.TextValue,
                        FontSize = scaledFontSize,
                        Foreground = textBrush,
                        TextAlignment = textAlign,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(4, 0, 2, choiceBottomNudge)
                    };
                    var arrowBg = new Border
                    {
                        Margin = new Thickness(0, 1, 1, 1),
                        Background = maskBrush,
                        IsHitTestVisible = false
                    };
                    var chevron = new FontIcon
                    {
                        Glyph = "\uE70D",
                        FontSize = Math.Clamp(h * 0.44, 8.5, 11.5),
                        Foreground = textBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Opacity = 0.78
                    };
                    Grid.SetColumn(valueText, 0);
                    Grid.SetColumn(arrowBg, 1);
                    Grid.SetColumn(chevron, 1);
                    contentGrid.Children.Add(valueText);
                    contentGrid.Children.Add(arrowBg);
                    contentGrid.Children.Add(chevron);

                    var dropBtn = new Button
                    {
                        Tag = field,
                        Style = inlineBtnStyle,
                        Width = w,
                        Height = h,
                        IsEnabled = fieldEditable,
                        Content = contentGrid
                    };
                    AutomationProperties.SetName(dropBtn, field.DisplayLabel);
                    ToolTipService.SetToolTip(dropBtn, field.DisplayLabel);

                    var needsOpaqueMask = field.HasExistingAppearance && !string.IsNullOrEmpty(field.InitialTextValue);
                    void SyncChoiceVisual(bool hoveredOrFocused)
                    {
                        var showLive = field.HasUserModified || !field.HasExistingAppearance || !string.IsNullOrEmpty(field.TextValue);
                        dropBtn.Background = (showLive && needsOpaqueMask) ? maskBrush : highlightBrush;
                        valueText.Text = field.TextValue;
                        valueText.Opacity = showLive ? 1.0 : 0.0;
                        chevron.Opacity = hoveredOrFocused ? 1.0 : 0.78;
                    }

                    SyncChoiceVisual(hoveredOrFocused: false);
                    dropBtn.PointerEntered += (_, _) => SyncChoiceVisual(true);
                    dropBtn.PointerExited += (_, _) => SyncChoiceVisual(dropBtn.FocusState != FocusState.Unfocused);
                    dropBtn.GotFocus += (_, _) => SyncChoiceVisual(true);
                    dropBtn.LostFocus += (_, _) => SyncChoiceVisual(false);
                    dropBtn.Click += (_, _) =>
                    {
                        if (!fieldEditable) return;
                        var flyout = BuildChoiceFlyout(opt =>
                        {
                            var changed = !string.Equals(field.TextValue, opt, StringComparison.Ordinal);
                            field.TextValue = opt;
                            field.HasUserModified = true;
                            SyncChoiceVisual(false);
                            if (changed)
                                vm.MarkEdited();
                        });
                        flyout.ShowAt(dropBtn);
                    };

                    Canvas.SetLeft(dropBtn, x);
                    Canvas.SetTop(dropBtn, y);
                    slot.Interactive.Children.Add(dropBtn);
                }
            }
            else
            {
                var opticalBottomPad = Math.Round(Math.Clamp(scaledFontSize * 0.18, 1.0, 8.0), 1);
                var tb = new TextBox
                {
                    Tag = field,
                    Style = textBoxStyle,
                    Width = w,
                    Height = h,
                    FontSize = scaledFontSize,
                    TextAlignment = textAlign,
                    Text = field.TextValue,
                    IsReadOnly = !fieldEditable,
                    MaxLength = field.MaxLength,
                    AcceptsReturn = field.IsMultiline,
                    TextWrapping = field.IsMultiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    VerticalContentAlignment = field.IsMultiline ? VerticalAlignment.Top : VerticalAlignment.Center,
                    Padding = field.IsMultiline ? new Thickness(4, 6, 4, 2) : new Thickness(4, 0, 2, opticalBottomPad),
                    Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) }
                };
                AutomationProperties.SetName(tb, field.DisplayLabel);
                ToolTipService.SetToolTip(tb, field.DisplayLabel);

                var needsOpaqueMask = field.HasExistingAppearance && !string.IsNullOrEmpty(field.InitialTextValue);
                void SyncTextVisual(bool focused)
                {
                    var showLive = focused || field.HasUserModified || !field.HasExistingAppearance || !string.IsNullOrEmpty(field.TextValue);
                    tb.Background = (showLive && needsOpaqueMask) ? maskBrush : highlightBrush;
                    tb.Foreground = showLive ? textBrush : transparentBrush;
                }

                SyncTextVisual(focused: false);
                tb.GotFocus += (_, _) => SyncTextVisual(true);
                tb.LostFocus += (_, _) => SyncTextVisual(false);
                tb.TextChanged += (_, _) =>
                {
                    if (!string.Equals(field.TextValue, tb.Text, StringComparison.Ordinal))
                    {
                        field.TextValue = tb.Text;
                        field.HasUserModified = true;
                        SyncTextVisual(true);
                        vm.MarkEdited();
                    }
                };
                Canvas.SetLeft(tb, x);
                Canvas.SetTop(tb, y);
                slot.Interactive.Children.Add(tb);
            }
        }
    }

    private static Color GetSystemAccentColor()
    {
        if (Application.Current?.Resources.TryGetValue("SystemAccentColor", out var obj) == true && obj is Color c)
            return c;
        return Color.FromArgb(255, 0, 120, 212);
    }

    private static double ResolveFormFieldFontSize(PdfInteractiveFormField field, double controlHeightDip, double ptToDip)
    {
        if (field.FontSizePoints is > 0.5)
        {
            var scaled = field.FontSizePoints.Value * ptToDip;
            var maxFit = field.IsMultiline ? 28.0 : Math.Max(7.5, controlHeightDip * 0.80);
            return Math.Clamp(scaled, 6.5, maxFit);
        }

        if (field.IsMultiline)
            return Math.Clamp(10.0 * ptToDip, 8.0, 13.5);

        return Math.Clamp(controlHeightDip * 0.58, 7.0, 14.0);
    }

    private static SolidColorBrush CreateColorBrush(uint argb) => new(
        Color.FromArgb(
            (byte)((argb >> 24) & 0xFF),
            (byte)((argb >> 16) & 0xFF),
            (byte)((argb >> 8) & 0xFF),
            (byte)(argb & 0xFF)));

    private static SolidColorBrush CreateFormHighlightBrush(PdfInteractiveFormField field, bool highlightFields, Color accent)
    {
        if (!highlightFields)
            return new SolidColorBrush(Colors.Transparent);

        // Preserve PDF-colored fields (e.g. yellow required inputs) with a whisper-light wash;
        // tint unstyled fields with a restrained Windows 11 accent wash.
        byte alpha = field.BackgroundColorArgb.HasValue ? (byte)12 : (byte)28;
        return new SolidColorBrush(Color.FromArgb(alpha, accent.R, accent.G, accent.B));
    }

    private static SolidColorBrush CreateFormMaskBrush(PdfInteractiveFormField field, bool highlightFields, Color accent)
    {
        if (field.BackgroundColorArgb is uint bg)
        {
            return new SolidColorBrush(Color.FromArgb(
                255,
                (byte)((bg >> 16) & 0xFF),
                (byte)((bg >> 8) & 0xFF),
                (byte)(bg & 0xFF)));
        }

        if (highlightFields)
        {
            // Subtle light Fluent surface tint over white (92% white + 8% system accent)
            var r = (byte)Math.Clamp((255 * 92 + accent.R * 8) / 100, 0, 255);
            var g = (byte)Math.Clamp((255 * 92 + accent.G * 8) / 100, 0, 255);
            var b = (byte)Math.Clamp((255 * 92 + accent.B * 8) / 100, 0, 255);
            return new SolidColorBrush(Color.FromArgb(255, r, g, b));
        }

        return new SolidColorBrush(Colors.White);
    }

    private static Canvas BuildFormMarkVisual(double w, double h, string symbol, Brush inkBrush)
    {
        var canvas = new Canvas { Width = w, Height = h, IsHitTestVisible = false };
        var minDim = Math.Min(w, h);
        var stroke = Math.Clamp(minDim * 0.13, 1.0, 2.2);

        if (string.Equals(symbol, "circle", StringComparison.OrdinalIgnoreCase))
        {
            var diameter = Math.Max(3.0, minDim * 0.52);
            var dot = new Ellipse { Width = diameter, Height = diameter, Fill = inkBrush };
            Canvas.SetLeft(dot, (w - diameter) * 0.5);
            Canvas.SetTop(dot, (h - diameter) * 0.5);
            canvas.Children.Add(dot);
        }
        else if (string.Equals(symbol, "cross", StringComparison.OrdinalIgnoreCase))
        {
            var padX = Math.Max(2.0, w * 0.22);
            var padY = Math.Max(2.0, h * 0.22);
            canvas.Children.Add(new Line
            {
                X1 = padX, Y1 = padY, X2 = w - padX, Y2 = h - padY,
                Stroke = inkBrush, StrokeThickness = stroke,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            });
            canvas.Children.Add(new Line
            {
                X1 = w - padX, Y1 = padY, X2 = padX, Y2 = h - padY,
                Stroke = inkBrush, StrokeThickness = stroke,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            });
        }
        else if (string.Equals(symbol, "square", StringComparison.OrdinalIgnoreCase))
        {
            var padX = Math.Max(2.0, w * 0.24);
            var padY = Math.Max(2.0, h * 0.24);
            var rect = new Rectangle { Width = Math.Max(2.0, w - padX * 2), Height = Math.Max(2.0, h - padY * 2), Fill = inkBrush };
            Canvas.SetLeft(rect, padX);
            Canvas.SetTop(rect, padY);
            canvas.Children.Add(rect);
        }
        else
        {
            // Crisp checkmark polyline
            var poly = new Polyline
            {
                Stroke = inkBrush,
                StrokeThickness = stroke,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Points =
                [
                    new Point(w * 0.20, h * 0.54),
                    new Point(w * 0.42, h * 0.78),
                    new Point(w * 0.82, h * 0.22)
                ]
            };
            canvas.Children.Add(poly);
        }

        return canvas;
    }

    /// <summary>
    /// Explicitly flushes any currently focused or live AcroForm input control (<see cref="TextBox"/>,
    /// <see cref="ComboBox"/>, <see cref="ListBox"/>, <see cref="CheckBox"/>, <see cref="RadioButton"/>)
    /// back into its backing <see cref="PdfInteractiveFormField"/> model before saving.
    /// </summary>
    public void FlushActiveFormFieldEdits()
    {
        var vm = _viewModel;
        if (vm is null) return;

        void SyncControl(FrameworkElement fe)
        {
            if (fe.Tag is not PdfInteractiveFormField field || field.IsReadOnly)
                return;

            switch (fe)
            {
                case Grid grid:
                    foreach (var child in grid.Children)
                    {
                        if (child is FrameworkElement inner && inner.Tag is PdfInteractiveFormField)
                            SyncControl(inner);
                    }
                    break;
                case TextBox tb:
                    if (!string.Equals(field.TextValue, tb.Text, StringComparison.Ordinal))
                    {
                        field.TextValue = tb.Text;
                        field.HasUserModified = true;
                        vm.MarkEdited();
                    }
                    break;
                case ComboBox combo:
                    var comboVal = combo.SelectedItem as string ?? (combo.IsEditable ? combo.Text : null);
                    if (comboVal is not null && !string.Equals(field.TextValue, comboVal, StringComparison.Ordinal))
                    {
                        field.TextValue = comboVal;
                        vm.MarkEdited();
                    }
                    break;
                case ListBox lb:
                    if (lb.SelectedItem is string lbVal && !string.Equals(field.TextValue, lbVal, StringComparison.Ordinal))
                    {
                        field.TextValue = lbVal;
                        vm.MarkEdited();
                    }
                    break;
                case CheckBox cb:
                    var isChecked = cb.IsChecked == true;
                    if (field.BoolValue != isChecked)
                    {
                        field.BoolValue = isChecked;
                        vm.MarkEdited();
                    }
                    break;
                case RadioButton rb:
                    if (rb.IsChecked == true && !field.BoolValue)
                    {
                        foreach (var sibling in vm.FormFields)
                        {
                            if (sibling.Kind == PdfFormFieldKind.RadioButton &&
                                string.Equals(sibling.EffectiveFieldName, field.EffectiveFieldName, StringComparison.Ordinal))
                            {
                                sibling.BoolValue = ReferenceEquals(sibling, field);
                            }
                        }
                        vm.MarkEdited();
                    }
                    break;
            }
        }

        if (XamlRoot is not null && FocusManager.GetFocusedElement(XamlRoot) is FrameworkElement focused)
        {
            SyncControl(focused);
        }

        foreach (var slot in _slots)
        {
            foreach (var child in slot.Interactive.Children)
            {
                if (child is FrameworkElement fe && fe.Tag is PdfInteractiveFormField)
                    SyncControl(fe);
            }
        }
    }

    private static bool IsInsideInteractiveFormControl(DependencyObject? source, DependencyObject stopAt)
    {
        var cur = source;
        while (cur is not null && !ReferenceEquals(cur, stopAt))
        {
            if (cur is TextBox or ComboBox or CheckBox or RadioButton or ListBox or ListBoxItem)
                return true;
            if (cur is FrameworkElement fe && fe.Tag is PdfInteractiveFormField)
                return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static void RenderAnnotationToCanvas(PageSlot slot, AnnotationItem item, int rotationSteps, bool showEditorGuides, double ptToDip, double zoomFactor = 1.0)
    {
        var startChildCount = slot.Interactive.Children.Count;
        RenderAnnotationToCanvasCore(slot, item, rotationSteps, showEditorGuides, ptToDip);

        // Give every movable annotation a tight transparent ManipulationMode=None hit surface in
        // Edit/Annotate modes so single-motion touch tap-drag moves it smoothly (matching mouse
        // click-hold-drag) without ScrollViewer DirectManipulation stealing the finger, while a
        // 2nd finger still rolls back cleanly and drives manual 2-finger pinch-to-zoom.
        if (showEditorGuides &&
            IsMovableKind(item.Kind) &&
            item.Kind is not (AnnotationToolKind.StickyNote or AnnotationToolKind.FileAttachment))
        {
            var invZoom = 1.0 / Math.Clamp(zoomFactor, 0.25, 5.0);
            var pad = Math.Clamp(6.0 * invZoom, 4.0, 14.0);
            var minSize = Math.Clamp(32.0 * invZoom, 22.0, 72.0);
            var rb = TransformRect(item.Bounds, rotationSteps);
            var rx = rb.X * slot.LogicalWidth;
            var ry = rb.Y * slot.LogicalHeight;
            var rw = Math.Max(4.0, rb.Width * slot.LogicalWidth);
            var rh = Math.Max(4.0, rb.Height * slot.LogicalHeight);
            var hitW = Math.Max(minSize, rw + pad * 2.0);
            var hitH = Math.Max(minSize, rh + pad * 2.0);

            var hitSurface = new Rectangle
            {
                Tag = MovableObjectHitTag,
                Width = hitW,
                Height = hitH,
                Fill = new SolidColorBrush(Colors.Transparent),
                IsHitTestVisible = true,
                ManipulationMode = ManipulationModes.None
            };
            Canvas.SetLeft(hitSurface, rx + rw * 0.5 - hitW * 0.5);
            Canvas.SetTop(hitSurface, ry + rh * 0.5 - hitH * 0.5);
            slot.Interactive.Children.Add(hitSurface);
        }

        if (Math.Abs(item.RotationDegrees) > 0.05 && AnnotationRotationMath.IsRotatableKind(item.Kind))
        {
            var r = TransformRect(item.Bounds, rotationSteps);
            var cx = (r.X + r.Width * 0.5) * slot.LogicalWidth;
            var cy = (r.Y + r.Height * 0.5) * slot.LogicalHeight;
            for (var i = startChildCount; i < slot.Interactive.Children.Count; i++)
            {
                if (slot.Interactive.Children[i] is FrameworkElement fe)
                {
                    var left = Canvas.GetLeft(fe);
                    var top = Canvas.GetTop(fe);
                    if (double.IsNaN(left)) left = 0;
                    if (double.IsNaN(top)) top = 0;
                    fe.RenderTransform = new RotateTransform
                    {
                        Angle = item.RotationDegrees,
                        CenterX = cx - left,
                        CenterY = cy - top
                    };
                }
            }
        }
    }

    private static void RenderAnnotationToCanvasCore(PageSlot slot, AnnotationItem item, int rotationSteps, bool showEditorGuides, double ptToDip)
    {
        var r = TransformRect(item.Bounds, rotationSteps);
        var x = r.X * slot.LogicalWidth;
        var y = r.Y * slot.LogicalHeight;
        var w = Math.Max(4, r.Width * slot.LogicalWidth);
        var h = Math.Max(4, r.Height * slot.LogicalHeight);
        var color = FromArgb(item.ColorArgb, item.Opacity);

        switch (item.Kind)
        {
            case AnnotationToolKind.Highlight:
            {
                var fill = new SolidColorBrush(FromArgb(item.ColorArgb, Math.Clamp(item.Opacity * 0.34, 0.14, 0.55)));
                var rects = item.TextRects.Count > 0 ? item.TextRects : [item.Bounds];
                foreach (var raw in rects)
                {
                    var tr = TransformRect(raw, rotationSteps);
                    var rect = new Rectangle
                    {
                        Width = Math.Max(3, tr.Width * slot.LogicalWidth),
                        Height = Math.Max(6, tr.Height * slot.LogicalHeight),
                        Fill = fill,
                        RadiusX = 1.5,
                        RadiusY = 1.5,
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(rect, tr.X * slot.LogicalWidth);
                    Canvas.SetTop(rect, tr.Y * slot.LogicalHeight);
                    slot.Interactive.Children.Add(rect);
                }
                break;
            }

            case AnnotationToolKind.AreaHighlight:
            {
                var rect = new Rectangle
                {
                    Width = w,
                    Height = h,
                    Fill = new SolidColorBrush(FromArgb(item.ColorArgb, Math.Clamp(item.Opacity * 0.30, 0.12, 0.55))),
                    Stroke = new SolidColorBrush(FromArgb(item.ColorArgb, 0.85)),
                    StrokeThickness = 1.0,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                slot.Interactive.Children.Add(rect);
                break;
            }

            case AnnotationToolKind.Underline:
            case AnnotationToolKind.Strikethrough:
            {
                var brush = new SolidColorBrush(color);
                var thickness = Math.Max(1.6, item.StrokeWidth * 0.65);
                var rects = item.TextRects.Count > 0 ? item.TextRects : [item.Bounds];
                foreach (var raw in rects)
                {
                    var tr = TransformRect(raw, rotationSteps);
                    var lx = tr.X * slot.LogicalWidth;
                    var ly = tr.Y * slot.LogicalHeight;
                    var lw = Math.Max(3, tr.Width * slot.LogicalWidth);
                    var lh = Math.Max(6, tr.Height * slot.LogicalHeight);
                    var lineY = item.Kind == AnnotationToolKind.Underline ? ly + lh : ly + lh * 0.52;
                    var line = new Line
                    {
                        X1 = lx,
                        Y1 = lineY,
                        X2 = lx + lw,
                        Y2 = lineY,
                        Stroke = brush,
                        StrokeThickness = thickness,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        IsHitTestVisible = false
                    };
                    slot.Interactive.Children.Add(line);
                }
                break;
            }

            case AnnotationToolKind.Rectangle:
            {
                var rect = new Rectangle
                {
                    Width = w,
                    Height = h,
                    Stroke = new SolidColorBrush(color),
                    StrokeThickness = Math.Max(1.2, item.StrokeWidth),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                slot.Interactive.Children.Add(rect);
                break;
            }

            case AnnotationToolKind.Ellipse:
            {
                var el = new Ellipse
                {
                    Width = w,
                    Height = h,
                    Stroke = new SolidColorBrush(color),
                    StrokeThickness = Math.Max(1.2, item.StrokeWidth),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(el, x);
                Canvas.SetTop(el, y);
                slot.Interactive.Children.Add(el);
                break;
            }

            case AnnotationToolKind.Line:
            case AnnotationToolKind.Arrow:
            {
                if (item.Strokes.Count == 0 || item.Strokes[0].Count < 2) break;
                var a = TransformPoint(item.Strokes[0][0], rotationSteps);
                var b = TransformPoint(item.Strokes[0][^1], rotationSteps);
                var x1 = a.X * slot.LogicalWidth;
                var y1 = a.Y * slot.LogicalHeight;
                var x2 = b.X * slot.LogicalWidth;
                var y2 = b.Y * slot.LogicalHeight;
                var brush = new SolidColorBrush(color);

                slot.Interactive.Children.Add(new Line
                {
                    X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                    Stroke = brush,
                    StrokeThickness = Math.Max(1.5, item.StrokeWidth),
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false
                });

                if (item.Kind == AnnotationToolKind.Arrow)
                {
                    var angle = Math.Atan2(y2 - y1, x2 - x1);
                    var headLen = Math.Max(10.0, item.StrokeWidth * 4.0);
                    const double spread = Math.PI / 6.0;
                    slot.Interactive.Children.Add(new Line
                    {
                        X1 = x2, Y1 = y2,
                        X2 = x2 - headLen * Math.Cos(angle - spread),
                        Y2 = y2 - headLen * Math.Sin(angle - spread),
                        Stroke = brush,
                        StrokeThickness = Math.Max(1.5, item.StrokeWidth),
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        IsHitTestVisible = false
                    });
                    slot.Interactive.Children.Add(new Line
                    {
                        X1 = x2, Y1 = y2,
                        X2 = x2 - headLen * Math.Cos(angle + spread),
                        Y2 = y2 - headLen * Math.Sin(angle + spread),
                        Stroke = brush,
                        StrokeThickness = Math.Max(1.5, item.StrokeWidth),
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        IsHitTestVisible = false
                    });
                }
                break;
            }

            case AnnotationToolKind.Ink:
            case AnnotationToolKind.Signature:
            {
                var brush = new SolidColorBrush(color);
                foreach (var stroke in item.Strokes)
                {
                    if (stroke.Count < 2) continue;
                    var poly = new Polyline
                    {
                        Stroke = brush,
                        StrokeThickness = Math.Max(1.2, item.StrokeWidth),
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        StrokeLineJoin = PenLineJoin.Round,
                        IsHitTestVisible = false
                    };
                    foreach (var p in stroke)
                    {
                        var tp = TransformPoint(p, rotationSteps);
                        poly.Points.Add(new Point(tp.X * slot.LogicalWidth, tp.Y * slot.LogicalHeight));
                    }
                    slot.Interactive.Children.Add(poly);
                }
                break;
            }

            case AnnotationToolKind.TextBox:
            {
                var maxW = Math.Max(40, slot.LogicalWidth - x - 4);
                var padX = 4.5 * ptToDip;
                var padY = 3.0 * ptToDip;
                var tb = new TextBlock
                {
                    Text = item.Text,
                    FontFamily = new FontFamily("Arial"),
                    FontSize = Math.Clamp(item.FontSize, AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize) * ptToDip,
                    Foreground = new SolidColorBrush(color),
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = maxW
                };
                var box = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(225, 255, 253, 240)),
                    BorderBrush = new SolidColorBrush(color),
                    BorderThickness = new Thickness(Math.Max(0.75, 1.0 * ptToDip)),
                    CornerRadius = new CornerRadius(3.0 * ptToDip),
                    Padding = new Thickness(padX, padY, padX, padY),
                    IsHitTestVisible = false,
                    Child = tb
                };
                box.Measure(new Size(maxW + padX * 2.0 + 4.0, double.PositiveInfinity));
                SyncMeasuredTextBounds(slot, item, box.DesiredSize, rotationSteps);
                Canvas.SetLeft(box, x);
                Canvas.SetTop(box, y);
                slot.Interactive.Children.Add(box);
                break;
            }

            case AnnotationToolKind.AddText:
            {
                var maxW = Math.Max(40, slot.LogicalWidth - x - 4);
                var tb = new TextBlock
                {
                    Text = item.Text,
                    FontFamily = new FontFamily("Arial"),
                    FontSize = Math.Clamp(item.FontSize, AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize) * ptToDip,
                    Foreground = new SolidColorBrush(color),
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = maxW,
                    IsHitTestVisible = false
                };
                if (item.BackgroundCoverArgb is uint bgArgb)
                {
                    var cover = new Border
                    {
                        Background = new SolidColorBrush(FromArgb(bgArgb, 1.0)),
                        MinWidth = w,
                        MinHeight = h,
                        IsHitTestVisible = false,
                        Child = tb
                    };
                    cover.Measure(new Size(maxW, double.PositiveInfinity));
                    SyncMeasuredTextBounds(slot, item, cover.DesiredSize, rotationSteps);
                    Canvas.SetLeft(cover, x);
                    Canvas.SetTop(cover, y);
                    slot.Interactive.Children.Add(cover);
                }
                else
                {
                    tb.Measure(new Size(maxW, double.PositiveInfinity));
                    SyncMeasuredTextBounds(slot, item, tb.DesiredSize, rotationSteps);
                    Canvas.SetLeft(tb, x);
                    Canvas.SetTop(tb, y);
                    slot.Interactive.Children.Add(tb);
                }
                break;
            }

            case AnnotationToolKind.Image:
            {
                if (!string.IsNullOrWhiteSpace(item.ImagePath) && File.Exists(item.ImagePath))
                {
                    var img = new Image
                    {
                        Width = w,
                        Height = h,
                        Stretch = Stretch.Fill,
                        Source = new BitmapImage(new Uri(item.ImagePath)),
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(img, x);
                    Canvas.SetTop(img, y);
                    slot.Interactive.Children.Add(img);
                }
                break;
            }

            case AnnotationToolKind.Stamp:
            {
                var stampText = string.IsNullOrWhiteSpace(item.Text) ? "APPROVED" : item.Text.Trim().ToUpperInvariant();
                var border = new Border
                {
                    Width = Math.Max(110, w),
                    Height = Math.Max(32, h),
                    Background = new SolidColorBrush(FromArgb(item.ColorArgb, 0.12)),
                    BorderBrush = new SolidColorBrush(color),
                    BorderThickness = new Thickness(2),
                    CornerRadius = new CornerRadius(4),
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = stampText,
                        FontSize = Math.Clamp(Math.Max(32, h) * 0.42, 10, 22),
                        FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                        Foreground = new SolidColorBrush(color),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                Canvas.SetLeft(border, x);
                Canvas.SetTop(border, y);
                slot.Interactive.Children.Add(border);
                break;
            }

            case AnnotationToolKind.FormMark:
            {
                var glyph = item.FormMarkSymbol switch
                {
                    "cross" => "\u2715",
                    "dot" => "\u25CF",
                    "line" => "\u2500",
                    "box" => "\u25A1",
                    "filledbox" => "\u25A0",
                    _ => "\u2713"
                };
                var mark = new TextBlock
                {
                    Text = glyph,
                    FontSize = Math.Clamp(Math.Max(w, h) * 0.92, 13, 30),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(color),
                    Width = Math.Max(18, w),
                    Height = Math.Max(18, h),
                    TextAlignment = TextAlignment.Center,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(mark, x);
                Canvas.SetTop(mark, y);
                slot.Interactive.Children.Add(mark);
                break;
            }

            case AnnotationToolKind.Link:
            {
                var tip = !string.IsNullOrWhiteSpace(item.LinkUrl)
                    ? $"{item.LinkUrl} (Click in Read mode or Ctrl+Click to open)"
                    : $"Go to page {(item.LinkPageIndex ?? 0) + 1} (Click in Read mode or Ctrl+Click)";

                if (!string.IsNullOrWhiteSpace(item.LinkDisplayText))
                {
                    var maxW = Math.Max(40, slot.LogicalWidth - x - 4);
                    var linkColor = item.ColorArgb == 0xFFFFD400 ? Color.FromArgb(255, 0, 102, 204) : color;
                    var tb = new TextBlock
                    {
                        Text = item.LinkDisplayText,
                        FontFamily = new FontFamily("Arial"),
                        FontSize = Math.Clamp(item.FontSize, AnnotationLimits.MinFontSize, AnnotationLimits.MaxFontSize) * ptToDip,
                        Foreground = new SolidColorBrush(linkColor),
                        TextDecorations = Windows.UI.Text.TextDecorations.Underline,
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = maxW,
                        IsHitTestVisible = false
                    };
                    tb.Measure(new Size(maxW, double.PositiveInfinity));
                    SyncMeasuredTextBounds(slot, item, tb.DesiredSize, rotationSteps);
                    ToolTipService.SetToolTip(tb, tip);
                    Canvas.SetLeft(tb, x);
                    Canvas.SetTop(tb, y);
                    slot.Interactive.Children.Add(tb);
                }
                else if (showEditorGuides)
                {
                    // Blank display text: show subtle hotspot box in Edit/Annotate mode, invisible in Read mode!
                    var frame = new Border
                    {
                        Width = Math.Max(24, w),
                        Height = Math.Max(16, h),
                        Background = new SolidColorBrush(Color.FromArgb(30, 0, 120, 212)),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(190, 0, 120, 212)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(2),
                        IsHitTestVisible = false
                    };
                    ToolTipService.SetToolTip(frame, tip);
                    Canvas.SetLeft(frame, x);
                    Canvas.SetTop(frame, y);
                    slot.Interactive.Children.Add(frame);
                }
                break;
            }

            case AnnotationToolKind.Redact:
            {
                var redact = new Border
                {
                    Width = w,
                    Height = h,
                    Background = new SolidColorBrush(Color.FromArgb(245, 8, 8, 10)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(220, 217, 48, 37)),
                    BorderThickness = new Thickness(1),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(redact, x);
                Canvas.SetTop(redact, y);
                slot.Interactive.Children.Add(redact);
                break;
            }

            case AnnotationToolKind.StickyNote:
            {
                var pin = new Border
                {
                    Width = 24,
                    Height = 24,
                    CornerRadius = new CornerRadius(12),
                    Background = new SolidColorBrush(FromArgb(item.ColorArgb, 0.96)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 168, 120, 0)),
                    BorderThickness = new Thickness(1.5),
                    ManipulationMode = showEditorGuides ? ManipulationModes.None : slot.Interactive.ManipulationMode,
                    Child = new FontIcon
                    {
                        Glyph = "\uE90A",
                        FontSize = 12,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 42, 32, 8)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                ToolTipService.SetToolTip(pin, $"{item.Author}: {item.Text}");
                Canvas.SetLeft(pin, x);
                Canvas.SetTop(pin, y);
                slot.Interactive.Children.Add(pin);
                break;
            }

            case AnnotationToolKind.FileAttachment:
            {
                var pin = new Border
                {
                    Width = 26,
                    Height = 26,
                    CornerRadius = new CornerRadius(13),
                    Background = new SolidColorBrush(Color.FromArgb(245, 232, 243, 255)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0, 120, 212)),
                    BorderThickness = new Thickness(1.5),
                    ManipulationMode = showEditorGuides ? ManipulationModes.None : slot.Interactive.ManipulationMode,
                    Child = new FontIcon
                    {
                        Glyph = "\uE723",
                        FontSize = 13,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 96, 178)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                ToolTipService.SetToolTip(pin, $"Attached: {item.Text} (Click in Read mode to open)");
                Canvas.SetLeft(pin, x);
                Canvas.SetTop(pin, y);
                slot.Interactive.Children.Add(pin);
                break;
            }
        }
    }

    private static void SyncMeasuredTextBounds(PageSlot slot, AnnotationItem item, Size desired, int rotationSteps)
    {
        if (desired.Width <= 1 || desired.Height <= 1 || slot.LogicalWidth <= 10 || slot.LogicalHeight <= 10)
            return;

        // Only update normalized width/height from visual measurement when page is unrotated or 180deg
        var normRot = ((rotationSteps % 4) + 4) % 4;
        var nw = Math.Clamp((desired.Width + 4.0) / slot.LogicalWidth, 0.015, 0.96);
        var nh = Math.Clamp((desired.Height + 2.0) / slot.LogicalHeight, 0.014, 0.92);
        if (normRot is 1 or 3)
            (nw, nh) = (nh, nw);

        item.Bounds = new PdfNormalizedRect(item.Bounds.X, item.Bounds.Y, nw, nh);
    }

    private static void RenderSelectionAdorner(
        PageSlot slot,
        AnnotationItem item,
        int rotationSteps,
        double zoomFactor)
    {
        var r = TransformRect(item.Bounds, rotationSteps);
        var x = r.X * slot.LogicalWidth;
        var y = r.Y * slot.LogicalHeight;
        var w = Math.Max(14, r.Width * slot.LogicalWidth);
        var h = Math.Max(14, r.Height * slot.LogicalHeight);

        var accent = Color.FromArgb(255, 0, 120, 212);
        var cx = x + w * 0.5;
        var cy = y + h * 0.5;
        var hasRotation = Math.Abs(item.RotationDegrees) > 0.05 && AnnotationRotationMath.IsRotatableKind(item.Kind);
        var metrics = TouchPinchArbitration.ComputeAdornerTouchMetrics(zoomFactor, isTouch: true);
        var invZoom = 1.0 / Math.Clamp(zoomFactor, 0.25, 5.0);

        void ApplyAdornerRotation(FrameworkElement fe)
        {
            if (!hasRotation) return;
            var left = Canvas.GetLeft(fe);
            var top = Canvas.GetTop(fe);
            if (double.IsNaN(left)) left = 0;
            if (double.IsNaN(top)) top = 0;
            fe.RenderTransform = new RotateTransform
            {
                Angle = item.RotationDegrees,
                CenterX = cx - left,
                CenterY = cy - top
            };
        }

        // Transparent touch-safe hit surface with ManipulationMode=None so touch-dragging a selected
        // element never triggers ScrollViewer pan; 2-finger pinch still transitions cleanly via RootGrid.
        var dragSurface = new Rectangle
        {
            Tag = SelectionAdornerHitTag,
            Width = w + metrics.DragPad * 2.0,
            Height = h + metrics.DragPad * 2.0,
            Fill = new SolidColorBrush(Colors.Transparent),
            IsHitTestVisible = IsMovableKind(item.Kind),
            ManipulationMode = ManipulationModes.None
        };
        Canvas.SetLeft(dragSurface, x - metrics.DragPad);
        Canvas.SetTop(dragSurface, y - metrics.DragPad);
        ApplyAdornerRotation(dragSurface);
        slot.Interactive.Children.Add(dragSurface);

        var frame = new Rectangle
        {
            Width = w + 4,
            Height = h + 4,
            Stroke = new SolidColorBrush(accent),
            StrokeThickness = 1.5,
            StrokeDashArray = [4, 2],
            IsHitTestVisible = false
        };
        Canvas.SetLeft(frame, x - 2);
        Canvas.SetTop(frame, y - 2);
        ApplyAdornerRotation(frame);
        slot.Interactive.Children.Add(frame);

        // Top-center rotation knob & stem for rotatable elements (zoom-compensated ~56×56 screen-DIP touch target)
        if (AnnotationRotationMath.IsRotatableKind(item.Kind))
        {
            var stemLen = metrics.StemLen;
            var stem = new Line
            {
                X1 = cx,
                Y1 = y - 2,
                X2 = cx,
                Y2 = y - stemLen,
                Stroke = new SolidColorBrush(accent),
                StrokeThickness = 1.4,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(stem, 0);
            Canvas.SetTop(stem, 0);
            ApplyAdornerRotation(stem);
            slot.Interactive.Children.Add(stem);

            var rotVisualSize = Math.Clamp(18.0 * invZoom, 14.0, 32.0);
            var rotHit = new Border
            {
                Tag = SelectionAdornerHitTag,
                Width = metrics.RotHitSize,
                Height = metrics.RotHitSize,
                Background = new SolidColorBrush(Colors.Transparent),
                ManipulationMode = ManipulationModes.None,
                Child = new Border
                {
                    Width = rotVisualSize,
                    Height = rotVisualSize,
                    CornerRadius = new CornerRadius(rotVisualSize * 0.5),
                    Background = new SolidColorBrush(Colors.White),
                    BorderBrush = new SolidColorBrush(accent),
                    BorderThickness = new Thickness(1.6),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false,
                    Child = new FontIcon
                    {
                        Glyph = "\uE7AD",
                        FontSize = Math.Clamp(rotVisualSize * 0.52, 8.5, 16.0),
                        Foreground = new SolidColorBrush(accent),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            };
            ToolTipService.SetToolTip(rotHit, "Drag to rotate (hold Shift for 15° steps)");
            Canvas.SetLeft(rotHit, cx - metrics.RotHitSize * 0.5);
            Canvas.SetTop(rotHit, y - stemLen - metrics.RotHitSize * 0.5);
            ApplyAdornerRotation(rotHit);
            slot.Interactive.Children.Add(rotHit);
        }

        if (!IsResizableKind(item.Kind)) return;

        Point[] corners =
        [
            new Point(x, y),
            new Point(x + w, y),
            new Point(x, y + h),
            new Point(x + w, y + h)
        ];

        var dotSize = Math.Clamp(9.0 * invZoom, 7.5, 18.0);
        foreach (var c in corners)
        {
            // Large invisible zoom-compensated ~52×52 screen-DIP touch target around each visible resize dot
            var handleHit = new Border
            {
                Tag = SelectionAdornerHitTag,
                Width = metrics.HandleHitSize,
                Height = metrics.HandleHitSize,
                Background = new SolidColorBrush(Colors.Transparent),
                ManipulationMode = ManipulationModes.None,
                Child = new Ellipse
                {
                    Width = dotSize,
                    Height = dotSize,
                    Fill = new SolidColorBrush(Colors.White),
                    Stroke = new SolidColorBrush(accent),
                    StrokeThickness = 1.8,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false
                }
            };
            Canvas.SetLeft(handleHit, c.X - metrics.HandleHitSize * 0.5);
            Canvas.SetTop(handleHit, c.Y - metrics.HandleHitSize * 0.5);
            ApplyAdornerRotation(handleHit);
            slot.Interactive.Children.Add(handleHit);
        }
    }

    private static bool ShouldForceVisualRefresh(PageSlot slot, ReadingTheme theme, int rotation) =>
        slot.LastRenderedWidth == 0 ||
        slot.LastRenderedTheme != theme ||
        slot.LastRenderedRotation != rotation;

    private void OnCacheReplaced(ViewportPageCache oldCache, ViewportPageCache newCache)
    {
        oldCache.PageEvicted -= OnCachePageEvicted;
        newCache.PageEvicted += OnCachePageEvicted;
        _lastScrollFirstVisible = -1;
        _lastScrollLastVisible = -1;
        _highlightsVersion++;
    }

    private void OnCachePageEvicted(int pageIdx)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            ClearSlotImage(pageIdx);
            return;
        }
        DispatcherQueue.TryEnqueue(() => ClearSlotImage(pageIdx));
    }

    private void ClearSlotImage(int pageIdx)
    {
        if ((uint)pageIdx >= (uint)_slots.Count) return;
        var slot = _slots[pageIdx];
        slot.Image.Source = null;
        slot.CancelPendingRenders();
        slot.RegionSurface.ClearTiles();
        slot.LastRenderedWidth = 0;
        slot.LastRegionRect = default;
        slot.LastRegionFullWidthPx = 0;
        slot.LastHighlightsVersion = -1;
    }

    private static void ClearSlotRegion(PageSlot slot)
    {
        slot.CancelPendingRegionRenders();
        slot.RegionSurface.ClearTiles();
        slot.LastRegionRect = default;
        slot.LastRegionFullWidthPx = 0;
    }

    private Task RefreshZoomedRegionsAsync()
    {
        var vm = _viewModel;
        if (vm is null || _slots.Count == 0 || vm.LayoutMode == PageLayoutMode.Reflow || vm.CropMargins)
            return Task.CompletedTask;
        if (PowerEfficiencyService.CurrentMode == AppPowerMode.Suspended)
            return Task.CompletedTask;

        var zoom = ClampZoom(ViewportScroll.ZoomFactor);
        if (zoom <= 1.25f) return Task.CompletedTask;

        var scale = DisplayScaleHelper.GetScaleForElement(this);
        var (first, last) = GetVisiblePageRange();
        if (last < first) return Task.CompletedTask;

        var epoch = Interlocked.Read(ref _renderEpoch);
        var theme = vm.ReadingTheme;
        var palette = vm.CustomColorPalette;
        var rotation = vm.RotationSteps;
        var hideAnnots = vm.HideAnnotations || vm.RenderWithoutPdfAnnotations;

        for (var idx = first; idx <= last; idx++)
        {
            var slot = _slots[idx];
            if (slot.PaperBorder.Child is null)
                slot.PaperBorder.Child = slot.Grid;
            var fullUnboundedWidthPx = DisplayScaleMath.ComputePdfRenderWidthPx(
                slot.LogicalWidth,
                zoom,
                scale,
                minWidthPx: 240,
                maxWidthPx: 16384);
            if (fullUnboundedWidthPx <= RegionRenderMinFullWidthPx)
            {
                ClearSlotRegion(slot);
                continue;
            }
            _ = RenderSlotRegionIfNeededAsync(vm, slot, fullUnboundedWidthPx, theme, palette, rotation, hideAnnots, epoch, force: false);
        }

        return Task.CompletedTask;
    }

    private PdfNormalizedRect? ComputeVisibleSlotNormalizedRect(PageSlot slot, out PdfNormalizedRect paddedRect)
    {
        paddedRect = default;
        var vw = ViewportScroll.ViewportWidth;
        var vh = ViewportScroll.ViewportHeight;
        if (vw <= 10 || vh <= 10 || slot.LogicalWidth <= 10 || slot.LogicalHeight <= 10)
            return null;

        Rect slotInViewport;
        try
        {
            var tl = slot.Grid.TransformToVisual(ViewportScroll).TransformPoint(new Point(0, 0));
            var br = slot.Grid.TransformToVisual(ViewportScroll).TransformPoint(new Point(slot.LogicalWidth, slot.LogicalHeight));
            slotInViewport = new Rect(tl, br);
        }
        catch
        {
            return null;
        }

        if (slotInViewport.Width <= 1 || slotInViewport.Height <= 1)
            return null;

        var ix0 = Math.Max(0, slotInViewport.Left);
        var iy0 = Math.Max(0, slotInViewport.Top);
        var ix1 = Math.Min(vw, slotInViewport.Right);
        var iy1 = Math.Min(vh, slotInViewport.Bottom);
        if (ix1 <= ix0 || iy1 <= iy0)
            return null;

        var vx = Math.Clamp((ix0 - slotInViewport.Left) / slotInViewport.Width, 0.0, 1.0);
        var vy = Math.Clamp((iy0 - slotInViewport.Top) / slotInViewport.Height, 0.0, 1.0);
        var vwN = Math.Clamp((ix1 - ix0) / slotInViewport.Width, 0.0, 1.0 - vx);
        var vhN = Math.Clamp((iy1 - iy0) / slotInViewport.Height, 0.0, 1.0 - vy);

        var padX = Math.Min(0.10, Math.Max(0.04, vwN * 0.15));
        var padY = Math.Min(0.10, Math.Max(0.04, vhN * 0.15));
        var px0 = Math.Clamp(vx - padX, 0.0, 1.0);
        var py0 = Math.Clamp(vy - padY, 0.0, 1.0);
        var px1 = Math.Clamp(vx + vwN + padX, 0.0, 1.0);
        var py1 = Math.Clamp(vy + vhN + padY, 0.0, 1.0);

        paddedRect = new PdfNormalizedRect(px0, py0, Math.Max(0.02, px1 - px0), Math.Max(0.02, py1 - py0));
        return new PdfNormalizedRect(vx, vy, Math.Max(0.01, vwN), Math.Max(0.01, vhN));
    }

    private static bool RectContainsRect(PdfNormalizedRect outer, PdfNormalizedRect inner) =>
        inner.X >= outer.X - 0.002 &&
        inner.Y >= outer.Y - 0.002 &&
        inner.X + inner.Width <= outer.X + outer.Width + 0.002 &&
        inner.Y + inner.Height <= outer.Y + outer.Height + 0.002;

    private Task AcquireRenderSlotAsync(CancellationToken ct)
    {
        lock (_renderLimiterGate)
        {
            var limit = Math.Max(1, PowerEfficiencyService.ActiveMaxRenderConcurrency);
            if (_activeRenderCount < limit)
            {
                _activeRenderCount++;
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (ct.CanBeCanceled)
            {
                var reg = ct.Register(() => tcs.TrySetCanceled(ct));
                _ = tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);
            }
            _renderWaiters.Enqueue(tcs);
            return tcs.Task;
        }
    }

    private void ReleaseRenderSlot()
    {
        TaskCompletionSource? next = null;
        lock (_renderLimiterGate)
        {
            var limit = Math.Max(1, PowerEfficiencyService.ActiveMaxRenderConcurrency);
            while (_renderWaiters.Count > 0 && _activeRenderCount <= limit)
            {
                var candidate = _renderWaiters.Dequeue();
                if (!candidate.Task.IsCompleted)
                {
                    next = candidate;
                    break;
                }
            }

            if (next is null)
            {
                _activeRenderCount = Math.Max(0, _activeRenderCount - 1);
            }
        }

        next?.TrySetResult();
    }

    private async Task RenderSlotRegionIfNeededAsync(
        DocumentTabViewModel vm,
        PageSlot slot,
        int fullWidthPx,
        ReadingTheme theme,
        ReadingColorPalette palette,
        int rotation,
        bool hideAnnotations,
        long epoch,
        bool force)
    {
        if (PowerEfficiencyService.CurrentMode == AppPowerMode.Suspended ||
            _viewModel != vm ||
            vm.CropMargins ||
            !slot.RegionSurface.IsLoaded)
            return;

        var visibleOpt = ComputeVisibleSlotNormalizedRect(slot, out var paddedRect);
        if (visibleOpt is not PdfNormalizedRect visibleRect) return;

        var zoomBucketPx = PdfTiledPageSurface.ComputeZoomBucket(fullWidthPx);
        if (!force &&
            slot.RegionSurface.CachedTileCount > 0 &&
            slot.RegionSurface.ActiveZoomBucketPx == zoomBucketPx &&
            slot.LastRegionTheme == theme &&
            slot.LastRegionPalette == palette &&
            slot.LastRegionRotation == rotation &&
            slot.LastRegionHideAnnotations == hideAnnotations &&
            slot.LastRegionFullWidthPx == zoomBucketPx &&
            RectContainsRect(slot.LastRegionRect, visibleRect))
        {
            return;
        }

        var ct = slot.GetRegionCancellationToken();
        var requestSeq = slot.NextRegionRequestSeq();
        try
        {
            if (ct.IsCancellationRequested ||
                _viewModel != vm ||
                PowerEfficiencyService.CurrentMode == AppPowerMode.Suspended ||
                epoch < Interlocked.Read(ref _renderEpoch) - 1)
                return;

            await slot.RegionSurface.UpdateViewport(
                vm.Session,
                slot.PageIndex,
                zoomBucketPx,
                paddedRect,
                theme,
                palette,
                rotation,
                hideAnnotations,
                AcquireRenderSlotAsync,
                ReleaseRenderSlot,
                ct);

            if (ct.IsCancellationRequested ||
                _viewModel != vm ||
                PowerEfficiencyService.CurrentMode == AppPowerMode.Suspended)
                return;

            if (requestSeq == slot.CurrentRegionRequestSeq &&
                epoch >= slot.LastRegionEpoch &&
                slot.RegionSurface.CachedTileCount > 0)
            {
                slot.LastRegionRect = paddedRect;
                slot.LastRegionFullWidthPx = zoomBucketPx;
                slot.LastRegionTheme = theme;
                slot.LastRegionPalette = palette;
                slot.LastRegionRotation = rotation;
                slot.LastRegionHideAnnotations = hideAnnotations;
                slot.LastRegionEpoch = epoch;
                _idleTrimTimer.Stop();
                _idleTrimTimer.Start();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private async Task RenderSlotAsync(
        DocumentTabViewModel vm,
        PageSlot slot,
        int targetWidthPx,
        ReadingTheme theme,
        ReadingColorPalette palette,
        int rotation,
        bool cropMargins,
        bool hideAnnotations,
        long epoch,
        bool computeLuminanceGrid,
        bool isOomRetry = false)
    {
        var cts = slot.ReplacePendingRenderCts();
        var ct = cts.Token;
        var entered = false;
        try
        {
            if (PowerEfficiencyService.CurrentMode == AppPowerMode.Suspended)
                return;

            await AcquireRenderSlotAsync(ct);
            entered = true;

            if (ct.IsCancellationRequested ||
                _viewModel != vm ||
                PowerEfficiencyService.CurrentMode == AppPowerMode.Suspended ||
                epoch < Interlocked.Read(ref _renderEpoch) - 2)
                return;

            var bmp = await vm.Cache.GetOrRenderAsync(
                slot.PageIndex,
                targetWidthPx,
                theme,
                rotation,
                ct,
                palette,
                cropMargins,
                hideAnnotations,
                computeLuminanceGrid);
            if (ct.IsCancellationRequested || bmp is null || bmp.IsDisposed || _viewModel != vm) return;

            var (first, last) = GetVisiblePageRange();
            var keepMargin = ClampZoom(ViewportScroll.ZoomFactor) > 1.25f ? 0 : Math.Max(0, PowerEfficiencyService.ActivePrefetchMargin);
            if (slot.PageIndex < first - keepMargin || slot.PageIndex > last + keepMargin)
                return;

            var pxW = bmp.PixelWidth;
            var pxH = bmp.PixelHeight;
            var lumGrid = bmp.LuminanceGrid;

            var wb = new WriteableBitmap(pxW, pxH);
            bool copied;
            using (var pixelStream = wb.PixelBuffer.AsStream())
            {
                copied = bmp.TryCopyPixelsTo(pixelStream);
            }
            if (!copied)
                return;

            wb.Invalidate();

            // Release the duplicate CPU-side BGRA buffer now that WriteableBitmap owns the pixels.
            vm.Cache.ReleasePagePixelBuffer(slot.PageIndex, bmp);

            if (_viewModel == vm && (epoch >= slot.LastEpoch || slot.Image.Source is null))
            {
                slot.Image.Source = wb;
                slot.LastRenderedWidth = pxW;
                slot.LastRenderedTheme = theme;
                slot.LastRenderedRotation = rotation;
                slot.LastEpoch = epoch;
                if (lumGrid is not null)
                    slot.LuminanceGrid = lumGrid;
                UpdateOverlayScrollbarContrast();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (OutOfMemoryException)
        {
            if (!isOomRetry && targetWidthPx > 640)
            {
                _ = RenderSlotAsync(vm, slot, Math.Max(480, targetWidthPx / 2), theme, palette, rotation, cropMargins, hideAnnotations, epoch, computeLuminanceGrid, isOomRetry: true);
            }
        }
        catch
        {
        }
        finally
        {
            if (entered)
                ReleaseRenderSlot();
            slot.ClearPendingRenderCtsIfMatch(cts);
            cts.Dispose();
        }
    }

    private void RedrawAllVisibleHighlights()
    {
        var vm = _viewModel;
        if (vm is null || _slots.Count == 0 || vm.LayoutMode == PageLayoutMode.Reflow) return;

        RedrawTextSelection();
        var version = ++_highlightsVersion;
        var (first, last) = GetVisiblePageRange();
        for (var i = Math.Max(0, first - 1); i <= Math.Min(_slots.Count - 1, last + 1); i++)
            DrawHighlightsForSlot(_slots[i], vm, version);
    }

    private bool _selectedTextHasSuspectEncoding;

    public void ClearTextSelection()
    {
        ResetTextSelectionDragState();
        _textSelectionCreatedByCurrentTouch = false;
        TextSelectionContextMenuDismissRequested?.Invoke();
        var prevPage = _textSelectPageIndex;
        _textSelectPageIndex = -1;
        _textSelectLineRects = [];
        _selectedText = string.Empty;
        _selectedTextHasSuspectEncoding = false;
        if (prevPage >= 0 && prevPage < _slots.Count)
            _slots[prevPage].TextSelection.Children.Clear();
    }

    public bool CopySelectedText()
    {
        if (!HasTextSelection) return false;
        if (_viewModel is not null && !_viewModel.Permissions.CanCopyOrExtract)
        {
            CopyRestricted?.Invoke();
            return false;
        }
        try
        {
            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetText(_selectedText);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            if (_selectedTextHasSuspectEncoding)
                SuspectTextEncodingCopied?.Invoke();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool SelectAllTextOnCurrentPage()
    {
        var vm = _viewModel;
        if (vm is null || vm.ActiveMode == AppWorkspaceMode.Organize || vm.LayoutMode == PageLayoutMode.Reflow)
            return false;
        var pageIndex = Math.Clamp(vm.CurrentPageNumber - 1, 0, Math.Max(0, vm.PageCount - 1));
        if ((uint)pageIndex >= (uint)_slots.Count) return false;

        var res = vm.Session.GetTextSelection(pageIndex, 0, 0, 1, 1, preserveLineBreaks: true);
        if (res.LineRects.Count == 0 || string.IsNullOrEmpty(res.SelectedText))
        {
            ClearTextSelection();
            return false;
        }

        ApplyTextSelection(pageIndex, new NormalizedPoint(0, 0), new NormalizedPoint(1, 1), res);
        return true;
    }

    private void ResetTextSelectionDragState()
    {
        _textSelectThrottleTimer.Stop();
        _textSelectAutoScrollTimer.Stop();
        _hasPendingTextSelectEnd = false;
        _hasLastTextSelectViewportPos = false;
        _textSelectSlot = null;
        _textSelectPointerId = null;
        _textSelectDragging = false;
        _textSelectWordSnap = false;
        _textSelectHandleDragMode = 0;
    }

    private void BeginTextSelectionHandleDrag(PageSlot slot, int handleMode, Point pos, NormalizedPoint normPt, Pointer pointer)
    {
        if (!HasTextSelection || _textSelectPageIndex != slot.PageIndex || _textSelectLineRects.Count == 0)
            return;

        CancelTouchLongPress();
        TextSelectionContextMenuDismissRequested?.Invoke();
        var firstRaw = _textSelectLineRects[0];
        var lastRaw = _textSelectLineRects[^1];
        var fixedNorm = handleMode == 1
            ? new NormalizedPoint(lastRaw.X + lastRaw.Width, lastRaw.Y + lastRaw.Height * 0.5)
            : new NormalizedPoint(firstRaw.X, firstRaw.Y + firstRaw.Height * 0.5);

        _linkClickSlot = null;
        _textSelectSlot = slot;
        _textSelectPointerId = pointer.PointerId;
        _textSelectStartLocal = pos;
        _textSelectDragStartNorm = fixedNorm;
        _textSelectDragEndNorm = normPt;
        _textSelectDragging = true;
        _textSelectWordSnap = false;
        _textSelectHandleDragMode = handleMode;
        _hasPendingTextSelectEnd = false;
        slot.Grid.CancelDirectManipulations();
        slot.Grid.CapturePointer(pointer);
    }

    private void UpdateTextSelectAutoScrollTimerState()
    {
        if (!_textSelectDragging || !_hasLastTextSelectViewportPos || _textSelectSlot is null)
        {
            if (_textSelectAutoScrollTimer.IsRunning) _textSelectAutoScrollTimer.Stop();
            return;
        }

        const double edgeMargin = 56.0;
        var vpW = ViewportScroll.ViewportWidth;
        var vpH = ViewportScroll.ViewportHeight;
        var nearY = _lastTextSelectViewportPos.Y < edgeMargin || _lastTextSelectViewportPos.Y > vpH - edgeMargin;
        var nearX = ViewportScroll.ScrollableWidth > 1 &&
            (_lastTextSelectViewportPos.X < edgeMargin || _lastTextSelectViewportPos.X > vpW - edgeMargin);

        if (nearY || nearX)
        {
            if (!_textSelectAutoScrollTimer.IsRunning) _textSelectAutoScrollTimer.Start();
        }
        else if (_textSelectAutoScrollTimer.IsRunning)
        {
            _textSelectAutoScrollTimer.Stop();
        }
    }

    private void OnTextSelectAutoScrollTick()
    {
        var vm = _viewModel;
        var slot = _textSelectSlot;
        if (vm is null || slot is null || !_textSelectDragging || !_hasLastTextSelectViewportPos || _isTwoFingerGesture || _touchContacts.Count >= 2)
        {
            _textSelectAutoScrollTimer.Stop();
            return;
        }

        const double edgeMargin = 56.0;
        var vpW = ViewportScroll.ViewportWidth;
        var vpH = ViewportScroll.ViewportHeight;
        double dx = 0.0, dy = 0.0;

        if (_lastTextSelectViewportPos.Y < edgeMargin)
        {
            var t = Math.Clamp((edgeMargin - _lastTextSelectViewportPos.Y) / edgeMargin, 0.15, 1.5);
            dy = -(6.0 + 18.0 * t);
        }
        else if (_lastTextSelectViewportPos.Y > vpH - edgeMargin)
        {
            var t = Math.Clamp((_lastTextSelectViewportPos.Y - (vpH - edgeMargin)) / edgeMargin, 0.15, 1.5);
            dy = 6.0 + 18.0 * t;
        }

        if (ViewportScroll.ScrollableWidth > 1)
        {
            if (_lastTextSelectViewportPos.X < edgeMargin)
            {
                var t = Math.Clamp((edgeMargin - _lastTextSelectViewportPos.X) / edgeMargin, 0.15, 1.5);
                dx = -(6.0 + 14.0 * t);
            }
            else if (_lastTextSelectViewportPos.X > vpW - edgeMargin)
            {
                var t = Math.Clamp((_lastTextSelectViewportPos.X - (vpW - edgeMargin)) / edgeMargin, 0.15, 1.5);
                dx = 6.0 + 14.0 * t;
            }
        }

        if (Math.Abs(dx) < 0.1 && Math.Abs(dy) < 0.1)
        {
            _textSelectAutoScrollTimer.Stop();
            return;
        }

        var curH = ViewportScroll.HorizontalOffset;
        var curV = ViewportScroll.VerticalOffset;
        var newH = Math.Clamp(curH + dx, 0, Math.Max(0, ViewportScroll.ScrollableWidth));
        var newV = Math.Clamp(curV + dy, 0, Math.Max(0, ViewportScroll.ScrollableHeight));

        if (Math.Abs(newH - curH) < 0.1 && Math.Abs(newV - curV) < 0.1)
            return;

        ViewportScroll.ChangeView(newH, newV, null, disableAnimation: true);

        try
        {
            var cur = ViewportScroll.TransformToVisual(slot.Grid).TransformPoint(_lastTextSelectViewportPos);
            cur = new Point(Math.Clamp(cur.X, 0, slot.LogicalWidth), Math.Clamp(cur.Y, 0, slot.LogicalHeight));
            var queryY = _textSelectHandleDragMode != 0 ? Math.Clamp(cur.Y - 6.0, 0, slot.LogicalHeight) : cur.Y;
            var endNorm = ToUnrotatedNormalized(cur.X / slot.LogicalWidth, queryY / slot.LogicalHeight, vm.RotationSteps);
            _textSelectDragEndNorm = endNorm;
            UpdateTextSelectionRange(slot, _textSelectDragStartNorm, endNorm, expandToWord: _textSelectWordSnap, preserveOnEmpty: true);
        }
        catch { }
    }

    private void RestoreTextSelectionContextMenuIfVisible()
    {
        if (!HasTextSelection || _textSelectSlot is not null || _isTwoFingerGesture)
            return;
        if (_textSelectPageIndex < 0 || _textSelectPageIndex >= _slots.Count)
            return;
        RequestTextSelectionContextMenu(_slots[_textSelectPageIndex]);
    }

    private void ArmTouchLongPress(PageSlot slot, Pointer pointer, Point startLocal, NormalizedPoint normPt, AnnotationItem? annotation = null)
    {
        CancelTouchLongPress();
        _touchLongPressSlot = slot;
        _touchLongPressPointerId = pointer.PointerId;
        _touchLongPressPointer = pointer;
        _touchLongPressStartLocal = startLocal;
        _touchLongPressNorm = normPt;
        _touchLongPressAnnotation = annotation;
        _touchLongPressTimer.Start();
    }

    private void CancelTouchLongPress()
    {
        _touchLongPressTimer.Stop();
        _touchLongPressSlot = null;
        _touchLongPressPointerId = null;
        _touchLongPressPointer = null;
        _touchLongPressAnnotation = null;
    }

    private void OnTouchLongPressTick()
    {
        var vm = _viewModel;
        var slot = _touchLongPressSlot;
        var pid = _touchLongPressPointerId;
        var ptr = _touchLongPressPointer;
        var startLocal = _touchLongPressStartLocal;
        var normPt = _touchLongPressNorm;
        var annot = _touchLongPressAnnotation;
        CancelTouchLongPress();

        if (vm is null || slot is null || !pid.HasValue || ptr is null)
            return;
        if (_isTwoFingerGesture || _touchContacts.Count != 1 || !_touchContacts.ContainsKey(pid.Value))
            return;
        if (vm.ActiveAnnotationTool != AnnotationToolKind.None)
            return;

        // 1. Snappy 350ms touch hold on an annotation opens its right-click context menu immediately
        //    without requiring the user to lift their finger first.
        if (annot is not null && !vm.HideAnnotations && vm.AnnotationsStore.Items.Contains(annot))
        {
            _suppressTouchCaptureLossRemoval = true;
            try
            {
                if (_drawingSlot is not null && _activePointerDeviceType == PointerDeviceType.Touch && !_manipulatedMoved)
                {
                    var drawSlot = _drawingSlot;
                    ResetDrawingState();
                    drawSlot.Grid.ReleasePointerCaptures();
                }
                slot.Grid.CancelDirectManipulations();
                ViewportScroll.CancelDirectManipulations();
            }
            finally
            {
                _suppressTouchCaptureLossRemoval = false;
            }

            // Clear touch contacts before opening the MenuFlyout popup because the popup intercepts
            // PointerReleased and would otherwise leave a stale contact blocking subsequent taps.
            ClearAllTouchContactsAfterPopup();

            vm.CurrentPageNumber = Math.Clamp(slot.PageIndex + 1, 1, Math.Max(1, vm.PageCount));
            vm.SelectedAnnotation = annot;
            _suppressTouchRightTappedUntilTicks = Environment.TickCount64 + 1200;
            AnnotationContextMenuRequested?.Invoke(annot, slot.Grid, startLocal);
            return;
        }

        // 2. In Read / Annotate / Convert modes, select the PDF word under the finger when present;
        //    otherwise (blank space or Edit mode), open the page right-click context menu immediately.
        if (vm.ActiveMode is AppWorkspaceMode.Read or AppWorkspaceMode.Annotate or AppWorkspaceMode.Convert &&
            TrySelectWordAt(slot, normPt))
        {
            _textSelectionCreatedByCurrentTouch = true;
            ResetTouchTextTapTracking();
            _linkClickSlot = null;
            vm.CurrentPageNumber = Math.Clamp(slot.PageIndex + 1, 1, Math.Max(1, vm.PageCount));
            if (vm.SelectedAnnotation is not null)
                vm.SelectedAnnotation = null;

            _textSelectSlot = slot;
            _textSelectPointerId = pid.Value;
            _textSelectStartLocal = startLocal;
            _textSelectDragStartNorm = normPt;
            _textSelectDragEndNorm = normPt;
            _textSelectDragging = false;
            _textSelectWordSnap = true;
            _textSelectHandleDragMode = 0;
            _hasPendingTextSelectEnd = false;
            slot.Grid.CancelDirectManipulations();
            slot.Grid.CapturePointer(ptr);
            return;
        }

        if (vm.ActiveMode is AppWorkspaceMode.Read or AppWorkspaceMode.Annotate or AppWorkspaceMode.Edit or AppWorkspaceMode.Convert)
        {
            ResetTouchTextTapTracking();
            _linkClickSlot = null;
            slot.Grid.CancelDirectManipulations();
            ViewportScroll.CancelDirectManipulations();
            ClearAllTouchContactsAfterPopup();
            vm.CurrentPageNumber = Math.Clamp(slot.PageIndex + 1, 1, Math.Max(1, vm.PageCount));
            _suppressTouchRightTappedUntilTicks = Environment.TickCount64 + 1200;
            PageContextMenuRequested?.Invoke(slot.PageIndex, slot.Grid, startLocal);
        }
    }

    private int HitTestTextSelectionHandle(PageSlot slot, Point pos, int rotationSteps, bool isTouch)
    {
        if (!HasTextSelection || _textSelectPageIndex != slot.PageIndex || _textSelectLineRects.Count == 0)
            return 0;

        var firstTr = TransformRect(_textSelectLineRects[0], rotationSteps);
        var lastTr = TransformRect(_textSelectLineRects[^1], rotationSteps);
        var startCenter = new Point(
            firstTr.X * slot.LogicalWidth,
            firstTr.Y * slot.LogicalHeight + Math.Max(4, firstTr.Height * slot.LogicalHeight) + 6.0);
        var endCenter = new Point(
            (lastTr.X + lastTr.Width) * slot.LogicalWidth,
            lastTr.Y * slot.LogicalHeight + Math.Max(4, lastTr.Height * slot.LogicalHeight) + 6.0);

        var r = isTouch ? 42.0 : 14.0;
        var rSq = r * r;
        var dStartSq = (pos.X - startCenter.X) * (pos.X - startCenter.X) + (pos.Y - startCenter.Y) * (pos.Y - startCenter.Y);
        var dEndSq = (pos.X - endCenter.X) * (pos.X - endCenter.X) + (pos.Y - endCenter.Y) * (pos.Y - endCenter.Y);

        if (dStartSq <= rSq && dEndSq <= rSq)
            return dStartSq <= dEndSq ? 1 : 2;
        if (dStartSq <= rSq) return 1;
        if (dEndSq <= rSq) return 2;
        return 0;
    }

    private void RequestTextSelectionContextMenu(PageSlot slot)
    {
        var vm = _viewModel;
        if (vm is null || !HasTextSelection || _textSelectPageIndex != slot.PageIndex || _textSelectLineRects.Count == 0)
            return;
        if (_textSelectSlot is not null)
            return;

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var raw in _textSelectLineRects)
        {
            var tr = TransformRect(raw, vm.RotationSteps);
            var rx1 = tr.X * slot.LogicalWidth;
            var ry1 = tr.Y * slot.LogicalHeight;
            var rx2 = (tr.X + tr.Width) * slot.LogicalWidth;
            var ry2 = (tr.Y + tr.Height) * slot.LogicalHeight;
            if (rx1 < minX) minX = rx1;
            if (ry1 < minY) minY = ry1;
            if (rx2 > maxX) maxX = rx2;
            if (ry2 > maxY) maxY = ry2;
        }

        var midX = Math.Clamp((minX + maxX) * 0.5, 16, Math.Max(16, slot.LogicalWidth - 16));
        var midY = Math.Clamp((minY + maxY) * 0.5, 16, Math.Max(16, slot.LogicalHeight - 16));

        // Build an ExclusionRect covering the entire highlighted text + bottom start/end handles
        // so WinUI 3 never places the MenuFlyout on top of the selection.
        var exclX = Math.Max(0, minX - 12.0);
        var exclY = Math.Max(0, minY - 12.0);
        var exclW = Math.Max(4.0, Math.Min(slot.LogicalWidth - exclX, (maxX - minX) + 24.0));
        var exclH = Math.Max(4.0, Math.Min(slot.LogicalHeight - exclY, (maxY - minY) + 42.0));
        var exclusionRect = new Rect(exclX, exclY, exclW, exclH);

        var placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Top;
        var anchorX = midX;
        double anchorY;

        try
        {
            var topInViewport = slot.Grid.TransformToVisual(ViewportScroll).TransformPoint(new Point(midX, minY));
            var botInViewport = slot.Grid.TransformToVisual(ViewportScroll).TransformPoint(new Point(midX, maxY));
            var rightInViewport = slot.Grid.TransformToVisual(ViewportScroll).TransformPoint(new Point(maxX, midY));
            var leftInViewport = slot.Grid.TransformToVisual(ViewportScroll).TransformPoint(new Point(minX, midY));

            if (botInViewport.Y < 0 || topInViewport.Y > ViewportScroll.ViewportHeight)
                return;

            const double menuHeightEst = 230.0;
            const double menuWidthEst = 230.0;

            if (topInViewport.Y >= menuHeightEst)
            {
                placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Top;
                anchorY = Math.Clamp(minY - 14.0, 8, Math.Max(8, slot.LogicalHeight - 8));
            }
            else if (ViewportScroll.ViewportHeight - botInViewport.Y >= menuHeightEst + 36.0)
            {
                placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom;
                anchorY = Math.Clamp(maxY + 34.0, 8, Math.Max(8, slot.LogicalHeight - 8));
            }
            else if (ViewportScroll.ViewportWidth - rightInViewport.X >= menuWidthEst)
            {
                placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Right;
                anchorX = Math.Clamp(maxX + 16.0, 8, Math.Max(8, slot.LogicalWidth - 8));
                anchorY = midY;
            }
            else if (leftInViewport.X >= menuWidthEst)
            {
                placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Left;
                anchorX = Math.Clamp(minX - 16.0, 8, Math.Max(8, slot.LogicalWidth - 8));
                anchorY = midY;
            }
            else
            {
                placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom;
                anchorY = Math.Clamp(maxY + 34.0, 8, Math.Max(8, slot.LogicalHeight - 8));
            }
        }
        catch
        {
            placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Top;
            anchorY = Math.Clamp(minY - 14.0, 8, Math.Max(8, slot.LogicalHeight - 8));
        }

        var menuPos = new Point(anchorX, anchorY);
        var pageIndex = slot.PageIndex;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_viewModel is null || !HasTextSelection || _textSelectPageIndex != pageIndex || _textSelectSlot is not null)
                return;

            // Anchor the flyout on RootGrid (outside ViewportScroll) so opening/closing the menu
            // never restores focus to slot.Grid inside ViewportScroll and scrolls to the top of the page.
            UIElement target = RootGrid;
            var targetPos = menuPos;
            var targetExclusion = exclusionRect;
            try
            {
                var toRoot = slot.Grid.TransformToVisual(RootGrid);
                targetPos = toRoot.TransformPoint(menuPos);
                var exclTl = toRoot.TransformPoint(new Point(exclusionRect.X, exclusionRect.Y));
                var exclBr = toRoot.TransformPoint(new Point(exclusionRect.X + exclusionRect.Width, exclusionRect.Y + exclusionRect.Height));
                targetExclusion = new Rect(
                    Math.Min(exclTl.X, exclBr.X),
                    Math.Min(exclTl.Y, exclBr.Y),
                    Math.Max(4.0, Math.Abs(exclBr.X - exclTl.X)),
                    Math.Max(4.0, Math.Abs(exclBr.Y - exclTl.Y)));
            }
            catch
            {
                target = slot.Grid;
            }

            TextSelectionContextMenuRequested?.Invoke(pageIndex, target, targetPos, placement, targetExclusion);
        });
    }

    private void FlushPendingTextSelection()
    {
        if (!_hasPendingTextSelectEnd || _textSelectSlot is null) return;
        _hasPendingTextSelectEnd = false;
        UpdateTextSelectionRange(_textSelectSlot, _textSelectDragStartNorm, _textSelectDragEndNorm, expandToWord: _textSelectWordSnap, preserveOnEmpty: true);
    }

    private void UpdateTextSelectionRange(PageSlot slot, NormalizedPoint startNorm, NormalizedPoint endNorm, bool expandToWord = false, bool preserveOnEmpty = false)
    {
        var vm = _viewModel;
        if (vm is null) return;
        _lastTextSelectQueryTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        var res = vm.Session.GetTextSelection(slot.PageIndex, startNorm.X, startNorm.Y, endNorm.X, endNorm.Y, preserveLineBreaks: true, expandToWord: expandToWord);
        if (res.LineRects.Count == 0 || string.IsNullOrEmpty(res.SelectedText))
        {
            if (preserveOnEmpty && HasTextSelection && _textSelectPageIndex == slot.PageIndex)
                return;

            if (_textSelectPageIndex >= 0 && _textSelectPageIndex < _slots.Count)
                _slots[_textSelectPageIndex].TextSelection.Children.Clear();
            _textSelectPageIndex = -1;
            _textSelectLineRects = [];
            _selectedText = string.Empty;
            return;
        }

        ApplyTextSelection(slot.PageIndex, startNorm, endNorm, res);
    }

    private bool TrySelectWordAt(PageSlot slot, NormalizedPoint normPt)
    {
        var vm = _viewModel;
        if (vm is null) return false;
        var res = vm.Session.GetTextSelection(slot.PageIndex, normPt.X, normPt.Y, normPt.X, normPt.Y, preserveLineBreaks: true, expandToWord: true);
        if (res.LineRects.Count == 0 || string.IsNullOrEmpty(res.SelectedText))
            return false;

        ApplyTextSelection(slot.PageIndex, normPt, normPt, res);
        return true;
    }

    private void ApplyTextSelection(int pageIndex, NormalizedPoint startNorm, NormalizedPoint endNorm, PdfTextSelectionResult result)
    {
        var prevPage = _textSelectPageIndex;
        if (prevPage >= 0 && prevPage != pageIndex && prevPage < _slots.Count)
            _slots[prevPage].TextSelection.Children.Clear();

        _textSelectPageIndex = pageIndex;
        _textSelectStartNorm = startNorm;
        _textSelectEndNorm = endNorm;
        _textSelectLineRects = [.. result.LineRects];
        _selectedText = result.SelectedText;
        _selectedTextHasSuspectEncoding = result.HasSuspectTextEncoding;
        RedrawTextSelection();
    }

    private void RedrawTextSelection()
    {
        var vm = _viewModel;
        if (vm is null || _textSelectPageIndex < 0 || _textSelectPageIndex >= _slots.Count)
            return;

        var slot = _slots[_textSelectPageIndex];
        var canvas = slot.TextSelection;
        canvas.Children.Clear();
        if (_textSelectLineRects.Count == 0) return;

        var accent = Color.FromArgb(255, 0, 120, 212);
        if (Application.Current?.Resources.TryGetValue("SystemAccentColor", out var obj) == true && obj is Color c)
            accent = c;
        var fill = new SolidColorBrush(Color.FromArgb(82, accent.R, accent.G, accent.B));

        foreach (var raw in _textSelectLineRects)
        {
            var tr = TransformRect(raw, vm.RotationSteps);
            var rect = new Rectangle
            {
                Width = Math.Max(2, tr.Width * slot.LogicalWidth),
                Height = Math.Max(4, tr.Height * slot.LogicalHeight),
                Fill = fill,
                RadiusX = 1.5,
                RadiusY = 1.5,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(rect, tr.X * slot.LogicalWidth);
            Canvas.SetTop(rect, tr.Y * slot.LogicalHeight);
            canvas.Children.Add(rect);
        }

        var firstTr = TransformRect(_textSelectLineRects[0], vm.RotationSteps);
        var lastTr = TransformRect(_textSelectLineRects[^1], vm.RotationSteps);
        var handleBrush = new SolidColorBrush(accent);
        var handleStroke = new SolidColorBrush(Colors.White);
        AddSelectionHandle(slot, canvas, 1, firstTr.X * slot.LogicalWidth, firstTr.Y * slot.LogicalHeight, Math.Max(4, firstTr.Height * slot.LogicalHeight), handleBrush, handleStroke);
        AddSelectionHandle(slot, canvas, 2, (lastTr.X + lastTr.Width) * slot.LogicalWidth, lastTr.Y * slot.LogicalHeight, Math.Max(4, lastTr.Height * slot.LogicalHeight), handleBrush, handleStroke);
    }

    private void AddSelectionHandle(PageSlot slot, Canvas canvas, int handleMode, double x, double y, double lineHeight, Brush fill, Brush stroke)
    {
        const double knobSize = 14.0;
        const double touchHitSize = 52.0;

        var stem = new Rectangle
        {
            Width = 2.0,
            Height = lineHeight + 2.0,
            Fill = fill,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(stem, x - 1.0);
        Canvas.SetTop(stem, y);
        canvas.Children.Add(stem);

        var knob = new Ellipse
        {
            Width = knobSize,
            Height = knobSize,
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = 1.5,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(knob, x - knobSize * 0.5);
        Canvas.SetTop(knob, y + lineHeight);
        canvas.Children.Add(knob);

        // Large transparent hit target with ManipulationMode=None so touch drags on handles
        // never trigger ScrollViewer panning and are easy to grab on touchscreens.
        var hitTarget = new Ellipse
        {
            Width = touchHitSize,
            Height = touchHitSize,
            Fill = new SolidColorBrush(Colors.Transparent),
            IsHitTestVisible = true,
            ManipulationMode = ManipulationModes.None
        };
        Canvas.SetLeft(hitTarget, x - touchHitSize * 0.5);
        Canvas.SetTop(hitTarget, y + lineHeight + knobSize * 0.5 - touchHitSize * 0.5);
        hitTarget.PointerPressed += (_, e) =>
        {
            var vm = _viewModel;
            if (vm is null) return;
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
            {
                PruneStaleTouchContacts();
                _lastPageSlotTouchPointerId = e.Pointer.PointerId;
                if (TouchPinchArbitration.ShouldIgnoreSingleFingerTouchStart(
                        _activePenDown,
                        _isTwoFingerGesture,
                        _touchContacts.Count,
                        _touchContacts.ContainsKey(e.Pointer.PointerId)))
                    return;
            }
            var pt = e.GetCurrentPoint(slot.Grid);
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
                return;
            var pos = pt.Position;
            var normPt = ToUnrotatedNormalized(
                Math.Clamp(pos.X / Math.Max(1.0, slot.LogicalWidth), 0, 1),
                Math.Clamp(pos.Y / Math.Max(1.0, slot.LogicalHeight), 0, 1),
                vm.RotationSteps);
            BeginTextSelectionHandleDrag(slot, handleMode, pos, normPt, e.Pointer);
            e.Handled = true;
        };
        canvas.Children.Add(hitTarget);
    }

    private static void DrawHighlightsForSlot(PageSlot slot, DocumentTabViewModel vm, long highlightsVersion)
    {
        if (slot.LastHighlightsVersion == highlightsVersion)
            return;
        slot.LastHighlightsVersion = highlightsVersion;
        slot.Highlights.Children.Clear();

        if (vm.SearchMatches.Count > 0)
        {
            var activeIdx = vm.ActiveSearchMatchIndex;
            var normalFill = new SolidColorBrush(Color.FromArgb(105, 255, 214, 0));
            var activeFill = new SolidColorBrush(Color.FromArgb(165, 255, 140, 0));
            var activeStroke = new SolidColorBrush(Color.FromArgb(230, 217, 92, 0));

            for (var i = 0; i < vm.SearchMatches.Count; i++)
            {
                var match = vm.SearchMatches[i];
                if (match.PageIndex != slot.PageIndex) continue;

                var isActive = i == activeIdx;
                foreach (var rawRect in match.Rects)
                {
                    var r = TransformRect(rawRect, vm.RotationSteps);
                    var rect = new Rectangle
                    {
                        Width = Math.Max(4, r.Width * slot.LogicalWidth),
                        Height = Math.Max(4, r.Height * slot.LogicalHeight),
                        Fill = isActive ? activeFill : normalFill,
                        Stroke = isActive ? activeStroke : null,
                        StrokeThickness = isActive ? 1.5 : 0,
                        RadiusX = 2,
                        RadiusY = 2
                    };
                    Canvas.SetLeft(rect, r.X * slot.LogicalWidth);
                    Canvas.SetTop(rect, r.Y * slot.LogicalHeight);
                    slot.Highlights.Children.Add(rect);
                }
            }
        }

        if (vm.FocusedAnnotation is { } annot && annot.PageIndex == slot.PageIndex && annot.Rect.Width > 0 && annot.Rect.Height > 0)
        {
            var r = TransformRect(annot.Rect, vm.RotationSteps);
            var frame = new Rectangle
            {
                Width = Math.Max(14, r.Width * slot.LogicalWidth),
                Height = Math.Max(14, r.Height * slot.LogicalHeight),
                Fill = new SolidColorBrush(Color.FromArgb(45, 0, 120, 212)),
                Stroke = new SolidColorBrush(Color.FromArgb(230, 0, 120, 212)),
                StrokeThickness = 2,
                RadiusX = 3,
                RadiusY = 3
            };
            Canvas.SetLeft(frame, r.X * slot.LogicalWidth);
            Canvas.SetTop(frame, r.Y * slot.LogicalHeight);
            slot.Highlights.Children.Add(frame);
        }
    }

    private static PdfNormalizedRect TransformRect(PdfNormalizedRect r, int rotationSteps)
    {
        return (((rotationSteps % 4) + 4) % 4) switch
        {
            1 => new PdfNormalizedRect(1.0 - r.Y - r.Height, r.X, r.Height, r.Width),
            2 => new PdfNormalizedRect(1.0 - r.X - r.Width, 1.0 - r.Y - r.Height, r.Width, r.Height),
            3 => new PdfNormalizedRect(r.Y, 1.0 - r.X - r.Width, r.Height, r.Width),
            _ => r
        };
    }

    private static NormalizedPoint TransformPoint(NormalizedPoint p, int rotationSteps)
    {
        return (((rotationSteps % 4) + 4) % 4) switch
        {
            1 => new NormalizedPoint(1.0 - p.Y, p.X, p.Pressure),
            2 => new NormalizedPoint(1.0 - p.X, 1.0 - p.Y, p.Pressure),
            3 => new NormalizedPoint(p.Y, 1.0 - p.X, p.Pressure),
            _ => p
        };
    }

    private static NormalizedPoint ToUnrotatedNormalized(double nx, double ny, int rotationSteps)
    {
        var x = Math.Clamp(nx, 0, 1);
        var y = Math.Clamp(ny, 0, 1);
        return (((rotationSteps % 4) + 4) % 4) switch
        {
            1 => new NormalizedPoint(y, 1.0 - x),
            2 => new NormalizedPoint(1.0 - x, 1.0 - y),
            3 => new NormalizedPoint(1.0 - y, x),
            _ => new NormalizedPoint(x, y)
        };
    }

    private sealed class PageSlot(
        int pageIndex,
        double leftX,
        double topY,
        double logicalWidth,
        double logicalHeight,
        bool isRotatedOdd,
        Border paperBorder,
        Grid grid,
        Image image,
        PdfTiledPageSurface regionSurface,
        Canvas textSelection,
        Canvas highlights,
        Canvas interactive,
        Canvas preview)
    {
        public int PageIndex { get; } = pageIndex;
        public double LeftX { get; } = leftX;
        public double TopY { get; } = topY;
        public double LogicalWidth { get; } = logicalWidth;
        public double LogicalHeight { get; } = logicalHeight;
        public bool IsRotatedOdd { get; } = isRotatedOdd;
        public Border PaperBorder { get; } = paperBorder;
        public Grid Grid { get; } = grid;
        public Image Image { get; } = image;
        public PdfTiledPageSurface RegionSurface { get; } = regionSurface;
        public Canvas TextSelection { get; } = textSelection;
        public Canvas Highlights { get; } = highlights;
        public Canvas Interactive { get; } = interactive;
        public Canvas Preview { get; } = preview;
        public bool InteractivePopulated { get; set; }
        public int LastRenderedWidth { get; set; }
        public ReadingTheme LastRenderedTheme { get; set; } = ReadingTheme.Light;
        public int LastRenderedRotation { get; set; }
        public long LastEpoch { get; set; }
        public PdfNormalizedRect LastRegionRect { get; set; }
        public int LastRegionFullWidthPx { get; set; }
        public ReadingTheme LastRegionTheme { get; set; } = ReadingTheme.Light;
        public ReadingColorPalette LastRegionPalette { get; set; }
        public int LastRegionRotation { get; set; }
        public bool LastRegionHideAnnotations { get; set; }
        public long LastRegionEpoch { get; set; }
        public long LastHighlightsVersion { get; set; } = -1;
        public PageLuminanceGrid? LuminanceGrid { get; set; }

        private CancellationTokenSource? _pendingRenderCts;
        private CancellationTokenSource? _pendingRegionCts;
        private long _regionRequestSeq;

        public long CurrentRegionRequestSeq => Volatile.Read(ref _regionRequestSeq);
        public long NextRegionRequestSeq() => Interlocked.Increment(ref _regionRequestSeq);

        public CancellationTokenSource ReplacePendingRenderCts()
        {
            var next = new CancellationTokenSource();
            var prev = Interlocked.Exchange(ref _pendingRenderCts, next);
            if (prev is not null)
            {
                try { prev.Cancel(); } catch (ObjectDisposedException) { }
            }
            return next;
        }

        public void ClearPendingRenderCtsIfMatch(CancellationTokenSource cts) =>
            Interlocked.CompareExchange(ref _pendingRenderCts, null, cts);

        public CancellationToken GetRegionCancellationToken()
        {
            var existing = Volatile.Read(ref _pendingRegionCts);
            if (existing is not null && !existing.IsCancellationRequested)
                return existing.Token;

            var next = new CancellationTokenSource();
            var prev = Interlocked.CompareExchange(ref _pendingRegionCts, next, existing);
            if (ReferenceEquals(prev, existing))
                return next.Token;

            next.Dispose();
            return prev is not null ? prev.Token : CancellationToken.None;
        }

        public void CancelPendingRegionRenders()
        {
            Interlocked.Increment(ref _regionRequestSeq);
            var r2 = Interlocked.Exchange(ref _pendingRegionCts, null);
            if (r2 is not null)
            {
                try { r2.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        public void CancelPendingRenders()
        {
            var r1 = Interlocked.Exchange(ref _pendingRenderCts, null);
            if (r1 is not null)
            {
                try { r1.Cancel(); } catch (ObjectDisposedException) { }
            }
            CancelPendingRegionRenders();
        }
    }

    // =========================================================================
    // Multi-Touch Gesture Coordinator (2-Finger Scroll & Pinch-Zoom in ALL modes)
    // =========================================================================

    private Point GetTouchPoint(PointerRoutedEventArgs e)
    {
        UIElement target = _viewModel?.LayoutMode == PageLayoutMode.Reflow ? RootGrid : ViewportScroll;
        return e.GetCurrentPoint(target).Position;
    }

    private void PruneStaleTouchContacts()
    {
        if (_touchContacts.Count == 0) return;

        var nowTicks = Environment.TickCount64;
        List<uint>? stale = null;
        foreach (var kvp in _touchContacts)
        {
            var c = kvp.Value;
            // Prune any contact whose pointer is no longer in contact OR that has been silent
            // for > 2.5s outside an active 2-finger gesture (guards against swallowed PointerReleased).
            var idleTooLong = _touchState != TouchGestureState.TwoFingerGesture &&
                              (nowTicks - c.LastActivityTicks) > 2500;
            if (!c.Pointer.IsInContact || idleTooLong)
                (stale ??= []).Add(kvp.Key);
        }

        if (stale is null) return;
        foreach (var id in stale)
            _touchContacts.Remove(id);

        if (_touchContacts.Count == 0)
        {
            _touchState = TouchGestureState.Idle;
            _isTwoFingerGesture = false;
            _usingNativeTwoFingerPinch = false;
            _pinchNeedsRebase = false;
            _preTouchSelectedAnnotation = null;
            _textSelectionCreatedByCurrentTouch = false;
            _pendingTouchTextTapPointerId = null;
            _pendingTouchTextTapPageIndex = -1;
            _lastPageSlotTouchPointerId = null;
            EndManualTwoFingerManipulationOverride();
        }
    }

    private void ClearAllTouchContactsAfterPopup()
    {
        _touchContacts.Clear();
        _touchState = TouchGestureState.Idle;
        _isTwoFingerGesture = false;
        _usingNativeTwoFingerPinch = false;
        _pinchNeedsRebase = false;
        _preTouchSelectedAnnotation = null;
        _lastPageSlotTouchPointerId = null;
        CancelTouchLongPress();
        EndManualTwoFingerManipulationOverride();
    }

    private bool IsInsideOverlayScrollbar(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null && !ReferenceEquals(cur, RootGrid))
        {
            if (ReferenceEquals(cur, OverlayVerticalBarHost) || ReferenceEquals(cur, OverlayHorizontalBarHost))
                return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private bool CanSourceUseNativeDirectManipulation(DependencyObject? source)
    {
        if (source is null) return true;
        DependencyObject? cur = source;
        while (cur is not null && !ReferenceEquals(cur, ViewportScroll) && !ReferenceEquals(cur, RootGrid))
        {
            if (cur is UIElement ui && ui.ManipulationMode == ManipulationModes.None)
                return false;
            if (cur is ScrollViewer sv && !ReferenceEquals(sv, ViewportScroll))
                return false;
            if (cur is TextBox or RichEditBox or PasswordBox or ListBox or ComboBox)
                return false;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return true;
    }

    private void RootGrid_PointerPressed_MultiTouch(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen)
        {
            _activePenDown = true;
            _activePenPointerId = e.Pointer.PointerId;
            return;
        }

        if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch) return;
        if (_activePenDown) return;

        PruneStaleTouchContacts();

        var pos = GetTouchPoint(e);
        var supportsNativePinch = CanSourceUseNativeDirectManipulation(e.OriginalSource as DependencyObject);
        _touchContacts[e.Pointer.PointerId] = new TouchContact(pos, pos, DateTimeOffset.UtcNow, e.Pointer, supportsNativePinch);

        if (_touchContacts.Count == 1)
        {
            _touchState = TouchGestureState.PendingTouch;

            // Tapping the gray viewport margin outside any page slot acts like Esc and removes
            // the active annotation highlight / text selection (rolled back if a 2nd finger pinches).
            // Check _lastPageSlotTouchPointerId rather than walking VisualTreeHelper, because
            // PageSlot_PointerPressed may have just rebuilt slot.Interactive and detached OriginalSource!
            var wasPageSlotPress = _lastPageSlotTouchPointerId.HasValue &&
                _lastPageSlotTouchPointerId.Value == e.Pointer.PointerId;
            if (!wasPageSlotPress &&
                _viewModel is not null &&
                (_viewModel.SelectedAnnotation is not null || HasTextSelection) &&
                !IsInsideOverlayScrollbar(e.OriginalSource as DependencyObject) &&
                !IsInsideInteractiveFormControl(e.OriginalSource as DependencyObject, RootGrid))
            {
                _preTouchSelectedAnnotation = _viewModel.SelectedAnnotation;
                if (_viewModel.SelectedAnnotation is not null)
                    _viewModel.SelectedAnnotation = null;
                if (HasTextSelection)
                    ClearTextSelection();
            }
            return;
        }

        if (_touchContacts.Count >= 2)
        {
            if (_touchState != TouchGestureState.TwoFingerGesture)
            {
                CancelTouchLongPress();
                EnterTwoFingerGesture(e.OriginalSource as UIElement);
            }
            else if (_pinchNeedsRebase)
            {
                if (!_usingNativeTwoFingerPinch && _manualTwoFingerManipulationOverride)
                {
                    _suppressTouchCaptureLossRemoval = true;
                    try
                    {
                        (e.OriginalSource as UIElement)?.CancelDirectManipulations();
                        RootGrid.CapturePointer(e.Pointer);
                    }
                    finally
                    {
                        _suppressTouchCaptureLossRemoval = false;
                    }
                }
                RebasePinchBaseline();
            }
        }
    }

    private void RootGrid_PointerMoved_MultiTouch(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch) return;
        if (!_touchContacts.TryGetValue(e.Pointer.PointerId, out var contact)) return;

        contact.CurrentPos = GetTouchPoint(e);
        contact.LastActivityTicks = Environment.TickCount64;

        if (_touchLongPressPointerId.HasValue && e.Pointer.PointerId == _touchLongPressPointerId.Value)
        {
            var ldx = contact.CurrentPos.X - contact.StartPos.X;
            var ldy = contact.CurrentPos.Y - contact.StartPos.Y;
            if (ldx * ldx + ldy * ldy > 64.0)
                CancelTouchLongPress();
        }

        if (_touchState == TouchGestureState.PendingTouch && _touchContacts.Count == 1)
        {
            var dx = contact.CurrentPos.X - contact.StartPos.X;
            var dy = contact.CurrentPos.Y - contact.StartPos.Y;
            if (dx * dx + dy * dy > 64.0 || (DateTimeOffset.UtcNow - contact.DownTime).TotalMilliseconds > 70)
            {
                _touchState = TouchGestureState.SingleTouchActive;
                _pendingZoom = null;
            }
            return;
        }

        if (_touchState != TouchGestureState.TwoFingerGesture || _usingNativeTwoFingerPinch || _touchContacts.Count < 2)
            return;

        if (_pinchNeedsRebase)
        {
            RebasePinchBaseline();
            return;
        }

        var pair = _touchContacts.Values.Take(2).ToArray();
        var p1 = pair[0].CurrentPos;
        var p2 = pair[1].CurrentPos;
        var curMid = new Point((p1.X + p2.X) * 0.5, (p1.Y + p2.Y) * 0.5);
        var curDist = Math.Max(12.0, Math.Sqrt((p2.X - p1.X) * (p2.X - p1.X) + (p2.Y - p1.Y) * (p2.Y - p1.Y)));

        if (_viewModel?.LayoutMode == PageLayoutMode.Reflow)
        {
            if (_reflowPinchStartDist > 12.0 && _viewModel is not null)
            {
                var nextZoom = Math.Clamp((float)(_reflowPinchStartZoom * (curDist / _reflowPinchStartDist)), 0.5f, 3.0f);
                _viewModel.ZoomFactor = nextZoom;
                ApplyReflowFontScale();
            }
            return;
        }

        var isVertical = _viewModel?.IsVerticalScrolling ?? true;
        var vw = ViewportScroll.ViewportWidth;
        var vh = ViewportScroll.ViewportHeight;
        var (unscaledW, unscaledH) = GetUnscaledContentSize();

        var zoomRatio = _pinchStartDist > 12.0 ? curDist / _pinchStartDist : 1.0;
        var unclampedZoom = _pinchStartZoom * zoomRatio;

        var (contentX, contentY) = PageLuminanceGrid.ViewportToContentPoint(
            _pinchStartH,
            _pinchStartV,
            _pinchStartZoom,
            vw,
            vh,
            unscaledW,
            unscaledH,
            _pinchStartMid.X,
            _pinchStartMid.Y,
            isHorizontallyCentered: isVertical,
            isVerticallyCentered: !isVertical);

        var anchor = PageLuminanceGrid.ComputePinchAnchor(
            _pinchStartH,
            _pinchStartV,
            _pinchStartZoom,
            _pinchStartMid.X,
            _pinchStartMid.Y,
            curMid.X,
            curMid.Y,
            zoomRatio,
            vw,
            vh,
            unscaledW,
            unscaledH,
            isHorizontallyCentered: isVertical,
            isVerticallyCentered: !isVertical,
            minZoom: 0.25f,
            maxZoom: 5.0f);

        // If the pinch hits the min/max zoom ceiling, re-baseline at the clamped state so
        // reversing pinch direction responds immediately without a dead-zone.
        if (unclampedZoom < 0.25 || unclampedZoom > 5.0)
        {
            _pinchStartH = anchor.HorizontalOffset;
            _pinchStartV = anchor.VerticalOffset;
            _pinchStartZoom = anchor.ClampedZoom;
            _pinchStartMid = curMid;
            _pinchStartDist = curDist;
        }

        var curPending = GetFreshPendingZoom();
        var curZoom = ClampZoom(curPending?.TargetZoom ?? ViewportScroll.ZoomFactor);
        var curH = curPending?.TargetH ?? ViewportScroll.HorizontalOffset;
        var curV = curPending?.TargetV ?? ViewportScroll.VerticalOffset;
        var zoomDidChange = Math.Abs(anchor.ClampedZoom - curZoom) >= ZoomNoOpEpsilon;
        var offsetDidChange = Math.Abs(anchor.HorizontalOffset - curH) >= 0.5 ||
                              Math.Abs(anchor.VerticalOffset - curV) >= 0.5;
        if (!zoomDidChange && !offsetDidChange)
            return;

        _pendingZoom = new PendingZoomState
        {
            TargetZoom = anchor.ClampedZoom,
            ContentX = contentX,
            ContentY = contentY,
            AnchorX = curMid.X,
            AnchorY = curMid.Y,
            TargetH = anchor.HorizontalOffset,
            TargetV = anchor.VerticalOffset,
            IsHorizontallyCentered = isVertical,
            IsVerticallyCentered = !isVertical,
            CorrectionAttempts = 0,
            TimestampTicks = Environment.TickCount64
        };

        _lastZoomActivityTicks = Environment.TickCount64;
        ViewportScroll.ChangeView(anchor.HorizontalOffset, anchor.VerticalOffset, anchor.ClampedZoom, disableAnimation: true);
        UpdateOverlayScrollbars();
        if (Math.Abs(anchor.ClampedZoom - _lastZoomRendered) > 0.06f)
        {
            _zoomSettleTimer.Stop();
            _zoomSettleTimer.Start();
        }
    }

    private void RootGrid_PointerCaptureLost_MultiTouch(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen)
        {
            if (!e.Pointer.IsInContact &&
                (!_activePenPointerId.HasValue || _activePenPointerId.Value == e.Pointer.PointerId))
            {
                _activePenDown = false;
                _activePenPointerId = null;
            }
            return;
        }

        if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch) return;
        if (!TouchPinchArbitration.ShouldRemoveContactOnCaptureLost(_suppressTouchCaptureLossRemoval))
            return;

        HandleRootGridTouchEnded(e, isCanceled: true);
    }

    private void RootGrid_PointerReleased_MultiTouch(object sender, PointerRoutedEventArgs e) =>
        HandleRootGridTouchEnded(e, isCanceled: false);

    private void RootGrid_PointerCanceled_MultiTouch(object sender, PointerRoutedEventArgs e) =>
        HandleRootGridTouchEnded(e, isCanceled: true);

    private void HandleRootGridTouchEnded(PointerRoutedEventArgs e, bool isCanceled)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen &&
            (!_activePenPointerId.HasValue || _activePenPointerId.Value == e.Pointer.PointerId))
        {
            _activePenDown = false;
            _activePenPointerId = null;
            return;
        }

        if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch) return;
        if (_suppressTouchCaptureLossRemoval) return;
        _touchContacts.Remove(e.Pointer.PointerId);
        if (_lastPageSlotTouchPointerId.HasValue && _lastPageSlotTouchPointerId.Value == e.Pointer.PointerId)
            _lastPageSlotTouchPointerId = null;

        if (_touchLongPressPointerId.HasValue && _touchLongPressPointerId.Value == e.Pointer.PointerId)
            CancelTouchLongPress();

        if (_pendingSpotPointerId.HasValue && _pendingSpotPointerId.Value == e.Pointer.PointerId)
        {
            if (!isCanceled && !_isTwoFingerGesture && _touchState != TouchGestureState.TwoFingerGesture && _pendingSpotSlot is not null)
            {
                var endPos = e.GetCurrentPoint(_pendingSpotSlot.Grid).Position;
                var dx = endPos.X - _pendingSpotStartPos.X;
                var dy = endPos.Y - _pendingSpotStartPos.Y;
                if (dx * dx + dy * dy <= 256.0)
                    FirePendingSpotPlacement();
            }
            ClearPendingSpotPlacement();
        }

        if (_touchState == TouchGestureState.TwoFingerGesture && _touchContacts.Count == 1)
        {
            _pinchNeedsRebase = true;
            return;
        }

        if (_touchContacts.Count == 0)
        {
            var wasTwoFinger = _touchState == TouchGestureState.TwoFingerGesture;
            var wasNativePinch = _usingNativeTwoFingerPinch;
            _touchState = TouchGestureState.Idle;
            _isTwoFingerGesture = false;
            _usingNativeTwoFingerPinch = false;
            _pinchNeedsRebase = false;
            _preTouchSelectedAnnotation = null;
            _textSelectionCreatedByCurrentTouch = false;
            _pendingTouchTextTapPointerId = null;
            _pendingTouchTextTapPageIndex = -1;
            EndManualTwoFingerManipulationOverride();
            if (wasTwoFinger && !wasNativePinch && _viewModel?.LayoutMode != PageLayoutMode.Reflow)
            {
                if (_pendingZoom is { } finalPinch)
                {
                    finalPinch.TimestampTicks = Environment.TickCount64;
                    var captured = finalPinch;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!ReferenceEquals(_pendingZoom, captured) || _isTwoFingerGesture) return;
                        if (IsZoomOutOfBounds(ViewportScroll.ZoomFactor)) return;
                        var settledZoom = ClampZoom(ViewportScroll.ZoomFactor);
                        if (Math.Abs(settledZoom - captured.TargetZoom) < 0.005f)
                        {
                            var (unscaledW, unscaledH) = GetUnscaledContentSize();
                            var (desiredH, desiredV) = PageLuminanceGrid.ContentPointToScrollOffsets(
                                captured.ContentX,
                                captured.ContentY,
                                settledZoom,
                                ViewportScroll.ViewportWidth,
                                ViewportScroll.ViewportHeight,
                                unscaledW,
                                unscaledH,
                                captured.AnchorX,
                                captured.AnchorY,
                                captured.IsHorizontallyCentered,
                                captured.IsVerticallyCentered);
                            if (Math.Abs(ViewportScroll.HorizontalOffset - desiredH) > 1.5 ||
                                Math.Abs(ViewportScroll.VerticalOffset - desiredV) > 1.5)
                            {
                                ViewportScroll.ChangeView(desiredH, desiredV, null, disableAnimation: true);
                            }
                            else
                            {
                                _pendingZoom = null;
                            }
                        }
                    });
                }

                var finalZoom = ClampZoom(_pendingZoom?.TargetZoom ?? ViewportScroll.ZoomFactor);
                if (Math.Abs(finalZoom - _lastZoomRendered) > 0.06f)
                {
                    _zoomSettleTimer.Stop();
                    _zoomSettleTimer.Start();
                }
                else
                {
                    _scrollSettleTimer.Stop();
                    _scrollSettleTimer.Start();
                    if (finalZoom > 1.25f)
                    {
                        _regionSettleTimer.Stop();
                        _regionSettleTimer.Start();
                    }
                }
            }
        }
    }

    private void RebasePinchBaseline()
    {
        if (_touchContacts.Count < 2) return;

        var pair = _touchContacts.Values.Take(2).ToArray();
        var p1 = pair[0].CurrentPos;
        var p2 = pair[1].CurrentPos;
        _pinchStartMid = new Point((p1.X + p2.X) * 0.5, (p1.Y + p2.Y) * 0.5);
        _pinchStartDist = Math.Max(12.0, Math.Sqrt((p2.X - p1.X) * (p2.X - p1.X) + (p2.Y - p1.Y) * (p2.Y - p1.Y)));
        _pinchNeedsRebase = false;

        if (_viewModel?.LayoutMode == PageLayoutMode.Reflow)
        {
            _reflowPinchStartZoom = _viewModel.ZoomFactor;
            _reflowPinchStartDist = _pinchStartDist;
            return;
        }

        var pending = GetFreshPendingZoom();
        _pinchStartH = pending?.TargetH ?? ViewportScroll.HorizontalOffset;
        _pinchStartV = pending?.TargetV ?? ViewportScroll.VerticalOffset;
        _pinchStartZoom = ClampZoom(pending?.TargetZoom ?? ViewportScroll.ZoomFactor);
    }

    private void EnterTwoFingerGesture(UIElement? latestSource = null)
    {
        var wasChildCapturingTouch =
            (_drawingSlot is not null && _activePointerDeviceType == PointerDeviceType.Touch) ||
            _textSelectSlot is not null;
        var allContactsSupportNativePinch = _touchContacts.Values.All(c => c.SupportsNativePinch);

        _touchState = TouchGestureState.TwoFingerGesture;
        _isTwoFingerGesture = true;
        _preferredZoomBeforeShrink = null;
        _linkClickSlot = null;
        _lastClickedItemId = null;
        _lastClickTime = default;
        _lastReadTapTime = default;
        ResetTouchTextTapTracking();
        CancelTouchLongPress();
        ClearPendingSpotPlacement();
        RollbackActiveTouchAction();

        // In Read / Select / Convert modes (ManipulationMode=System) when no child element
        // has captured touch and every contact landed on a DM-compatible surface, let WinUI 3's
        // native 120fps DirectManipulation handle 2-finger pinch-zoom directly.
        if (TouchPinchArbitration.ShouldUseNativeTwoFingerPinch(
                isReflowMode: _viewModel?.LayoutMode == PageLayoutMode.Reflow,
                slotUsesSystemManipulation: GetBaseSlotManipulationMode() == ManipulationModes.System,
                wasChildCapturingTouch: wasChildCapturingTouch,
                allContactsSupportNativePinch: allContactsSupportNativePinch))
        {
            _usingNativeTwoFingerPinch = true;
            _pendingZoom = null;
            return;
        }

        _usingNativeTwoFingerPinch = false;
        _manualTwoFingerManipulationOverride = true;
        UpdateAllSlotTouchManipulationModes();

        // When a movable object/tool captured Finger 1, an annotation tool is active, a contact hit
        // a non-DM element, or we're in Reflow mode, cancel DirectManipulation, disable DM across
        // the viewport subtree for the gesture, and capture both touch contacts on RootGrid so DM
        // cannot steal Finger 2 or cancel the pinch.
        _suppressTouchCaptureLossRemoval = true;
        try
        {
            latestSource?.CancelDirectManipulations();
            ViewportScroll.CancelDirectManipulations();
            ViewportContentHost.CancelDirectManipulations();
            PagesHost.CancelDirectManipulations();
            if (_slots.Count > 0)
            {
                var (first, last) = GetVisiblePageRange();
                for (var i = Math.Max(0, first - 1); i <= Math.Min(_slots.Count - 1, last + 1); i++)
                    _slots[i].Grid.CancelDirectManipulations();
            }

            foreach (var contact in _touchContacts.Values)
                RootGrid.CapturePointer(contact.Pointer);
        }
        finally
        {
            _suppressTouchCaptureLossRemoval = false;
        }

        RebasePinchBaseline();
    }

    private void RollbackActiveTouchAction()
    {
        CancelTouchLongPress();
        _lastClickedItemId = null;
        _lastClickTime = default;
        ResetTouchTextTapTracking();

        var vm = _viewModel;
        if (vm is null) return;

        // Rollback uncommitted single-finger touch stroke / erase / move / resize / rotate / pin drag.
        // Reset state BEFORE releasing child captures so WinUI 3's synchronous PointerCaptureLost ->
        // PageSlot_PointerCanceled cannot commit accidental micro-moves, ink strokes, or erase batches,
        // while keeping the active finger tracked in _touchContacts for the 2-finger pinch.
        _suppressTouchCaptureLossRemoval = true;
        try
        {
            if (_drawingSlot is not null && _activePointerDeviceType == PointerDeviceType.Touch)
            {
                var slot = _drawingSlot;
                var wasEraseBatch = _touchEraseBatchActive;
                var manipItem = _manipulatingItem;
                var origSnapshot = _origSnapshot;

                ResetDrawingState();

                if (wasEraseBatch)
                    vm.AnnotationsStore.CancelBatch();

                if (manipItem is not null && origSnapshot is not null)
                {
                    origSnapshot.ApplyTo(manipItem);
                    PopulateInteractiveLayer(slot, vm);
                }

                slot.Grid.ReleasePointerCaptures();
            }

            if (_textSelectSlot is not null)
            {
                var slot = _textSelectSlot;
                ResetTextSelectionDragState();
                slot.Grid.ReleasePointerCaptures();
            }
        }
        finally
        {
            _suppressTouchCaptureLossRemoval = false;
        }

        if (_textSelectionCreatedByCurrentTouch)
        {
            _textSelectionCreatedByCurrentTouch = false;
            ClearTextSelection();
        }

        if (_preTouchSelectedAnnotation != vm.SelectedAnnotation &&
            vm.ActiveMode is AppWorkspaceMode.Edit or AppWorkspaceMode.Annotate)
        {
            var prevPage = vm.SelectedAnnotation?.PageIndex;
            vm.SelectedAnnotation = _preTouchSelectedAnnotation;
            if (prevPage.HasValue && (uint)prevPage.Value < (uint)_slots.Count)
                PopulateInteractiveLayer(_slots[prevPage.Value], vm);
            if (_preTouchSelectedAnnotation is not null && (uint)_preTouchSelectedAnnotation.PageIndex < (uint)_slots.Count)
                PopulateInteractiveLayer(_slots[_preTouchSelectedAnnotation.PageIndex], vm);
        }
    }

    private void ClearPendingSpotPlacement()
    {
        _pendingSpotSlot = null;
        _pendingSpotPointerId = null;
    }

    private void FirePendingSpotPlacement()
    {
        var slot = _pendingSpotSlot;
        var normPt = _pendingSpotNorm;
        var tool = _pendingSpotTool;
        if (slot is null) return;

        switch (tool)
        {
            case AnnotationToolKind.StickyNote:
                CommentSpotClicked?.Invoke(slot.PageIndex, new PdfNormalizedRect(
                    Math.Clamp(normPt.X, 0.01, 0.94), Math.Clamp(normPt.Y, 0.01, 0.94), 0.035, 0.035));
                break;
            case AnnotationToolKind.TextBox:
                TextBoxSpotClicked?.Invoke(slot.PageIndex, new PdfNormalizedRect(
                    Math.Clamp(normPt.X, 0.02, 0.72), Math.Clamp(normPt.Y, 0.02, 0.90), 0.26, 0.08));
                break;
            case AnnotationToolKind.AddText:
                AddTextSpotClicked?.Invoke(slot.PageIndex, new PdfNormalizedRect(
                    Math.Clamp(normPt.X, 0.02, 0.72), Math.Clamp(normPt.Y, 0.02, 0.90), 0.28, 0.06));
                break;
            case AnnotationToolKind.Stamp:
                StampSpotClicked?.Invoke(slot.PageIndex, normPt.X, normPt.Y);
                break;
            case AnnotationToolKind.FormMark:
                FormMarkSpotClicked?.Invoke(slot.PageIndex, normPt.X, normPt.Y);
                break;
            case AnnotationToolKind.Signature:
                SignatureSpotClicked?.Invoke(slot.PageIndex, normPt.X, normPt.Y);
                break;
            case AnnotationToolKind.FileAttachment:
                AttachmentSpotClicked?.Invoke(slot.PageIndex, normPt.X, normPt.Y);
                break;
        }
    }

    // =========================================================================
    // Auto-Inverting Luminance-Aware Overlay ScrollBars
    // =========================================================================

    private ScrollViewer ActiveScrollViewer =>
        _viewModel?.LayoutMode == PageLayoutMode.Reflow ? ReflowScroll : ViewportScroll;

    private void ReflowScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => UpdateOverlayScrollbars();
    private void ReflowScroll_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateOverlayScrollbars();

    private void UpdateOverlayScrollbars()
    {
        var sv = ActiveScrollViewer;
        var showV = sv.ScrollableHeight > 1.0 && sv.ViewportHeight > 16.0;
        var showH = sv != ReflowScroll && sv.ScrollableWidth > 1.0 && sv.ViewportWidth > 16.0;

        OverlayVerticalBarHost.Visibility = showV ? Visibility.Visible : Visibility.Collapsed;
        OverlayHorizontalBarHost.Visibility = showH ? Visibility.Visible : Visibility.Collapsed;

        if (showV)
        {
            var trackLen = Math.Max(48.0, OverlayVerticalBarHost.ActualHeight > 0 ? OverlayVerticalBarHost.ActualHeight : sv.ViewportHeight - 16.0);
            var ratio = Math.Clamp(sv.ViewportHeight / Math.Max(1.0, sv.ExtentHeight), 0.06, 1.0);
            var thumbLen = Math.Clamp(trackLen * ratio, 36.0, trackLen);
            var maxTravel = Math.Max(0.0, trackLen - thumbLen);
            var offsetRatio = Math.Clamp(sv.VerticalOffset / Math.Max(1.0, sv.ScrollableHeight), 0.0, 1.0);

            OverlayVerticalThumb.Height = thumbLen;
            OverlayVerticalThumb.Margin = new Thickness(0, offsetRatio * maxTravel, 4, 0);
        }

        if (showH)
        {
            var trackLen = Math.Max(48.0, OverlayHorizontalBarHost.ActualWidth > 0 ? OverlayHorizontalBarHost.ActualWidth : sv.ViewportWidth - 40.0);
            var ratio = Math.Clamp(sv.ViewportWidth / Math.Max(1.0, sv.ExtentWidth), 0.06, 1.0);
            var thumbLen = Math.Clamp(trackLen * ratio, 36.0, trackLen);
            var maxTravel = Math.Max(0.0, trackLen - thumbLen);
            var offsetRatio = Math.Clamp(sv.HorizontalOffset / Math.Max(1.0, sv.ScrollableWidth), 0.0, 1.0);

            OverlayHorizontalThumb.Width = thumbLen;
            OverlayHorizontalThumb.Margin = new Thickness(offsetRatio * maxTravel, 0, 0, 4);
        }

        if (showV || showH)
        {
            if (showV) OverlayVerticalBarHost.Opacity = 1.0;
            if (showH) OverlayHorizontalBarHost.Opacity = 1.0;
            _scrollbarHideTimer.Stop();
            if (!_pointerOverScrollbar && !_draggingVerticalThumb && !_draggingHorizontalThumb)
                _scrollbarHideTimer.Start();
            UpdateOverlayScrollbarContrast();
        }
    }

    private void UpdateOverlayScrollbarContrast()
    {
        var bgLum = GetRootBackgroundLuminance();

        if (OverlayVerticalBarHost.Visibility == Visibility.Visible)
        {
            var thumbRect = new Rect(
                Math.Max(0, RootGrid.ActualWidth - 14),
                OverlayVerticalBarHost.Margin.Top + OverlayVerticalThumb.Margin.Top,
                10,
                Math.Max(16, OverlayVerticalThumb.Height));
            var lum = SampleScreenRectLuminance(thumbRect, bgLum);
            var useLight = _verticalThumbInitialized
                ? PageLuminanceGrid.ResolveUseLightThumb(lum, _verticalThumbUseLight)
                : lum < 0.50;
            if (!_verticalThumbInitialized || useLight != _verticalThumbUseLight)
            {
                _verticalThumbInitialized = true;
                _verticalThumbUseLight = useLight;
                OverlayVerticalThumb.Background = useLight ? LightThumbFill : DarkThumbFill;
                OverlayVerticalThumb.BorderBrush = useLight ? LightThumbBorder : DarkThumbBorder;
            }
        }

        if (OverlayHorizontalBarHost.Visibility == Visibility.Visible)
        {
            var thumbRect = new Rect(
                OverlayHorizontalBarHost.Margin.Left + OverlayHorizontalThumb.Margin.Left,
                Math.Max(0, RootGrid.ActualHeight - 14),
                Math.Max(16, OverlayHorizontalThumb.Width),
                10);
            var lum = SampleScreenRectLuminance(thumbRect, bgLum);
            var useLight = _horizontalThumbInitialized
                ? PageLuminanceGrid.ResolveUseLightThumb(lum, _horizontalThumbUseLight)
                : lum < 0.50;
            if (!_horizontalThumbInitialized || useLight != _horizontalThumbUseLight)
            {
                _horizontalThumbInitialized = true;
                _horizontalThumbUseLight = useLight;
                OverlayHorizontalThumb.Background = useLight ? LightThumbFill : DarkThumbFill;
                OverlayHorizontalThumb.BorderBrush = useLight ? LightThumbBorder : DarkThumbBorder;
            }
        }
    }

    private double GetRootBackgroundLuminance()
    {
        if (RootGrid.Background is SolidColorBrush scb)
            return PageLuminanceGrid.ComputeRelativeLuminance(scb.Color.R, scb.Color.G, scb.Color.B);
        return ActualTheme == ElementTheme.Dark ? 0.10 : 0.94;
    }

    private double SampleScreenRectLuminance(Rect rootRect, double fallbackBgLum)
    {
        if (_viewModel?.LayoutMode == PageLayoutMode.Reflow)
        {
            var theme = _viewModel.ReadingTheme;
            return theme switch
            {
                ReadingTheme.Dark => 0.12,
                ReadingTheme.Sepia => 0.87,
                ReadingTheme.Custom => GetRootBackgroundLuminance(),
                _ => fallbackBgLum
            };
        }

        if (_slots.Count == 0 || rootRect.Width <= 0 || rootRect.Height <= 0)
            return fallbackBgLum;

        var totalArea = rootRect.Width * rootRect.Height;
        double coveredArea = 0;
        double weightedLum = 0;

        var (first, last) = GetVisiblePageRange();
        for (var i = Math.Max(0, first - 1); i <= Math.Min(_slots.Count - 1, last + 1); i++)
        {
            var slot = _slots[i];
            if (slot.LuminanceGrid is null) continue;

            Rect slotRect;
            try
            {
                var topLeft = slot.Grid.TransformToVisual(RootGrid).TransformPoint(new Point(0, 0));
                var bottomRight = slot.Grid.TransformToVisual(RootGrid).TransformPoint(new Point(slot.LogicalWidth, slot.LogicalHeight));
                slotRect = new Rect(topLeft, bottomRight);
            }
            catch
            {
                continue;
            }

            var ix0 = Math.Max(rootRect.Left, slotRect.Left);
            var iy0 = Math.Max(rootRect.Top, slotRect.Top);
            var ix1 = Math.Min(rootRect.Right, slotRect.Right);
            var iy1 = Math.Min(rootRect.Bottom, slotRect.Bottom);
            if (ix1 <= ix0 || iy1 <= iy0 || slotRect.Width <= 1 || slotRect.Height <= 1) continue;

            var overlapArea = (ix1 - ix0) * (iy1 - iy0);
            var nx = (ix0 - slotRect.Left) / slotRect.Width;
            var ny = (iy0 - slotRect.Top) / slotRect.Height;
            var nw = (ix1 - ix0) / slotRect.Width;
            var nh = (iy1 - iy0) / slotRect.Height;

            weightedLum += slot.LuminanceGrid.SampleNormalizedRegion(nx, ny, nw, nh) * overlapArea;
            coveredArea += overlapArea;
        }

        var remaining = Math.Max(0, totalArea - coveredArea);
        weightedLum += fallbackBgLum * remaining;
        return Math.Clamp(weightedLum / Math.Max(1.0, coveredArea + remaining), 0.0, 1.0);
    }

    private void OverlayBarHost_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _pointerOverScrollbar = true;
        _scrollbarHideTimer.Stop();
        if (OverlayVerticalBarHost.Visibility == Visibility.Visible) OverlayVerticalBarHost.Opacity = 1.0;
        if (OverlayHorizontalBarHost.Visibility == Visibility.Visible) OverlayHorizontalBarHost.Opacity = 1.0;
        OverlayVerticalThumb.Width = 9;
        OverlayVerticalThumb.CornerRadius = new CornerRadius(4.5);
        OverlayHorizontalThumb.Height = 9;
        OverlayHorizontalThumb.CornerRadius = new CornerRadius(4.5);
    }

    private void OverlayBarHost_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _pointerOverScrollbar = false;
        if (!_draggingVerticalThumb && !_draggingHorizontalThumb)
        {
            OverlayVerticalThumb.Width = 6;
            OverlayVerticalThumb.CornerRadius = new CornerRadius(3);
            OverlayHorizontalThumb.Height = 6;
            OverlayHorizontalThumb.CornerRadius = new CornerRadius(3);
            _scrollbarHideTimer.Stop();
            _scrollbarHideTimer.Start();
        }
    }

    private void OverlayVerticalBarHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _pendingZoom = null;
        _lastZoomActivityTicks = 0;
        var sv = ActiveScrollViewer;
        if (sv.ScrollableHeight <= 1.0) return;

        var pos = e.GetCurrentPoint(OverlayVerticalBarHost).Position;
        var trackLen = Math.Max(48.0, OverlayVerticalBarHost.ActualHeight);
        var maxTravel = Math.Max(1.0, trackLen - OverlayVerticalThumb.Height);

        if (pos.Y < OverlayVerticalThumb.Margin.Top || pos.Y > OverlayVerticalThumb.Margin.Top + OverlayVerticalThumb.Height)
        {
            var targetRatio = Math.Clamp((pos.Y - OverlayVerticalThumb.Height * 0.5) / maxTravel, 0.0, 1.0);
            sv.ChangeView(null, targetRatio * sv.ScrollableHeight, null, disableAnimation: true);
        }

        _draggingVerticalThumb = true;
        _thumbDragStartPos = pos.Y;
        _thumbDragStartOffset = sv.VerticalOffset;
        OverlayVerticalBarHost.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OverlayVerticalBarHost_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingVerticalThumb) return;
        var sv = ActiveScrollViewer;
        var trackLen = Math.Max(48.0, OverlayVerticalBarHost.ActualHeight);
        var maxTravel = Math.Max(1.0, trackLen - OverlayVerticalThumb.Height);
        var dy = e.GetCurrentPoint(OverlayVerticalBarHost).Position.Y - _thumbDragStartPos;
        var nextV = PageLuminanceGrid.ClampScrollOffset(_thumbDragStartOffset + (dy / maxTravel) * sv.ScrollableHeight, sv.ScrollableHeight);
        sv.ChangeView(null, nextV, null, disableAnimation: true);
        e.Handled = true;
    }

    private void OverlayVerticalBarHost_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingVerticalThumb) return;
        _draggingVerticalThumb = false;
        OverlayVerticalBarHost.ReleasePointerCapture(e.Pointer);
        if (!_pointerOverScrollbar)
        {
            OverlayVerticalThumb.Width = 6;
            OverlayVerticalThumb.CornerRadius = new CornerRadius(3);
            _scrollbarHideTimer.Stop();
            _scrollbarHideTimer.Start();
        }
        e.Handled = true;
    }

    private void OverlayHorizontalBarHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _pendingZoom = null;
        var sv = ViewportScroll;
        if (sv.ScrollableWidth <= 1.0) return;

        var pos = e.GetCurrentPoint(OverlayHorizontalBarHost).Position;
        var trackLen = Math.Max(48.0, OverlayHorizontalBarHost.ActualWidth);
        var maxTravel = Math.Max(1.0, trackLen - OverlayHorizontalThumb.Width);

        if (pos.X < OverlayHorizontalThumb.Margin.Left || pos.X > OverlayHorizontalThumb.Margin.Left + OverlayHorizontalThumb.Width)
        {
            var targetRatio = Math.Clamp((pos.X - OverlayHorizontalThumb.Width * 0.5) / maxTravel, 0.0, 1.0);
            sv.ChangeView(targetRatio * sv.ScrollableWidth, null, null, disableAnimation: true);
        }

        _draggingHorizontalThumb = true;
        _thumbDragStartPos = pos.X;
        _thumbDragStartOffset = sv.HorizontalOffset;
        OverlayHorizontalBarHost.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OverlayHorizontalBarHost_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingHorizontalThumb) return;
        var sv = ViewportScroll;
        var trackLen = Math.Max(48.0, OverlayHorizontalBarHost.ActualWidth);
        var maxTravel = Math.Max(1.0, trackLen - OverlayHorizontalThumb.Width);
        var dx = e.GetCurrentPoint(OverlayHorizontalBarHost).Position.X - _thumbDragStartPos;
        var nextH = PageLuminanceGrid.ClampScrollOffset(_thumbDragStartOffset + (dx / maxTravel) * sv.ScrollableWidth, sv.ScrollableWidth);
        sv.ChangeView(nextH, null, null, disableAnimation: true);
        e.Handled = true;
    }

    private void OverlayHorizontalBarHost_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingHorizontalThumb) return;
        _draggingHorizontalThumb = false;
        OverlayHorizontalBarHost.ReleasePointerCapture(e.Pointer);
        if (!_pointerOverScrollbar)
        {
            OverlayHorizontalThumb.Height = 6;
            OverlayHorizontalThumb.CornerRadius = new CornerRadius(3);
            _scrollbarHideTimer.Stop();
            _scrollbarHideTimer.Start();
        }
        e.Handled = true;
    }
}
