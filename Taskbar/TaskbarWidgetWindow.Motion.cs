using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Hosting;
using System;
using System.Numerics;
using Windows.Graphics;


namespace FluentTaskbarKit.Taskbar
{
    // the motion of the widget: the startup and exit of the button, the fade while the task buttons leave no room and
    // the follow slide of the window
    public sealed partial class TaskbarWidgetWindow
    {
        // === constants ===

        // --- startup animation ---
        public const int TaskbarStartupSlideDistanceDip = 40;
        public const int TaskbarStartupDurationMs = 260;
        public const int TaskbarStartupDelayMs = 1200; // until window and content are ready
        public const float TaskbarStartupStartOpacity = 0.0f;

        // --- placement animations ---
        // in ms; the follow slide moves the window along the startup curve (Fluent 2 decelerate), the exit plays the
        // startup slide backwards on the mirrored curve (Fluent 2 accelerate)
        private const int MoveFrameIntervalMs = 16; // one step of the follow slide, a frame at 60 Hz
        private const int TrayFollowDurationMs = 260; // a move after the tray or the task buttons, same size only
        private const int TaskbarExitDurationMs = 200; // on close
        private const int RoomFadeDurationMs = 120; // out when the task buttons leave no room, in once they do again


        // === fields ===

        // the follow slide: the window rect it started from and goes to, per frame on _moveTimer
        private DispatcherQueueTimer? _moveTimer;
        private readonly System.Diagnostics.Stopwatch _moveClock = new();
        private RectInt32 _moveFrom;
        private RectInt32 _moveTo;
        private RectInt32 _moveShown; // where the window is right now while sliding

        private bool _isContentFadedOut; // no room, the button is faded out (RoomFadeDurationMs)
        private bool _isClosingAnimated; // the exit plays, CloseWidget finishes once it is done
        private int _contentAnimationId; // a newer content animation makes the completion of an older one a no-op


        // === follow slide ===

        // the window itself moves, frame by frame, so nothing is clipped at its edge; from wherever a running slide got to
        private void AnimateMove(RectInt32 from, RectInt32 target)
        {
            if (_moveTimer?.IsRunning != true) _moveShown = from;
            _moveFrom = _moveShown;
            _moveTo = target;
            _moveClock.Restart();

            if (_moveTimer == null)
            {
                _moveTimer = DispatcherQueue.CreateTimer();
                _moveTimer.Interval = TimeSpan.FromMilliseconds(MoveFrameIntervalMs);
                _moveTimer.Tick += (s, e) => StepMoveAnimation();
            }
            _moveTimer.Start();
        }

        // cubic-bezier(0, 0, 0, 1): x = t^3 and y = 3t^2 - 2t^3, so the eased value of progress p is y(cbrt(p))
        private void StepMoveAnimation()
        {
            if (_isClosed || _isOrphaned || !_isEmbedded || _taskbarHwnd == IntPtr.Zero)
            {
                StopMoveAnimation();
                return;
            }

            double progress = Math.Clamp(_moveClock.Elapsed.TotalMilliseconds / TrayFollowDurationMs, 0.0, 1.0);
            double t = Math.Cbrt(progress);
            double eased = (3 * t * t) - (2 * t * t * t);

            _moveShown = new RectInt32(
                _moveFrom.X + (int)Math.Round((_moveTo.X - _moveFrom.X) * eased),
                _moveFrom.Y + (int)Math.Round((_moveTo.Y - _moveFrom.Y) * eased),
                _moveTo.Width,
                _moveTo.Height);
            WinTaskbarEmbedder.Position(_hwnd, _taskbarHwnd, _moveShown);

            if (progress >= 1.0) StopMoveAnimation();
        }

        // ends the follow slide where the window is
        private void StopMoveAnimation()
        {
            _moveTimer?.Stop();
        }


        // === button animations ===

        // the button slides in from the screen edge of its taskbar and fades in
        private void PlayStartupAnimation()
        {
            if (TaskbarButton == null) return;
            var visual = ElementCompositionPreview.GetElementVisual(TaskbarButton);
            var compositor = visual?.Compositor;
            if (compositor == null) return;

            var targetTaskbar = FindTargetTaskbar(WinTaskbarService.Instance.DiscoverNow());
            var startOffset = targetTaskbar != null
                ? GetStartupSlideOffset(targetTaskbar)
                : new Vector3(0, TaskbarStartupSlideDistanceDip, 0);

            // Fluent 2 decelerate, cubic-bezier(0, 0, 0, 1)
            var easeOut = compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.0f, 0.0f),
                new Vector2(0.0f, 1.0f));

            var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
            offsetAnim.InsertKeyFrame(0.0f, startOffset);
            offsetAnim.InsertKeyFrame(1.0f, new Vector3(0, 0, 0), easeOut);
            offsetAnim.Duration = TimeSpan.FromMilliseconds(TaskbarStartupDurationMs);
            visual.StartAnimation("Offset", offsetAnim);

            if (TaskbarStartupStartOpacity < 1.0f)
            {
                var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
                opacityAnim.InsertKeyFrame(0.0f, TaskbarStartupStartOpacity);
                opacityAnim.InsertKeyFrame(1.0f, 1.0f, easeOut);
                opacityAnim.Duration = TimeSpan.FromMilliseconds(TaskbarStartupDurationMs);
                visual.StartAnimation("Opacity", opacityAnim);
            }
            else
            {
                visual.Opacity = 1.0f;
            }
        }

        // the startup slide comes in from the screen edge the taskbar is docked to
        private static Vector3 GetStartupSlideOffset(WinTaskbarInfo taskbar)
        {
            float distance = (float)(TaskbarStartupSlideDistanceDip * taskbar.Scale);

            return taskbar.Edge switch
            {
                ScreenEdge.Top => new Vector3(0, -distance, 0),
                ScreenEdge.Left => new Vector3(-distance, 0, 0),
                ScreenEdge.Right => new Vector3(distance, 0, 0),
                _ => new Vector3(0, distance, 0)
            };
        }

        // the button fades out or back in, on its own visual (the one the startup slide moves)
        private void FadeContent(bool show, Action? onCompleted)
        {
            _isContentFadedOut = !show;

            var visual = TaskbarButton != null ? ElementCompositionPreview.GetElementVisual(TaskbarButton) : null;
            if (visual == null)
            {
                onCompleted?.Invoke();
                return;
            }

            var compositor = visual.Compositor;
            var fade = compositor.CreateScalarKeyFrameAnimation();
            if (show) fade.InsertKeyFrame(0.0f, 0.0f);
            fade.InsertKeyFrame(1.0f, show ? 1.0f : 0.0f);
            fade.Duration = TimeSpan.FromMilliseconds(RoomFadeDurationMs);

            RunContentAnimation(visual, () => visual.StartAnimation("Opacity", fade), onCompleted);
        }

        // the startup slide backwards: towards the screen edge and out
        private void PlayExitAnimation(Action? onCompleted)
        {
            var visual = TaskbarButton != null ? ElementCompositionPreview.GetElementVisual(TaskbarButton) : null;
            if (visual == null || _placedTaskbar == null)
            {
                onCompleted?.Invoke();
                return;
            }

            var compositor = visual.Compositor;

            // Fluent 2 accelerate, cubic-bezier(1, 0, 1, 1), the mirror of the startup decelerate
            var easeIn = compositor.CreateCubicBezierEasingFunction(new Vector2(1.0f, 0.0f), new Vector2(1.0f, 1.0f));

            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(1.0f, GetStartupSlideOffset(_placedTaskbar), easeIn);
            slide.Duration = TimeSpan.FromMilliseconds(TaskbarExitDurationMs);

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1.0f, TaskbarStartupStartOpacity, easeIn);
            fade.Duration = TimeSpan.FromMilliseconds(TaskbarExitDurationMs);

            RunContentAnimation(visual, () =>
            {
                visual.StartAnimation("Offset", slide);
                visual.StartAnimation("Opacity", fade);
            }, onCompleted);
        }

        // one scoped batch per animation; only the newest one completes
        private void RunContentAnimation(Visual visual, Action start, Action? onCompleted)
        {
            int id = ++_contentAnimationId;
            var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            start();
            batch.End();
            batch.Completed += (s, e) =>
            {
                if (id == _contentAnimationId && !_isClosed) onCompleted?.Invoke();
            };
        }

        // the button back in place and opaque, for a window that is hidden now and shown again later
        private void ResetContentVisual()
        {
            _contentAnimationId++;
            _isContentFadedOut = false;
            StopMoveAnimation();

            var visual = TaskbarButton != null ? ElementCompositionPreview.GetElementVisual(TaskbarButton) : null;
            if (visual == null) return;

            visual.StopAnimation("Offset");
            visual.StopAnimation("Opacity");
            visual.Offset = Vector3.Zero;
            visual.Opacity = 1.0f;
        }
    }
}
