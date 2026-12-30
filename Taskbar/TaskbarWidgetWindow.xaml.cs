using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using WinUIEx;
using WinUIEx.Messaging;


namespace FluentTaskbarKit.Taskbar
{
    // the taskbar widget:
    // a child of Shell_TrayWnd (WS_CHILD via SetParent) rather than a window floating above it, so there is no z-order
    // contest and no flicker; its button holds the content of the app (ITaskbarWidgetContent), a click goes to the app
    // one window per chosen monitor (ITaskbarWidgetContent.MonitorKeys): TaskbarWidgetHost.Lead sits on the first
    // chosen taskbar and owns the followers on the others, which show the same content state, so it stays in step
    //
    // references:
    // https://devblogs.microsoft.com/oldnewthing/20130605-00/?p=4183 (cross-process child window embedding)
    // https://github.com/zhongyang219/TrafficMonitor (taskbar telemetry embedding reference)
    // https://learn.microsoft.com/en-us/windows/win32/inputdev/wm-mouseactivate
    public sealed partial class TaskbarWidgetWindow : Window
    {
        // === win32 api imports ===

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

        private const uint MB_ICONERROR = 0x00000010; // with the OK button, which is 0


        // === constants ===

        // where the window waits before it is embedded, in px; outside every screen
        private const int OffScreenPx = -10000;

        // embedding can fail transiently (start menu open, another app mid-embed), so it is retried before reporting
        private const int MaxEmbedAttempts = 5;
        private static readonly TimeSpan EmbedRetryDelay = TimeSpan.FromMilliseconds(500);


        // === fields ===

        // --- window ---
        private AppWindow _appWindow = null!; // set in Initialize
        private IntPtr _hwnd;
        private IntPtr _taskbarHwnd; // the parent; zero while detached
        private WindowMessageMonitor? _nonActivatingMonitor; // see WinNonActivatingWindow.Apply; must stay alive in field
        private bool _isEmbedded; // a child of the taskbar now
        private bool _embedGaveUp; // every embed attempt failed
        private int _embedAttempt;
        private bool _isClosed; // SafeDestroy ran
        private bool _isOrphaned; // the HWND died with explorer.exe; Hide and Close must not reach this window

        // only on a window a rebuild creates (and on a follower):
        // - skips the startup animation
        // - reopens an interrupted flyout
        private bool _isRebuild;
        private bool _restoreFlyoutAfterEmbed;

        // the widget this window belongs to, with the followers and the hidden windows
        private readonly TaskbarWidgetHost _host;
        private ITaskbarWidgetContent WidgetContent => _host.Content; // what the app puts into the widget

        // a follower sits on another chosen taskbar (SyncFollowers); a removed one is hidden and kept for reuse, like
        // TaskbarWidgetHost.RetainedLead (see the memory leak note at AppWindow_Closing)
        private readonly bool _isFollower;
        private IntPtr _followerTaskbarHwnd; // the taskbar a follower sits on


        // === public api ===

        // a child of the taskbar now
        public bool IsEmbedded => _isEmbedded;

        // embedded and with room on its taskbar, so a flyout can line up with it; false while the task buttons leave no
        // room or the widget found no taskbar to sit on
        public bool IsShownOnTaskbar => _isEmbedded && !_isOrphaned && HasLength(_currentScreenRect) && !_isContentFadedOut;

        // the widget this window belongs to
        public TaskbarWidgetHost Host => _host;

        // the content state this window shows (TaskbarWidgetHost.Generation); a spare of an older one is dropped
        internal int Generation { get; private set; }

        // the content of the app inside the button
        public UIElement? ContentElement { get; private set; }

        // true for a window on another chosen taskbar than the first
        public bool IsFollower => _isFollower;

        // the taskbar the widget sits on, zero while detached; the flyout opens on it
        public IntPtr TaskbarHwnd => _taskbarHwnd;

        // the taskbar the widget was last laid out for, null before the first placement
        public WinTaskbarInfo? PlacedTaskbar => _placedTaskbar;


        // === constructor ===

        // a new lead, or the rebuild path: the app keeps its content state for the window it replaces
        // (TaskbarWidgetHost.Recreate)
        internal TaskbarWidgetWindow(TaskbarWidgetHost host, bool isRebuild, bool restoreFlyout)
        {
            _host = host;
            _isRebuild = isRebuild;
            _restoreFlyoutAfterEmbed = restoreFlyout;
            Initialize();
        }

        // a follower on another taskbar, with the content state of the lead; no startup animation, it comes after the lead
        internal TaskbarWidgetWindow(TaskbarWidgetHost host, IntPtr taskbarHwnd)
        {
            _host = host;
            _isFollower = true;
            _followerTaskbarHwnd = taskbarHwnd;
            _isRebuild = true;
            Initialize();
        }

        // sets up a new widget window, a rebuild included:
        // - a transparent borderless presenter off screen
        // - the theme
        // - the pointer handlers
        // - the queued embed into the taskbar
        private void Initialize()
        {
            try
            {
                this.InitializeComponent();
                if (!_isFollower) _host.Lead = this;

                Generation = _host.Generation;
                AutomationProperties.SetName(TaskbarButton, WidgetContent.Name);
                ContentElement = WidgetContent.CreateContent(this);
                TaskbarButton.Content = ContentElement;

                _appWindow = this.AppWindow;
                _appWindow.IsShownInSwitchers = false;
                _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

                _host.LoadOffsets();

                // --- workaround: CreateForContextMenu crashes unpackaged ---
                // problem: OverlappedPresenter.CreateForContextMenu() throws a TargetInvocationException in unpackaged
                // apps (WindowsPackageType=None, the GitHub builds); a confirmed Microsoft repro matches this csproj:
                // https://github.com/microsoft/microsoft-ui-xaml/issues/6765
                // fix: the same result by hand via OverlappedPresenter.Create()
                var presenter = OverlappedPresenter.Create();
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                // deliberately no IsAlwaysOnTop: an embedded child is ordered inside the taskbar
                _appWindow.SetPresenter(presenter);

                // transparent, so the taskbar shows through; set while still a top level window (WinUIEx
                // TransparentTintBackdrop works through DWM, which only manages top level windows)
                this.SystemBackdrop = new TransparentTintBackdrop();

                // off screen before the first activation, so no frame flashes on the desktop
                _appWindow.Move(new Windows.Graphics.PointInt32(OffScreenPx, OffScreenPx));

                _appWindow.Closing += AppWindow_Closing;

                ApplyWindowsTheme();

                // registered with handledEventsToo: the Button marks the pointer events handled itself, so the widget
                // would never see them otherwise
                TaskbarButton.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(TaskbarButton_PointerPressed), true);
                TaskbarButton.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(TaskbarButton_PointerReleased), true);
                TaskbarButton.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(TaskbarButton_PointerMoved), true);
                TaskbarButton.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(TaskbarButton_PointerCaptureLost), true);

                TaskbarButton.Loaded += (s, e) =>
                {
                    TaskbarButton.ApplyTemplate();
                    EnsureCompositionElements();
                };

                ((FrameworkElement)this.Content).ActualThemeChanged += (s, e) =>
                {
                    this.DispatcherQueue.TryEnqueue(UpdateVisualState);
                };

                // embedding is queued right away and again on Loaded, so a cold start never misses it
                void EmbedOnce()
                {
                    if (!_isEmbedded && !_embedGaveUp) EmbedIntoTaskbar();
                }

                ((FrameworkElement)this.Content).Loaded += (s, e) => EmbedOnce();
                this.DispatcherQueue.TryEnqueue(EmbedOnce);

                if (!_isFollower) _host.RaiseStateChanged();

                this.Activate();
            }
            catch (Exception ex)
            {
                ShowErrorMessage(WidgetContent.Name, WidgetContent.GetInitFailedMessage(ex));
            }
        }


        // === embedding ===

        // finds the target taskbar (FindTargetTaskbar), calculates placement, and reparents into it via SetParent
        private void EmbedIntoTaskbar()
        {
            try
            {
                var targetTaskbar = FindTargetTaskbar(WinTaskbarService.Instance.DiscoverNow());
                if (targetTaskbar == null)
                {
                    RetryOrReportFailure("No taskbar found");
                    return;
                }

                _taskbarHwnd = targetTaskbar.Hwnd;

                ApplyEdgeLayout(targetTaskbar);
                var screenRect = CalculateScreenRect(targetTaskbar);

                _currentScreenRect = screenRect;

                if (!WinTaskbarEmbedder.Embed(_hwnd, _taskbarHwnd, screenRect, out int errorCode))
                {
                    _taskbarHwnd = IntPtr.Zero;
                    RetryOrReportFailure($"SetParent failed with Win32 error {errorCode}");
                    return;
                }

                // suppresses focus stealing on click via WM_MOUSEACTIVATE returning MA_NOACTIVATE
                _nonActivatingMonitor = WinNonActivatingWindow.Apply(_hwnd);

                // win32 mouse tracking, so the first hover registers without a prior click:
                // https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-trackmouseevent
                _nonActivatingMonitor.WindowMessageReceived += (s, e) =>
                {
                    // explorer.exe died and took its child with it; our own destroy always sets _isClosed first
                    if (e.Message.MessageId == NativeMethods.WM_NCDESTROY && !_isClosed)
                    {
                        _isOrphaned = true;
                        return;
                    }

                    if (e.Message.MessageId == NativeMethods.WM_SETCURSOR || e.Message.MessageId == NativeMethods.WM_MOUSEMOVE)
                    {
                        if (!_isPointerOver)
                        {
                            _isPointerOver = true;
                            var tme = new NativeMethods.TRACKMOUSEEVENT
                            {
                                cbSize = (uint)Marshal.SizeOf<NativeMethods.TRACKMOUSEEVENT>(),
                                dwFlags = NativeMethods.TME_LEAVE,
                                hwndTrack = _hwnd
                            };
                            NativeMethods.TrackMouseEvent(ref tme);
                            this.DispatcherQueue.TryEnqueue(() =>
                            {
                                TaskbarButton_PointerEntered(TaskbarButton, null);
                            });
                        }
                    }
                    else if (e.Message.MessageId == NativeMethods.WM_MOUSELEAVE)
                    {
                        if (_isPointerOver)
                        {
                            _isPointerOver = false;
                            this.DispatcherQueue.TryEnqueue(() =>
                            {
                                TaskbarButton_PointerExited(TaskbarButton, null);
                            });
                        }
                    }
                };

                _embedAttempt = 0;
                _isEmbedded = true;
                SaveWindowState(wasOpen: true);
                StartTrackingTaskbar();

                // a rebuild skips the startup sequence; (otherwise every rebuild would blank the
                // button for TaskbarStartupDelayMs)
                if (!_isRebuild)
                {
                    // hidden until the delayed startup animation
                    if (TaskbarButton != null)
                    {
                        try
                        {
                            TaskbarButton.ApplyTemplate();
                            var visual = ElementCompositionPreview.GetElementVisual(TaskbarButton);
                            if (visual != null)
                            {
                                visual.Offset = GetStartupSlideOffset(targetTaskbar);
                                visual.Opacity = TaskbarStartupStartOpacity;
                            }
                        }
                        catch
                        {
                            // no visual yet; the button stays visible until the startup animation
                        }
                    }

                    // the startup animation, after TaskbarStartupDelayMs
                    if (TaskbarStartupDelayMs > 0)
                    {
                        var animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(TaskbarStartupDelayMs) };
                        animTimer.Tick += (s, e) =>
                        {
                            animTimer.Stop();
                            PlayStartupAnimation();
                        };
                        animTimer.Start();
                    }
                    else
                    {
                        this.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, PlayStartupAnimation);
                    }
                }

                // the app preloads its flyout; a rebuild that interrupted an open flyout reopens it here instead, once
                // the new widget sits on the taskbar; the lead then brings the followers
                if (_isFollower)
                {
                    return;
                }

                bool restoreFlyout = _restoreFlyoutAfterEmbed;
                _restoreFlyoutAfterEmbed = false;
                WidgetContent.OnLeadEmbedded(this, restoreFlyout);

                SyncFollowers();
            }
            catch (Exception ex)
            {
                RetryOrReportFailure(ex.Message);
            }
        }

        // retries a few times before giving up; a transient failure (start menu open, another app mid-embed, a
        // dormant Widgets host) usually clears a moment later
        private void RetryOrReportFailure(string reason)
        {
            _embedAttempt++;
            if (_embedAttempt < MaxEmbedAttempts)
            {
                // the first failure wakes the dormant Widgets host, so Shell_TrayWnd builds its XAML Island tree
                if (_embedAttempt == 1)
                {
                    _ = Task.Run(async () =>
                    {
                        await WinShellHelper.WakeWidgetsSubsystemAsync();
                    });
                }

                var retryTimer = DispatcherQueue.CreateTimer();
                retryTimer.Interval = EmbedRetryDelay;
                retryTimer.IsRepeating = false;
                retryTimer.Tick += (s, e) => EmbedIntoTaskbar();
                retryTimer.Start();
            }
            else
            {
                _embedGaveUp = true;
                if (_isFollower) return; // the lead and its message stand for the widget

                _host.RaiseStateChanged();
                ShowErrorMessage(WidgetContent.Name, WidgetContent.GetEmbedFailedMessage(MaxEmbedAttempts, reason));
            }
        }

        // an error message box owned by the widget window
        private void ShowErrorMessage(string title, string message)
        {
            MessageBoxW(_hwnd, message, title, MB_ICONERROR);
        }


        // === showing again ===

        // the lead shows again: an exit in progress is kept from finishing, and a window that never embedded or gave
        // up embeds again; configure lets the app bring its content up to date first
        internal void ShowAgain(Action<TaskbarWidgetWindow>? configure)
        {
            CancelAnimatedClose();
            configure?.Invoke(this);
            WidgetContent.OnRenderingActiveChanged(this, true);

            // never embedded or gave up: reset the attempts and embed again
            if (!_isEmbedded || _embedGaveUp)
            {
                _embedAttempt = 0;
                _embedGaveUp = false;
                _appWindow.Show(false);
                EmbedIntoTaskbar();
            }
            else
            {
                Activate();
            }

            _host.RaiseStateChanged();
        }

        // the hidden TaskbarWidgetHost.RetainedLead comes back as the lead (same pattern as the desktop widget of the app)
        internal void ShowRetained(Action<TaskbarWidgetWindow>? configure)
        {
            _embedAttempt = 0;
            _embedGaveUp = false;
            configure?.Invoke(this);
            WidgetContent.OnRenderingActiveChanged(this, true);

            // detached on hide, so this embeds again rather than just showing
            _appWindow.Show(false);
            EmbedIntoTaskbar();
            _host.RaiseStateChanged();
        }


        // === closing ===

        // hides widget and flyout and detaches from the taskbar; (the instance is retained)
        // plays the exit first while the widget is on screen; the followers leave with it
        public void CloseWidget()
        {
            if (_isFollower)
            {
                ParkFollower(this);
                return;
            }

            if (_isClosingAnimated) return;

            if (_isEmbedded && !_isOrphaned && HasLength(_currentScreenRect) && !_isContentFadedOut)
            {
                _isClosingAnimated = true;
                WidgetContent.HideAttached();

                foreach (var follower in _host.Followers)
                {
                    follower.PlayExitAnimation(onCompleted: null);
                }

                PlayExitAnimation(() =>
                {
                    if (!_isClosingAnimated) return;
                    _isClosingAnimated = false;
                    CloseWidgetNow();
                });
                return;
            }

            CloseWidgetNow();
        }

        // a show while the exit plays keeps the widget where it is
        internal void CancelAnimatedClose()
        {
            if (!_isClosingAnimated) return;
            _isClosingAnimated = false;

            ResetContentVisual();
            foreach (var follower in _host.Followers)
            {
                follower.ResetContentVisual();
            }
        }

        // hides the widget without the exit:
        // the lead is kept as TaskbarWidgetHost.RetainedLead, the followers as spares
        private void CloseWidgetNow()
        {
            WidgetContent.HideAttached();

            // hidden while explorer.exe is down: a dead window cannot be hidden or reused, so it is dropped
            if (_isOrphaned)
            {
                _host.DestroyFollowers();
                _host.Lead = null;
                SafeDestroy(releaseContent: true);
                SaveWindowState(wasOpen: false);
                _host.RaiseStateChanged();
                return;
            }

            foreach (var follower in _host.Followers.ToList())
            {
                ParkFollower(follower);
            }

            _host.Lead = null;
            _host.RetainedLead = this;

            WidgetContent.OnRenderingActiveChanged(this, false);
            WidgetContent.OnHidden();
            StopTrackingTaskbar();

            if (_taskbarHwnd != IntPtr.Zero)
            {
                WinTaskbarEmbedder.Detach(_hwnd);
                _taskbarHwnd = IntPtr.Zero;
                _isEmbedded = false;
            }

            SaveWindowState(wasOpen: false);
            _appWindow.Hide();
            ResetContentVisual();
            _host.RaiseStateChanged();
        }

        // the open state and every drag offset go to the app; a follower saves the offsets only
        private void SaveWindowState(bool wasOpen = true)
        {
            WidgetContent.SaveState(_isFollower ? null : wasOpen, _host.OffsetsDip);
        }

        // --- memory leak: TaskbarWidgetWindow never released after close ---
        // problem: WinUI 3 never releases a closed secondary Window (confirmed, still open, even with empty content):
        // https://github.com/microsoft/microsoft-ui-xaml/issues/9063
        // fix: hide instead of closing and keep the instance as TaskbarWidgetHost.RetainedLead
        private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            // SafeDestroy is closing for real; a closed window must not land in TaskbarWidgetHost.RetainedLead
            // for TaskbarWidgetHost.Show to reuse
            if (_isClosed) return;

            args.Cancel = true;
            CloseWidget();
        }

        // destroys the window for real; called from TaskbarWidgetHost.Recreate, and from CloseWidget for an orphaned
        // widget
        //
        // --- memory leak: taskbar widget instance never released after a real close ---
        // problem: WinUI 3 never releases a closed secondary Window (confirmed, still open, even with empty content):
        // https://github.com/microsoft/microsoft-ui-xaml/issues/9063
        // fix: none here; this is the one place that destroys for real, since an OS theme or transparency change only
        // reaches a window built after it (the app rebuilds through TaskbarWidgetHost.Recreate); one leaked CCW per
        // change, knowingly paid
        // releaseContent: no other window takes the content state over (ITaskbarWidgetContent.OnReleased)
        internal void SafeDestroy(bool releaseContent)
        {
            if (_isClosed) return;
            _isClosed = true;

            try
            {
                StopTrackingTaskbar();
            }
            catch
            {
                // a window that is half gone may throw; the teardown goes on
            }

            // detached first, or AppWindow_Closing cancels the Close below and brings this
            // window back as TaskbarWidgetHost.RetainedLead
            try
            {
                _appWindow.Closing -= AppWindow_Closing;
            }
            catch
            {
                // a window that is half gone may throw; the teardown goes on
            }

            // --- workaround: Window.Close on a window whose HWND is already gone ---
            // problem: the embedded widget is a child of Shell_TrayWnd, so an explorer.exe restart destroys it from the
            // other process; Window.Close() on it is then an access violation in coreclr that no catch can stop
            // (confirmed: WM_NCDESTROY at the kill, IsWindow false at the next poll, crash on every restart)
            // fix: skip Detach and Close and park the instance for good; never finalized either, since a finalizer
            // releasing WinUI objects off the UI thread is a fail-fast; one dead instance per explorer restart
            if (_isOrphaned || !NativeMethods.IsWindow(_hwnd))
            {
                _taskbarHwnd = IntPtr.Zero;
                _isEmbedded = false;

                if (releaseContent)
                {
                    _host.Release();
                }

                _host.Orphaned.Add(this);
                return;
            }

            try
            {
                if (_taskbarHwnd != IntPtr.Zero)
                {
                    WinTaskbarEmbedder.Detach(_hwnd);
                    _taskbarHwnd = IntPtr.Zero;
                    _isEmbedded = false;
                }
            }
            catch
            {
                // a window that is half gone may throw; the teardown goes on
            }

            try
            {
                // only an instance nobody takes the content state from releases it; (the live one
                // hands it to its replacement)
                if (releaseContent)
                {
                    _host.Release();
                }

                _nonActivatingMonitor?.Dispose();
                _nonActivatingMonitor = null;
                this.Close();
            }
            catch
            {
                // a window that is half gone may throw; the teardown goes on
            }
        }


        // === theme ===

        // sits inside the Windows taskbar, so it follows the Windows theme and ignores the app theme setting (every
        // other window follows the setting)
        // ElementTheme.Default inherits the app level theme, which is the Windows one, and keeps
        // tracking it, so this is set once
        private void ApplyWindowsTheme()
        {
            if (this.Content is FrameworkElement rootElement)
            {
                rootElement.RequestedTheme = ElementTheme.Default;
            }

            UpdateVisualState();
        }
    }
}
