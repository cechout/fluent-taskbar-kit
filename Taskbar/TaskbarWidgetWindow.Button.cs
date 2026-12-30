using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Linq;
using Windows.Graphics;


namespace FluentTaskbarKit.Taskbar
{
    // the button of the widget: its look at rest, under the pointer, pressed and with an open flyout, the click and the
    // drag along the taskbar
    public sealed partial class TaskbarWidgetWindow
    {
        // === constants ===

        // --- taskbar button animation settings ---
        // in ms; (each one matches the Windows taskbar button)
        private const int HoverBackgroundDelayMs = 0;
        private const int HoverBackgroundDurationMs = 83; // ControlFasterAnimationDuration
        private const int HoverStrokeDurationMs = 0;
        private const int ExitBackgroundDurationMs = 167; // ControlFastAnimationDuration
        private const int ExitStrokeDurationMs = 40;
        private const int PressDurationMs = 50;
        private const float PressContentOpacity = 0.75f; // content dim while held; both themes

        private const int DragThresholdPixels = 4; // physical px before a drag starts


        // === fields ===

        // the composition visuals of the template layers, see EnsureCompositionElements
        private Visual? _backgroundVisual;
        private Visual? _pressedVisual;
        private Visual? _pressedStrokeVisual;
        private Visual? _activeHoverVisual;
        private Visual? _activePressedVisual;
        private Visual? _strokeVisual;
        private Visual? _activeHoverStrokeVisual;
        private Visual? _activePressedStrokeVisual;
        private Visual? _contentVisual;
        private Compositor? _compositor;

        // what the button shows, see UpdateVisualState
        private bool _isFlyoutActive;
        private bool _isPointerOver;
        private bool _isPressed;
        // previous engagement snapshot; the cross-state fades run only when this flips
        private bool _wasEngaged;

        // --- drag ---
        private bool _isPotentialDrag;
        private bool _isDragging;
        private bool _suppressClick;
        private int _dragStartCursorAlong; // along the taskbar, at press
        private int _dragStartWindowAlong;
        private WinTaskbarInfo? _dragTaskbar;


        // === visual states ===

        // the app says whether the flyout of the widget is open; the button shows its active look meanwhile
        public void SetFlyoutActive(bool active)
        {
            if (_isFlyoutActive == active) return;
            _isFlyoutActive = active;
            this.DispatcherQueue.TryEnqueue(UpdateVisualState);
        }

        // the composition visuals of the fill and stroke layers in the button template, taken once for
        // UpdateVisualState
        private void EnsureCompositionElements()
        {
            if (_backgroundVisual != null) return;

            TaskbarButton.ApplyTemplate();

            var bgBorder = FindVisualChild<Border>(TaskbarButton, "BackgroundBorder");
            var pressedBorder = FindVisualChild<Border>(TaskbarButton, "PressedBorder");
            var pressedStrokeBorder = FindVisualChild<Border>(TaskbarButton, "PressedStrokeBorder");
            var activeHoverBorder = FindVisualChild<Border>(TaskbarButton, "ActiveHoverBorder");
            var activePressedBorder = FindVisualChild<Border>(TaskbarButton, "ActivePressedBorder");
            var strokeBorder = FindVisualChild<Border>(TaskbarButton, "StrokeBorder");
            var activeHoverStrokeBorder = FindVisualChild<Border>(TaskbarButton, "ActiveHoverStrokeBorder");
            var activePressedStrokeBorder = FindVisualChild<Border>(TaskbarButton, "ActivePressedStrokeBorder");
            var contentPresenter = FindVisualChild<ContentPresenter>(TaskbarButton, "ContentPresenter");

            if (bgBorder != null)
            {
                _backgroundVisual = ElementCompositionPreview.GetElementVisual(bgBorder);
                _compositor = _backgroundVisual?.Compositor;
            }
            if (pressedBorder != null)
            {
                _pressedVisual = ElementCompositionPreview.GetElementVisual(pressedBorder);
            }
            if (pressedStrokeBorder != null)
            {
                _pressedStrokeVisual = ElementCompositionPreview.GetElementVisual(pressedStrokeBorder);
            }
            if (activeHoverBorder != null)
            {
                _activeHoverVisual = ElementCompositionPreview.GetElementVisual(activeHoverBorder);
            }
            if (activePressedBorder != null)
            {
                _activePressedVisual = ElementCompositionPreview.GetElementVisual(activePressedBorder);
            }
            if (strokeBorder != null)
            {
                _strokeVisual = ElementCompositionPreview.GetElementVisual(strokeBorder);
            }
            if (activeHoverStrokeBorder != null)
            {
                _activeHoverStrokeVisual = ElementCompositionPreview.GetElementVisual(activeHoverStrokeBorder);
            }
            if (activePressedStrokeBorder != null)
            {
                _activePressedStrokeVisual = ElementCompositionPreview.GetElementVisual(activePressedStrokeBorder);
            }
            if (contentPresenter != null)
            {
                _contentVisual = ElementCompositionPreview.GetElementVisual(contentPresenter);
            }
        }

        // the look of the button for hover, press and an open flyout, as fades between the layers of its template
        private void UpdateVisualState()
        {
            EnsureCompositionElements();
            if (_compositor == null) return;

            // stroke layers fade only across the rest/engaged boundary and snap between engaged states, so two 1px
            // edges never crossfade and flicker; fills and the content dim always fade
            bool engaged = _isPointerOver || _isPressed || _isFlyoutActive;
            bool animate = engaged != _wasEngaged;
            _wasEngaged = engaged;
            int Dur(int ms) => animate ? ms : 0;

            if (!_isFlyoutActive)
            {
                // flyout closed
                AnimateVisualOpacity(_activeHoverStrokeVisual, 0.0f, Dur(ExitStrokeDurationMs));
                AnimateVisualOpacity(_activePressedStrokeVisual, 0.0f, Dur(ExitStrokeDurationMs));

                if (_isPressed)
                {
                    AnimateVisualOpacity(_backgroundVisual, 0.0f, PressDurationMs);
                    AnimateVisualOpacity(_activeHoverVisual, 0.0f, PressDurationMs);
                    AnimateVisualOpacity(_activePressedVisual, 0.0f, PressDurationMs);
                    AnimateVisualOpacity(_pressedVisual, 1.0f, PressDurationMs);
                    // the pressed border snaps while the fill crossfades; StrokeBorder is off here, it
                    // would shift the pressed target
                    AnimateVisualOpacity(_pressedStrokeVisual, 1.0f, Dur(PressDurationMs));
                    AnimateVisualOpacity(_strokeVisual, 0.0f, Dur(PressDurationMs));
                }
                else if (_isPointerOver)
                {
                    AnimateVisualOpacity(_backgroundVisual, 1.0f, HoverBackgroundDurationMs, HoverBackgroundDelayMs);
                    AnimateVisualOpacity(_activeHoverVisual, 0.0f, HoverBackgroundDurationMs);
                    AnimateVisualOpacity(_activePressedVisual, 0.0f, HoverBackgroundDurationMs);
                    AnimateVisualOpacity(_pressedVisual, 0.0f, HoverBackgroundDurationMs);
                    AnimateVisualOpacity(_pressedStrokeVisual, 0.0f, Dur(PressDurationMs));
                    AnimateVisualOpacity(_strokeVisual, 1.0f, Dur(HoverStrokeDurationMs));
                }
                else
                {
                    AnimateVisualOpacity(_backgroundVisual, 0.0f, ExitBackgroundDurationMs);
                    AnimateVisualOpacity(_activeHoverVisual, 0.0f, ExitBackgroundDurationMs);
                    AnimateVisualOpacity(_activePressedVisual, 0.0f, ExitBackgroundDurationMs);
                    AnimateVisualOpacity(_pressedVisual, 0.0f, ExitBackgroundDurationMs);
                    AnimateVisualOpacity(_pressedStrokeVisual, 0.0f, Dur(PressDurationMs));
                    AnimateVisualOpacity(_strokeVisual, 0.0f, Dur(ExitStrokeDurationMs));
                }
            }
            else
            {
                // flyout open
                AnimateVisualOpacity(_strokeVisual, 0.0f, Dur(ExitStrokeDurationMs));
                AnimateVisualOpacity(_pressedStrokeVisual, 0.0f, Dur(PressDurationMs));

                if (_isPressed)
                {
                    AnimateVisualOpacity(_backgroundVisual, 0.0f, PressDurationMs);
                    AnimateVisualOpacity(_activeHoverVisual, 0.0f, PressDurationMs);
                    AnimateVisualOpacity(_activePressedVisual, 1.0f, PressDurationMs);
                    AnimateVisualOpacity(_pressedVisual, 0.0f, PressDurationMs);

                    AnimateVisualOpacity(_activeHoverStrokeVisual, 0.0f, Dur(PressDurationMs));
                    AnimateVisualOpacity(_activePressedStrokeVisual, 1.0f, Dur(PressDurationMs));
                }
                else if (_isPointerOver)
                {
                    AnimateVisualOpacity(_backgroundVisual, 0.0f, HoverBackgroundDurationMs, HoverBackgroundDelayMs);
                    AnimateVisualOpacity(_activeHoverVisual, 1.0f, HoverBackgroundDurationMs, HoverBackgroundDelayMs);
                    AnimateVisualOpacity(_activePressedVisual, 0.0f, HoverBackgroundDurationMs);
                    AnimateVisualOpacity(_pressedVisual, 0.0f, HoverBackgroundDurationMs);

                    AnimateVisualOpacity(_activeHoverStrokeVisual, 1.0f, Dur(HoverStrokeDurationMs));
                    AnimateVisualOpacity(_activePressedStrokeVisual, 0.0f, Dur(HoverStrokeDurationMs));
                }
                else
                {
                    // active rest; looks like hover
                    AnimateVisualOpacity(_backgroundVisual, 1.0f, ExitBackgroundDurationMs);
                    AnimateVisualOpacity(_activeHoverVisual, 0.0f, ExitBackgroundDurationMs);
                    AnimateVisualOpacity(_activePressedVisual, 0.0f, ExitBackgroundDurationMs);
                    AnimateVisualOpacity(_pressedVisual, 0.0f, ExitBackgroundDurationMs);

                    AnimateVisualOpacity(_strokeVisual, 1.0f, Dur(ExitStrokeDurationMs));
                    AnimateVisualOpacity(_activeHoverStrokeVisual, 0.0f, Dur(ExitStrokeDurationMs));
                    AnimateVisualOpacity(_activePressedStrokeVisual, 0.0f, Dur(ExitStrokeDurationMs));
                }
            }

            if (_contentVisual != null)
            {
                if (_isPressed)
                {
                    AnimateVisualOpacity(_contentVisual, PressContentOpacity, PressDurationMs);
                }
                else
                {
                    AnimateVisualOpacity(_contentVisual, 1.0f, PressDurationMs);
                }
            }
        }

        // the opacity of one layer to the target over the duration; 0 ms sets it at once
        private void AnimateVisualOpacity(Visual? visual, float targetOpacity, int durationMs, int delayMs = 0)
        {
            if (visual == null || _compositor == null) return;

            if (durationMs <= 0)
            {
                visual.Opacity = targetOpacity;
                return;
            }

            var anim = _compositor.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(1.0f, targetOpacity);
            anim.Duration = TimeSpan.FromMilliseconds(durationMs);
            if (delayMs > 0)
            {
                anim.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            }
            visual.StartAnimation("Opacity", anim);
        }

        // the first element of the type with the name, anywhere under parent
        private static T? FindVisualChild<T>(DependencyObject parent, string name) where T : FrameworkElement
        {
            if (parent == null) return null;
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T element && element.Name == name)
                {
                    return element;
                }
                T? result = FindVisualChild<T>(child, name);
                if (result != null) return result;
            }
            return null;
        }


        // === pointer ===

        // the pointer came over the button:
        // it shows its hover look
        private void TaskbarButton_PointerEntered(object sender, PointerRoutedEventArgs? e)
        {
            EnsureCompositionElements();
            if (_compositor == null)
            {
                _isPointerOver = false;
                return;
            }

            _isPointerOver = true;
            UpdateVisualState();
        }

        // the pointer left the button:
        // it goes back to rest; not during a drag, where the pointer can run ahead of the window
        private void TaskbarButton_PointerExited(object sender, PointerRoutedEventArgs? e)
        {
            if (_isDragging) return;

            _isPointerOver = false;
            _isPressed = false;
            UpdateVisualState();

            if (_contentVisual != null)
            {
                _contentVisual.Opacity = 1.0f;
            }
        }

        // the left button went down on the button:
        // it shows its press look, and the place a drag would start from is kept
        private void TaskbarButton_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var ptr = e?.GetCurrentPoint(TaskbarButton);
            if (ptr != null && !ptr.Properties.IsLeftButtonPressed) return;

            _suppressClick = false;

            // skip all drag bookkeeping while the position is locked or follows the tray; press feedback and
            // the click that toggles stay live
            if (!App.IsPositionLocked && !App.IsBeforeTray && NativeMethods.GetCursorPos(out var cursorPos))
            {
                _dragTaskbar = FindTargetTaskbar(WinTaskbarService.Instance.DiscoverNow());
                bool isVertical = _dragTaskbar?.IsVertical ?? false;

                _dragStartCursorAlong = isVertical ? cursorPos.Y : cursorPos.X;
                _dragStartWindowAlong = isVertical ? _currentScreenRect.Y : _currentScreenRect.X;
                _isPotentialDrag = true;
                _isDragging = false;
            }

            _isPressed = true;
            // the visual state also drives the content press dim
            UpdateVisualState();
        }

        // the pointer moved while the button is held:
        // past the threshold the widget follows it along the taskbar
        private void TaskbarButton_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isPotentialDrag || !_isEmbedded || _taskbarHwnd == IntPtr.Zero) return;

            if (!NativeMethods.GetCursorPos(out var currentCursorPos)) return;

            // the drag runs along the taskbar, X on a horizontal one and Y on a vertical one
            bool isVertical = _dragTaskbar?.IsVertical ?? false;
            int delta = (isVertical ? currentCursorPos.Y : currentCursorPos.X) - _dragStartCursorAlong;

            if (!_isDragging && Math.Abs(delta) >= DragThresholdPixels)
            {
                _isDragging = true;

                // the click guard goes up at the first moved pixel: ButtonBase raises Click from its PointerReleased
                // class handler, ahead of ours, so a guard set at drag end is too late; the next press clears it
                _suppressClick = true;

                if (e != null)
                {
                    TaskbarButton.CapturePointer(e.Pointer);
                }
            }

            if (_isDragging && _dragTaskbar != null)
            {
                double scale = (_dragTaskbar.Dpi > 0 ? _dragTaskbar.Dpi : 96.0) / 96.0;
                int barStart = isVertical ? _dragTaskbar.Rect.Y : _dragTaskbar.Rect.X;
                int lengthPx = isVertical ? _currentScreenRect.Height : _currentScreenRect.Width;
                int currentAlong = isVertical ? _currentScreenRect.Y : _currentScreenRect.X;

                int targetAlong = barStart + ClampOffsetPx(_dragTaskbar, _dragStartWindowAlong + delta - barStart, lengthPx);

                if (targetAlong != currentAlong)
                {
                    _currentScreenRect = isVertical
                        ? new RectInt32(_currentScreenRect.X, targetAlong, _currentScreenRect.Width, _currentScreenRect.Height)
                        : new RectInt32(targetAlong, _currentScreenRect.Y, _currentScreenRect.Width, _currentScreenRect.Height);
                    WinTaskbarEmbedder.Position(_hwnd, _taskbarHwnd, _currentScreenRect);

                    CurrentOffsetDip = (int)Math.Round((targetAlong - barStart) / scale);
                }
            }
        }

        // the button was let go:
        // a drag ends, the press look goes, the hover look stays while the pointer is still over the button
        private void TaskbarButton_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_isDragging && e != null)
            {
                try { TaskbarButton.ReleasePointerCapture(e.Pointer); } catch { }
            }

            EndDrag();

            _isPressed = false;

            // still over the button in its new position
            bool isOverNow = false;
            if (NativeMethods.GetCursorPos(out var pt))
            {
                isOverNow = (pt.X >= _currentScreenRect.X && pt.X <= _currentScreenRect.X + _currentScreenRect.Width &&
                             pt.Y >= _currentScreenRect.Y && pt.Y <= _currentScreenRect.Y + _currentScreenRect.Height);
            }
            _isPointerOver = isOverNow;
            UpdateVisualState();
        }

        // the pointer capture was lost:
        // a drag ends and the button goes back to rest
        private void TaskbarButton_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            EndDrag();
            TaskbarButton_PointerExited(sender, e);
        }

        // the pointer was canceled:
        // a drag ends and the button goes back to rest
        private void TaskbarButton_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            EndDrag();
            TaskbarButton_PointerExited(sender, e);
        }

        // a click on the button:
        // goes to the app, unless it is the release that ended a drag
        private void TaskbarButton_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressClick)
            {
                _suppressClick = false;
                return;
            }

            App.OnClick(this);
        }


        // === drag ===

        // the one place a drag is committed; release and capture loss both land here in no fixed order (or a capture
        // loss alone), the first one saves
        // (the click guard goes up in TaskbarButton_PointerMoved instead)
        private void EndDrag()
        {
            if (_isDragging)
            {
                _isDragging = false;
                RevertDropOnTaskButtons();
                SaveWindowState(wasOpen: true);

                // the offset is shared, so the widgets on the other taskbars take it too
                foreach (var widget in _host.Followers.Prepend(_host.Lead))
                {
                    if (widget != null && widget != this && widget._isEmbedded) widget.PositionOnTaskbar();
                }
            }

            _isPotentialDrag = false;
        }

        // a drop on the task buttons would hide the widget at once (CalculateScreenRect), so it goes back to where the
        // drag started
        private void RevertDropOnTaskButtons()
        {
            if (_dragTaskbar == null) return;

            var (_, taskButtons) = _trayTracker.Read(_dragTaskbar.Hwnd);
            if (taskButtons is not RectInt32 buttons) return;

            bool isVertical = _dragTaskbar.IsVertical;
            double scale = (_dragTaskbar.Dpi > 0 ? _dragTaskbar.Dpi : 96.0) / 96.0;
            int barStart = isVertical ? _dragTaskbar.Rect.Y : _dragTaskbar.Rect.X;
            int offsetPx = (isVertical ? _currentScreenRect.Y : _currentScreenRect.X) - barStart;
            int lengthPx = isVertical ? _currentScreenRect.Height : _currentScreenRect.Width;
            int gapPx = (int)Math.Round(TaskButtonGapDip * scale);

            if (!TaskbarWidgetPlacement.IsNearTaskButtons(_dragTaskbar, offsetPx, lengthPx, buttons, gapPx)) return;

            CurrentOffsetDip = (int)Math.Round((_dragStartWindowAlong - barStart) / scale);
            PositionOnTaskbar();
        }
    }
}
