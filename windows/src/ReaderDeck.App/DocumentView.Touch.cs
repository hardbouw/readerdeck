using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace ReaderDeck.App;

/// <summary>
/// Touch: one finger scrolls (and flings), two fingers zoom and scroll together, a tap is a click and
/// holding opens the context menu. With a tool that is dragged over the page (draw, highlight, ...)
/// one finger works the tool instead, and two fingers still zoom and scroll.
/// </summary>
public sealed partial class DocumentView
{
    private const double TapSlop = 8;  // a finger is never quite still

    /// <summary>Fingers are changing the zoom: pages are not redrawn until they lift.</summary>
    private bool _pinching;
    private bool _panning;
    private readonly Dictionary<int, Point> _fingers = new();

    private bool ToolIsDragged => _model?.Tool is Tool.Ink or Tool.Highlight or Tool.Underline or Tool.StrikeOut;

    private void SetUpTouch()
    {
        _scroll.IsManipulationEnabled = true;
        _scroll.ManipulationStarting += OnManipulationStarting;
        _scroll.ManipulationDelta += OnManipulationDelta;
        _scroll.ManipulationInertiaStarting += (_, e) =>
        {
            e.Handled = true;
            // A tap: Windows sends it on as a click. It must be here, since inertia starts for a still finger too.
            if (!_panning && !_pinching) e.Cancel();
            else e.TranslationBehavior.DesiredDeceleration = 10 * 96.0 / (1000 * 1000);  // 10 inches per second, each second
        };
        _scroll.ManipulationCompleted += (_, e) =>
        {
            _panning = false;
            e.Handled = true;
            EndPinch();
        };
        StylusSystemGesture += (_, e) =>
        {
            if (e.SystemGesture != SystemGesture.HoldEnter || _panning || _pinching || ToolIsDragged) return;
            if (Hit(e.GetPosition(_host)) is { } h) _ = ShowContextMenu(h.Page, h.Display);
        };
    }

    private void OnManipulationStarting(object? sender, ManipulationStartingEventArgs e)
    {
        e.ManipulationContainer = this;
        e.Handled = true;
        var at = e.Manipulators.FirstOrDefault()?.GetPosition(this);
        bool onControl = at is { } p && InputHitTest(p) is DependencyObject d
            && (FindParent<Thumb>(d) is not null || FindParent<ButtonBase>(d) is not null || FindParent<ScrollBar>(d) is not null);
        if (_model?.State != LoadState.Ready || ToolIsDragged || onControl) { e.Cancel(); return; }  // to the mouse handlers
        e.Mode = ManipulationModes.Translate | ManipulationModes.Scale;
        Focus();
    }

    private void OnManipulationDelta(object? sender, ManipulationDeltaEventArgs e)
    {
        e.Handled = true;
        var d = e.DeltaManipulation;
        var total = e.CumulativeManipulation;
        if (!_panning && !_pinching)
        {
            if (Math.Abs(total.Scale.X - 1) < 0.02 && total.Translation.Length < TapSlop) return;
            d = total;  // catch up with what was held back
        }
        _panning = true;
        if (Math.Abs(d.Scale.X - 1) > 1e-4)
        {
            _pinching = true;
            var center = e.ManipulationOrigin;
            ZoomAt(center - d.Translation, d.Scale.X, center);
            return;
        }
        double x = _scroll.HorizontalOffset, y = _scroll.VerticalOffset;
        Pan(-d.Translation.X, -d.Translation.Y);
        if (!e.IsInertial) return;
        _scroll.UpdateLayout();
        if (_scroll.HorizontalOffset == x && _scroll.VerticalOffset == y) e.Complete();  // flung to the end
    }

    private void EndPinch()
    {
        if (!_pinching) return;
        _pinching = false;
        Pump();
    }

    // ---- two fingers while a dragged tool is on (the first finger already draws, as the mouse)

    protected override void OnPreviewTouchDown(TouchEventArgs e)
    {
        base.OnPreviewTouchDown(e);
        if (!ToolIsDragged) return;
        _fingers[e.TouchDevice.Id] = e.GetTouchPoint(this).Position;
        if (_fingers.Count < 2) return;
        if (!_pinching) { CancelDrag(); _pinching = true; }
        e.TouchDevice.Capture(this);
        e.Handled = true;
    }

    protected override void OnPreviewTouchMove(TouchEventArgs e)
    {
        base.OnPreviewTouchMove(e);
        if (!_fingers.ContainsKey(e.TouchDevice.Id)) return;
        var now = e.GetTouchPoint(this).Position;
        if (_fingers.Count == 2 && _pinching)
        {
            var other = _fingers.First(f => f.Key != e.TouchDevice.Id).Value;
            var before = _fingers[e.TouchDevice.Id];
            double was = (before - other).Length, isNow = (now - other).Length;
            var from = other + (before - other) / 2;
            var to = other + (now - other) / 2;
            if (was > 10 && isNow > 10) ZoomAt(from, isNow / was, to);
        }
        _fingers[e.TouchDevice.Id] = now;
        if (_pinching) e.Handled = true;
    }

    protected override void OnPreviewTouchUp(TouchEventArgs e)
    {
        base.OnPreviewTouchUp(e);
        LiftFinger(e);
    }

    protected override void OnLostTouchCapture(TouchEventArgs e)
    {
        base.OnLostTouchCapture(e);
        // capture also goes when WPF hands the finger to the mouse handlers; then it is still down
        if (!e.TouchDevice.IsActive) LiftFinger(e);
    }

    private void LiftFinger(TouchEventArgs e)
    {
        if (!_fingers.Remove(e.TouchDevice.Id) || !_pinching) return;
        e.Handled = true;
        if (_fingers.Count == 0) EndPinch();  // the finger that is left does not start to draw
    }
}
