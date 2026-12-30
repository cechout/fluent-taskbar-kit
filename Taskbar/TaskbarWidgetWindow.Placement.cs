using Microsoft.UI.Dispatching;
using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Graphics;


namespace FluentTaskbarKit.Taskbar
{
    // where the widget sits: its rect on the taskbar, the task buttons and the tray it gives way to, the taskbars it
    // follows and the followers on the other chosen monitors
    public sealed partial class TaskbarWidgetWindow
    {
        // === constants ===

        // in DIP, scaled to the taskbar DPI; inner faces the desktop, outer the screen edge (above and below the
        // widget on a bottom taskbar)
        public const double InnerMarginDip = 2.5;
        public const double OuterMarginDip = 2.0;
        // the small taskbar sets its own buttons closer to its edges (WinTaskbarInfo.IsCompact)
        public const double CompactInnerMarginDip = 0.8;
        public const double CompactOuterMarginDip = 0.2;
        private const int AnchorOffsetDip = 10; // to the anchored end of the taskbar
        private const int TaskbarEndPaddingDip = 10; // minimum to both ends of the taskbar

        // task buttons and tray, in DIP
        private const int TaskButtonGapDip = 8; // the least room to the task buttons; less hides the widget
        private const int TrayGapDip = 4; // to the tray, before it (TaskbarWidgetBeforeTray)

        // fixed; (could become a user setting)
        private const TaskbarEnd AnchoredEnd = TaskbarEnd.Start;

        // in ms; the tick that keeps the z-order and follows the task buttons and the tray
        private const int TrackingIntervalMs = 1000;


        // === fields ===

        private RectInt32 _currentScreenRect; // the window on screen, in px

        // tray and task button bounds, so the widget never covers a button
        private readonly WinTaskbarTrayTracker _trayTracker = new();

        // taskbar snapshot the widget was last laid out for; FollowTaskbar compares against it to skip polls that
        // only changed a secondary taskbar
        private WinTaskbarInfo? _placedTaskbar;

        // the edge of the taskbar the widget was last laid out for; bottom before the first placement
        private ScreenEdge PlacedEdge => _placedTaskbar?.Edge ?? ScreenEdge.Bottom;

        // the drag offset of that edge; AnchorOffsetDip until one is saved
        private int CurrentOffsetDip
        {
            get => _host.OffsetsDip.TryGetValue(PlacedEdge, out int offsetDip) ? offsetDip : AnchorOffsetDip;
            set => _host.OffsetsDip[PlacedEdge] = value;
        }

        private bool _isTrackingTaskbar;
        private DispatcherQueueTimer? _zOrderTimer; // the 1 s tick: z-order, task buttons and tray


        // === placement ===

        // repositions the embedded widget for the current content length and taskbar edge
        internal void PositionOnTaskbar()
        {
            var targetTaskbar = FindTargetTaskbar(WinTaskbarService.Instance.DiscoverNow());
            if (targetTaskbar == null || targetTaskbar.Hwnd != _taskbarHwnd) return;

            ApplyEdgeLayout(targetTaskbar);
            var screenRect = CalculateScreenRect(targetTaskbar);

            StopMoveAnimation();
            _currentScreenRect = screenRect;
            WinTaskbarEmbedder.Position(_hwnd, _taskbarHwnd, screenRect);

            if (_isContentFadedOut && HasLength(screenRect)) FadeContent(show: true, onCompleted: null);
        }

        // the widget rect on the given taskbar:
        // - length from the app (ITaskbarWidgetContent.GetLengthDip)
        // - position from the drag offset of the matching orientation
        // - kept inside the taskbar the same way a drag is
        // - before the tray instead when that is on (on a secondary taskbar its clock button); while the tray is not
        //   found yet it keeps the drag offset
        // - zero length, so gone, while it would cover a task button, until the buttons leave room again
        private RectInt32 CalculateScreenRect(WinTaskbarInfo taskbar)
        {
            double scale = taskbar.Scale;
            int lengthPx = (int)(WidgetContent.GetLengthDip() * scale);
            int innerMarginPx = (int)Math.Round((taskbar.IsCompact ? CompactInnerMarginDip : InnerMarginDip) * scale);
            int outerMarginPx = (int)Math.Round((taskbar.IsCompact ? CompactOuterMarginDip : OuterMarginDip) * scale);
            int offsetPx = ClampOffsetPx(taskbar, (int)(CurrentOffsetDip * scale), lengthPx);
            int buttonGapPx = (int)Math.Round(TaskButtonGapDip * scale);

            var (tray, taskButtons) = _trayTracker.Read(taskbar.Hwnd);

            if (WidgetContent.IsBeforeTray && tray is RectInt32 trayRect)
            {
                int? beforeTray = TaskbarWidgetPlacement.CalculateBeforeTrayOffset(
                    taskbar,
                    trayRect,
                    taskButtons,
                    lengthPx,
                    (int)Math.Round(TrayGapDip * scale),
                    buttonGapPx);

                if (beforeTray is int trayOffsetPx)
                {
                    offsetPx = trayOffsetPx;
                }
                else
                {
                    lengthPx = 0;
                }
            }
            else if (taskButtons is RectInt32 buttons && TaskbarWidgetPlacement.IsNearTaskButtons(taskbar, offsetPx, lengthPx, buttons, buttonGapPx))
            {
                lengthPx = 0;
            }

            return TaskbarWidgetPlacement.Calculate(
                taskbar,
                AnchoredEnd,
                offsetPx,
                lengthPx,
                innerMarginPx,
                outerMarginPx);
        }

        // the tray grows and shrinks and the task buttons come and go without a change to the taskbar rect, so the
        // tracking tick asks again; not during a drag, which places the widget itself
        private void FollowTaskButtons()
        {
            if (_isClosed || !_isEmbedded || _isOrphaned || _isDragging || _taskbarHwnd == IntPtr.Zero || _placedTaskbar == null) return;

            var screenRect = CalculateScreenRect(_placedTaskbar);
            if (screenRect == _currentScreenRect) return;

            var previous = _currentScreenRect;
            _currentScreenRect = screenRect;

            // no room left: fade out, then shrink to nothing
            if (HasLength(previous) && !HasLength(screenRect))
            {
                StopMoveAnimation();
                FadeContent(show: false, onCompleted: () => WinTaskbarEmbedder.Position(_hwnd, _taskbarHwnd, _currentScreenRect));
                return;
            }

            // room again: in place at once, then fade in
            if (!HasLength(previous) && HasLength(screenRect))
            {
                StopMoveAnimation();
                WinTaskbarEmbedder.Position(_hwnd, _taskbarHwnd, screenRect);
                FadeContent(show: true, onCompleted: null);
                return;
            }

            // the tray or the buttons moved: slide over; a new length (or still no room) jumps
            if (HasLength(screenRect) && previous.Width == screenRect.Width && previous.Height == screenRect.Height)
            {
                AnimateMove(previous, screenRect);
                return;
            }

            StopMoveAnimation();
            WinTaskbarEmbedder.Position(_hwnd, _taskbarHwnd, screenRect);
        }

        // true for a rect with room; the rect of a widget hidden by the task buttons has no length
        private static bool HasLength(RectInt32 rect) => rect.Width > 0 && rect.Height > 0;

        // on: no dragging, the widget moves to the tray; off: back to the saved drag offset
        internal void ApplyBeforeTray()
        {
            this.DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;

                EndDrag();
                _trayTracker.Reset();

                if (_isEmbedded && _taskbarHwnd != IntPtr.Zero)
                {
                    WidgetContent.HideAttached();
                    PositionOnTaskbar();
                }
            });
        }

        // keeps an offset along the taskbar at least TaskbarEndPaddingDip away from both of its ends; the start end
        // wins when the widget is too long to honor both
        private static int ClampOffsetPx(WinTaskbarInfo taskbar, int offsetPx, int lengthPx)
        {
            double scale = taskbar.Scale;
            int paddingPx = (int)Math.Round(TaskbarEndPaddingDip * scale);
            int barLength = taskbar.IsVertical ? taskbar.Rect.Height : taskbar.Rect.Width;

            int minOffset = paddingPx;
            int maxOffset = barLength - lengthPx - paddingPx;
            if (maxOffset < minOffset) maxOffset = minOffset;

            return Math.Clamp(offsetPx, minOffset, maxOffset);
        }

        // turns the content and the button padding to the taskbar edge; the app lays its content out
        // (ITaskbarWidgetContent.ApplyEdgeLayout), the padding follows the content, not the edge (unlike the margins in
        // CalculateScreenRect)
        private void ApplyEdgeLayout(WinTaskbarInfo taskbar)
        {
            _placedTaskbar = taskbar;

            WidgetContent.ApplyEdgeLayout(this, taskbar);
            TaskbarButton.Padding = WidgetContent.GetButtonPadding(taskbar);
        }


        // === taskbar tracking ===

        // follows the taskbar while embedded; an edge move, a resolution or scaling change and an explorer.exe restart
        // all arrive as a changed snapshot
        private void StartTrackingTaskbar()
        {
            if (_isTrackingTaskbar) return;
            _isTrackingTaskbar = true;

            // the lead polls for all windows (OnTaskbarsChanged); a follower only runs its own tick
            if (!_isFollower)
            {
                WinTaskbarService.Instance.TaskbarsChanged += OnTaskbarsChanged;
                WinTaskbarService.Instance.Start();
            }

            // on a timer, since explorer.exe builds its taskbar island at no fixed point after a restart; the same tick
            // follows the task buttons and the tray
            _zOrderTimer = DispatcherQueue.CreateTimer();
            _zOrderTimer.Interval = TimeSpan.FromMilliseconds(TrackingIntervalMs);
            _zOrderTimer.Tick += (s, e) =>
            {
                if (_isEmbedded && !_isOrphaned && _taskbarHwnd != IntPtr.Zero)
                {
                    WinTaskbarEmbedder.KeepAboveShell(_hwnd, _taskbarHwnd);
                    FollowTaskButtons();
                }
            };
            _zOrderTimer.Start();
        }

        // ends the polling (the lead) and the tick
        private void StopTrackingTaskbar()
        {
            if (!_isTrackingTaskbar) return;
            _isTrackingTaskbar = false;

            if (!_isFollower)
            {
                WinTaskbarService.Instance.TaskbarsChanged -= OnTaskbarsChanged;
                WinTaskbarService.Instance.Stop();
            }

            _zOrderTimer?.Stop();
            _zOrderTimer = null;
        }

        // the taskbars changed; raised on the polling thread
        private void OnTaskbarsChanged(IReadOnlyList<WinTaskbarInfo> taskbars)
        {
            this.DispatcherQueue.TryEnqueue(() =>
            {
                FollowTaskbar(FindTargetTaskbar(taskbars));
                if (_isClosed || _host.Lead != this) return; // rebuilt, the new lead brings the followers

                foreach (var follower in _host.Followers.ToList())
                {
                    follower.FollowTaskbar(follower.FindTargetTaskbar(taskbars));
                }
                SyncFollowers();
            });
        }

        // a new taskbar handle means explorer.exe rebuilt the taskbar, maybe with the child widget, so that case
        // rebuilds (a follower is replaced by SyncFollowers instead); an empty snapshot mid restart is skipped
        // an open flyout is closed, not moved; the next click opens it at the new place
        private void FollowTaskbar(WinTaskbarInfo? targetTaskbar)
        {
            if (_isClosed || !_isEmbedded || targetTaskbar == null || targetTaskbar == _placedTaskbar) return;

            if (targetTaskbar.Hwnd != _taskbarHwnd)
            {
                if (_isFollower) return;

                WidgetContent.HideAttached();
                _host.Recreate(restoreFlyout: false);
                return;
            }

            WidgetContent.HideAttached();
            PositionOnTaskbar();
        }


        // === monitors ===

        // the lead takes the first chosen taskbar, a follower its own
        private WinTaskbarInfo? FindTargetTaskbar(IReadOnlyList<WinTaskbarInfo> taskbars)
        {
            return _isFollower
                ? taskbars.FirstOrDefault(t => t.Hwnd == _followerTaskbarHwnd)
                : _host.ResolveTargetTaskbars(taskbars).FirstOrDefault();
        }

        // whether the point lies on this window while it is embedded
        internal bool ContainsScreenPoint(int x, int y)
        {
            if (!_isEmbedded) return false;

            var rect = _currentScreenRect;
            return x >= rect.X && x <= rect.X + rect.Width && y >= rect.Y && y <= rect.Y + rect.Height;
        }

        // the window rect on the screen, in physical px; where a running slide has it right now
        public RectInt32 GetScreenRect()
        {
            NativeMethods.GetWindowRect(_hwnd, out var rect);
            return new RectInt32(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        }

        // a new choice of monitors: a new first taskbar rebuilds the lead there, otherwise only the followers change
        internal void ApplyMonitors()
        {
            this.DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || !_isEmbedded || _host.Lead != this) return;

                var targetTaskbar = FindTargetTaskbar(WinTaskbarService.Instance.DiscoverNow());
                if (targetTaskbar != null && targetTaskbar.Hwnd != _taskbarHwnd)
                {
                    WidgetContent.HideAttached();
                    _host.Recreate(restoreFlyout: false);
                    return;
                }

                SyncFollowers();
            });
        }

        // one follower per chosen taskbar after the first: one whose taskbar left the choice or the screen is put away,
        // a missing one is taken from the spares or built
        private void SyncFollowers()
        {
            if (_isFollower || _isClosed || !_isEmbedded || _host.Lead != this) return;

            // spares of an earlier lead show a content state that is gone
            foreach (var spare in _host.SpareFollowers.Where(f => f.Generation != Generation).ToList())
            {
                _host.SpareFollowers.Remove(spare);
                spare.SafeDestroy(releaseContent: false);
            }

            var targets = _host.ResolveTargetTaskbars(WinTaskbarService.Instance.DiscoverNow()).Skip(1).ToList();

            foreach (var follower in _host.Followers.ToList())
            {
                if (follower._isOrphaned || !targets.Any(t => t.Hwnd == follower._followerTaskbarHwnd))
                {
                    ParkFollower(follower);
                }
            }

            foreach (var taskbar in targets)
            {
                if (_host.Followers.Any(f => f._followerTaskbarHwnd == taskbar.Hwnd)) continue;

                var follower = _host.SpareFollowers.FirstOrDefault();
                if (follower != null)
                {
                    _host.SpareFollowers.Remove(follower);
                    follower._followerTaskbarHwnd = taskbar.Hwnd;
                    follower._embedAttempt = 0;
                    follower._embedGaveUp = false;
                    WidgetContent.OnRenderingActiveChanged(follower, true);
                    follower._appWindow.Show(false);
                    follower.EmbedIntoTaskbar();
                }
                else
                {
                    follower = new TaskbarWidgetWindow(_host, taskbar.Hwnd);
                }

                _host.Followers.Add(follower);
            }
        }

        // detached and hidden for reuse; a dead one (explorer.exe took it) is dropped
        private void ParkFollower(TaskbarWidgetWindow follower)
        {
            _host.Followers.Remove(follower);

            if (follower._isOrphaned || follower._isClosed || !NativeMethods.IsWindow(follower._hwnd))
            {
                follower.SafeDestroy(releaseContent: false);
                return;
            }

            WidgetContent.OnRenderingActiveChanged(follower, false);
            follower.StopTrackingTaskbar();

            if (follower._taskbarHwnd != IntPtr.Zero)
            {
                WinTaskbarEmbedder.Detach(follower._hwnd);
                follower._taskbarHwnd = IntPtr.Zero;
                follower._isEmbedded = false;
            }

            follower._appWindow.Hide();
            follower.ResetContentVisual();
            _host.SpareFollowers.Add(follower);
        }
    }
}
