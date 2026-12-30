namespace WinPdf.Core.Rendering;

/// <summary>
/// Pure gesture-arbitration rules shared by the PDF viewport's multi-touch coordinator and
/// unit tests to ensure two-finger touchscreen pinch-to-zoom works smoothly over movable
/// annotations, pins, and handles without breaking tap-to-select, drag, resize, or rotate.
/// </summary>
public static class TouchPinchArbitration
{
    public const double BodyTouchMoveSlopDip = 6.0;
    public const double TouchRightClickHoldMs = 400.0;

    /// <summary>
    /// Returns true when an incoming touch PointerPressed on a page slot or handle must NOT
    /// begin single-finger object selection, dragging, text selection, or drawing.
    /// </summary>
    public static bool ShouldIgnoreSingleFingerTouchStart(
        bool isPenDown,
        bool isTwoFingerGesture,
        int activeTouchContactCount,
        bool isExistingContact)
    {
        if (isPenDown || isTwoFingerGesture)
            return true;

        if (activeTouchContactCount >= 2)
            return true;

        return activeTouchContactCount > 0 && !isExistingContact;
    }

    /// <summary>
    /// Determines whether two-finger pinch-to-zoom can safely stay on WinUI 3's native
    /// DirectManipulation path, or must switch to the coordinator's manual pinch path.
    /// </summary>
    public static bool ShouldUseNativeTwoFingerPinch(
        bool isReflowMode,
        bool slotUsesSystemManipulation,
        bool wasChildCapturingTouch,
        bool allContactsSupportNativePinch)
    {
        return !isReflowMode &&
               slotUsesSystemManipulation &&
               !wasChildCapturingTouch &&
               allContactsSupportNativePinch;
    }

    /// <summary>
    /// Returns true once single-finger touch movement on an element body exceeds the micro-jitter
    /// slop threshold (6 DIP) so a tiny tremor before a 2nd finger lands never nudges the element.
    /// </summary>
    public static bool HasExceededBodyTouchMoveSlop(double dxDip, double dyDip)
    {
        if (double.IsNaN(dxDip) || double.IsNaN(dyDip) || double.IsInfinity(dxDip) || double.IsInfinity(dyDip))
            return false;

        return dxDip * dxDip + dyDip * dyDip >= BodyTouchMoveSlopDip * BodyTouchMoveSlopDip;
    }

    /// <summary>
    /// Computes zoom-compensated unscaled-slot metrics for selection adorner hit targets and
    /// hit-test radii so touch resize/rotate handles maintain a generous ~52-56 screen-DIP touch
    /// footprint at every zoom level and the ManipulationMode=None visual hit target always
    /// strictly encloses the hit-test circle.
    /// </summary>
    public static (double StemLen, double RotHitSize, double RotHitRadius, double HandleHitSize, double HandleHitRadius, double DragPad)
        ComputeAdornerTouchMetrics(double zoomFactor, bool isTouch)
    {
        var safeZoom = (double.IsNaN(zoomFactor) || double.IsInfinity(zoomFactor) || zoomFactor <= 0.0)
            ? 1.0
            : Math.Clamp(zoomFactor, 0.25, 5.0);
        var invZoom = 1.0 / safeZoom;

        var stemLen = Math.Clamp(24.0 * invZoom, 18.0, 64.0);
        var rotHitSize = Math.Clamp(56.0 * invZoom, 36.0, 140.0);
        var handleHitSize = Math.Clamp(52.0 * invZoom, 32.0, 130.0);
        var dragPad = Math.Clamp(14.0 * invZoom, 8.0, 36.0);

        var rotHitRadius = isTouch
            ? Math.Max(16.0, rotHitSize * 0.5 - 1.5)
            : Math.Clamp(14.0 * invZoom, 10.0, 36.0);
        var handleHitRadius = isTouch
            ? Math.Max(14.0, handleHitSize * 0.5 - 1.5)
            : Math.Clamp(10.0 * invZoom, 8.0, 28.0);

        return (stemLen, rotHitSize, rotHitRadius, handleHitSize, handleHitRadius, dragPad);
    }

    /// <summary>
    /// Determines whether a PointerCaptureLost event on the multi-touch root should remove a
    /// touch contact. Always remove unless capture loss was deliberately suppressed during an
    /// internal capture handoff, preventing ghost contacts from ever blocking subsequent taps.
    /// </summary>
    public static bool ShouldRemoveContactOnCaptureLost(bool suppressCaptureLossRemoval)
    {
        return !suppressCaptureLossRemoval;
    }
}
