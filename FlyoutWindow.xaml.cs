using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using WinUIEx.Messaging;
using VirtualKey = Windows.System.VirtualKey;


namespace FluentTaskbarKit
{
    // a flyout at the taskbar:
    // a card with a body and an optional footer, lined up with an anchor on the taskbar (by default the notification
    // area end of the primary taskbar); the construction is the taskbar flyout of FluentSensors:
    // 1. no titlebar stripe, WM_NCCALCSIZE returning 0
    // 2. a height that follows the body (or the height the app asks for), capped against the work area, the body
    //    scrolls past it
    // 3. z-order directly beneath Shell_TrayWnd, so it slides out from under the taskbar
    // 4. a composition slide of the card inside the still window plus an opacity fade of the content
    // 5. a transparent window around the card: the acrylic rides a backdrop link clipped to the card, the shadow
    //    is a computed bitmap in the margin; DWM corners and shadow only when the link is unavailable
    // 6. a window as tall as the tallest card, so the card changes its height inside the still window; the window
    //    region lets clicks past the card through
    //
    // the body drills into pages like the Windows quick settings (Navigate, GoBack); every flyout of the app hides
    // once the focus settles on something that is not one of them
    //
    // references:
    // https://learn.microsoft.com/en-us/windows/win32/winmsg/wm-nccalcsize
    // https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/ne-dwmapi-dwmwindowattribute
    // https://learn.microsoft.com/en-us/windows/apps/develop/ui/system-backdrops
    public sealed partial class FlyoutWindow : Window
    {
        // === constants ===

        // --- animation ---
        // the card slides inside the still window as a composition translation, like the native flyouts, and the
        // window edge on the taskbar side clips it

        // open: ease-out cubic
        public const int SlideDistanceDip = 300;
        public const int EnterAnimationDurationMs = 240;

        // close: the Windows Quick Settings curve, measured; accelerating over 515 dip in 167 ms, hidden at its end
        public const int ExitAnimationDurationMs = 167;
        public const int ExitSlideDistanceDip = 515;
        private static readonly Vector2 ExitEasingControlPoint1 = new(0.751f, 0f);
        private static readonly Vector2 ExitEasingControlPoint2 = new(0.950f, 0.612f);

        // fade opacity; the content only, material, stroke and shadow do not fade
        public const float EnterFadeStartOpacity = 0.0f;
        public const float EnterFadeEndOpacity = 1.0f;
        public const float ExitFadeEndOpacity = 0.9f;

        // page change: the card height and the two pages together, ease-out cubic like the drawer of FluentSensors;
        // the new page slides in by the offset (from the right going in, from the left going back), the page that
        // leaves fades
        // (first cut)
        public const int PageTransitionMs = 250;
        public const int PageFadeOutMs = 100;
        public const float PageSlideOffsetDip = 40;

        // --- placement ---
        // in dip
        public const int FlyoutMarginDip = 12; // to the taskbar and to the screen edges
        public const int BesideGapDip = 12; // between a flyout opened beside another one and that one (first cut)

        // the window is the card plus a transparent margin the shadow falls into, on every side; larger below the
        // card when no taskbar is there to cut the shadow, so it fades out in full
        public const int FlyoutShadowMarginDip = 12;
        public const int FlyoutShadowFalloffMarginDip = 32;

        // a deactivation hides the flyouts once the focus has settled this long on something else
        private const int DismissSettleMs = 80;


        // === fields ===

        // the window, its handle, its win32 message hook, and the Windows settings read for the transparency state
        private readonly AppWindow _appWindow;
        private readonly IntPtr _hwnd;
        private readonly WindowMessageMonitor _messageMonitor;
        private UISettings? _uiSettings;

        private readonly double _widthDip; // the card width
        private readonly UIElement? _rootFooter; // the footer of the root page, see ShowFooter
        private ElementTheme _theme = ElementTheme.Default; // see Theme

        // the content builds on the first activation only, so the first open measures it off screen first
        private bool _isContentLoaded;
        private bool _isOpenPending;

        private bool _isPlaced; // set once ApplyPlacement has placed the window
        private bool _isHiding; // true while the card slides out

        // the placement the window was sized for, the card height inside it and the window margins around the card,
        // in px; (the margins bound the window region)
        private Placement _placement;
        private int _cardHeightPx;
        private int _cardShadowTopPx;
        private int _cardShadowBottomPx;

        // the card height change in flight, in px; one step per rendered frame
        private int _heightFromPx;
        private int _heightToPx;
        private bool _isHeightAnimating;
        private readonly Stopwatch _heightClock = new();

        // the step of a height change the app drives (see AnimateHeight); null while the card interpolates on its own
        private Action<double>? _heightFrame;

        // slide toward the taskbar edge, a unit vector in screen axes; set per placement
        private Vector3 _slideDirection = new(0, 1, 0);

        // the close in flight; its batch completes after the animations and hides the window, a newer slide replaces
        // it and its completion is ignored
        private CompositionScopedBatch? _exitBatch;
        private bool _isSlideTurningAround; // an open during the close: the card starts where it is

        // every flyout of the app, for the shared dismiss; (flyouts are never closed, see AppWindow_Closing)
        private static readonly List<FlyoutWindow> _flyouts = new();
        private static DispatcherQueueTimer? _dismissTimer;

        // system backdrop; one of the two at a time, both null while Windows transparency is off or on Solid
        private DesktopAcrylicController? _acrylicController;
        private MicaController? _micaController;
        private SystemBackdropConfiguration? _configurationSource;

        // the material and the tint values, see Material
        private FlyoutMaterial _material = FlyoutMaterial.SystemAcrylic;
        private Windows.UI.Color _tintColor = Windows.UI.Color.FromArgb(255, 0x19, 0x19, 0x19);
        private float _tintOpacity = 0.4f;
        private float _luminosityOpacity = 0.2f;

        // the backdrop link the card material rides on, one per window (the flyouts are never closed); closing it off
        // the UI thread kills the process, so a retired one is closed here and parked in _retiredBackdropLinks, out
        // of reach of the finalizer
        private WinBackdropLink? _backdropLink;
        private static readonly List<WinBackdropLink> _retiredBackdropLinks = new();

        // card corner radius and stroke in dip; (CornerRadius and BorderThickness of FlyoutRootBorder)
        private const float CardCornerRadiusDip = 8f;
        private const float CardBorderDip = 1f;

        // edge treatment of the link material and of the placement visual (its rounded clip)
        private const CompositionBorderMode BackdropLinkBorderMode = CompositionBorderMode.Hard;
        private const CompositionBorderMode BackdropPlacementBorderMode = CompositionBorderMode.Soft;

        // the construction the current geometry was placed for, see UsesCardWindow
        private bool _isCardWindow;

        // the window on screen, in px; set by MoveWindow
        private RectInt32 _windowRect;
        private bool _hasWindowRect;


        // === public api ===

        // visible and not on its way out
        public bool IsOpen => _appWindow.IsVisible && !_isHiding;

        // raised on the ui thread when the flyout opens and once it has hidden
        public event Action<bool>? OpenChanged;

        // raised once the flyout is placed, before the card slides in
        public event Action? Opening;

        // raised when the close starts, before the card slides out
        public event Action? Closing;

        // raised once a placement is computed, before the card takes its height in it; MaxCardHeightPx and Scale
        // hold the new values
        public event Action? PlacementChanged;

        // what the flyout opens at; null, or a null result, opens it at the notification area end of the primary
        // taskbar
        public Func<FlyoutAnchor?>? AnchorProvider { get; set; }

        // where the card lines up with the anchor target along the taskbar
        public FlyoutAlignment Alignment { get; set; } = FlyoutAlignment.Right;

        // the whole card height in px at the given scale, instead of the measured body and footer; the root page
        // then fills the card body and does not scroll (for a body whose rows stretch and that scrolls itself)
        public Func<double, int>? CardHeightRequest
        {
            get => _cardHeightRequest;
            set
            {
                _cardHeightRequest = value;
                ApplyRootFill(_layers[0]);
            }
        }
        private Func<double, int>? _cardHeightRequest;

        // the shortest and the tallest card in px at the given scale the request asks for until the next placement
        // (a drawer closed and open); beside a vertical taskbar the shortest card is the one lined up with the anchor,
        // and the card leaves room for the tallest on the side it grows to; null takes the height cap for both
        public Func<double, (int Shortest, int Tallest)>? CardHeightRange { get; set; }

        // the floor of the height cap on a tiny work area, in dip
        public double MinCardHeightDip { get; set; } = 120;

        // the open slide distance relative to SlideDistanceDip
        public double SlideDistanceScale { get; set; } = 1.0;

        // asked when the window loses the focus; true keeps the flyout open (a click on what toggles it, which closes
        // it itself)
        public Func<bool>? KeepOpenOnDeactivation { get; set; }

        // the flyout this one opens beside instead of at the taskbar: left of its card with the bottom edges in line, or
        // right of it where the left has no room, and out from under it; it shows without taking the focus, so the
        // other one stays the active flyout until this one is clicked
        public FlyoutWindow? Beside { get; set; }

        private bool _isPreloading; // shown off screen by Preload until the content has loaded

        // a section on the body over the footer that stays put while the pages slide and the card changes height, as
        // the footer does, on every page (a status row); it brings its own line, if it wants one
        public UIElement? Shelf
        {
            get => ShelfPresenter.Content as UIElement;
            set
            {
                ShelfPresenter.Content = value;
                ShelfPresenter.Visibility = value != null ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        // the card on screen in px, of the last placement
        public RectInt32 CardScreenRect => new(
            _windowRect.X + _shadowCardRectPx.X, _windowRect.Y + _shadowCardRectPx.Y,
            _shadowCardRectPx.Width, _shadowCardRectPx.Height);

        // whether the flyout applies a Windows transparency change itself; an app that rebuilds its windows on it
        // turns this off and calls RefreshBackdrop
        public bool FollowsTransparency { get; set; } = true;

        // the height cap of the card in px and the scale, of the last placement
        public int MaxCardHeightPx => _placement.MaxCardHeight;
        public double Scale => _placement.Scale;

        // the material behind the card; the tint values color Custom Acrylic and Solid
        public FlyoutMaterial Material
        {
            get => _material;
            set
            {
                if (_material == value) return;
                _material = value;
                SetBackdrop();
            }
        }

        public Windows.UI.Color TintColor
        {
            get => _tintColor;
            set
            {
                _tintColor = value;
                RefreshMaterial();
            }
        }

        public float TintOpacity
        {
            get => _tintOpacity;
            set
            {
                _tintOpacity = value;
                UpdateAcrylicProperties();
            }
        }

        public float LuminosityOpacity
        {
            get => _luminosityOpacity;
            set
            {
                _luminosityOpacity = value;
                UpdateAcrylicProperties();
            }
        }

        // when the last flyout hid because the focus went elsewhere; a tray click right after it is the click that
        // took the focus, and must not open the flyout again
        public static long LastDismissedTicks { get; private set; }

        // the name and tooltip of the back button in a page header; set before the first page shows
        public static string BackButtonName { get; set; } = "Back";

        // the window icon, for the rare place Windows still shows one of a tool window
        public static string IconPath { get; set; } = Path.Combine(AppContext.BaseDirectory, "Assets", "Icon", "Icon.ico");

        // the app theme; Default follows Windows
        public ElementTheme Theme
        {
            get => _theme;
            set
            {
                if (_theme == value) return;
                _theme = value;
                ApplyTheme();
            }
        }


        // === constructor ===

        public FlyoutWindow(string title, double widthDip, UIElement body, UIElement? footer = null)
        {
            this.InitializeComponent();
            Title = title;

            _widthDip = widthDip;

            var root = CreateLayer(null, body);
            _layers.Add(root);
            PageHost.Children.Add(root.Root);
            PageHost.SizeChanged += PageHost_SizeChanged;

            _rootFooter = footer;
            ShowFooter(footer, animate: false);

            _appWindow = this.AppWindow;
            _appWindow.IsShownInSwitchers = false;
            _appWindow.SetIcon(IconPath);
            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

            // frameless presenter, no caption buttons
            var presenter = OverlappedPresenter.Create();
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = false; // sits behind the taskbar
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsResizable = false; // the height follows the body
            _appWindow.SetPresenter(presenter);

            // popup tool window without frame or caption
            int style = GetWindowLong(_hwnd, GWL_STYLE);
            SetWindowLong(_hwnd, GWL_STYLE, (style | WS_POPUP) & ~WS_THICKFRAME & ~WS_CAPTION);

            int exStyle = GetWindowLong(_hwnd, GWL_EXSTYLE);
            SetWindowLong(_hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW);

            // strip CS_DROPSHADOW class style
            try
            {
                IntPtr classStyle = GetClassLongPtr(_hwnd, GCL_STYLE);
                long newClassStyle = classStyle.ToInt64() & ~CS_DROPSHADOW;
                SetClassLongPtr(_hwnd, GCL_STYLE, new IntPtr(newClassStyle));
            }
            catch { }

            // the frame is calculated again with the new styles
            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

            // win32 hooks; WM_NCCALCSIZE drops the 8px titlebar stripe, WM_SYSCOMMAND blocks moving
            _messageMonitor = new WindowMessageMonitor(_hwnd);
            _messageMonitor.WindowMessageReceived += OnWindowMessageReceived;

            // before the first backdrop, which picks the construction from it
            EnsureBackdropLink();

            // shadow policy follows the Windows transparency setting
            InitializeShadowPolicy();

            SetBackdrop();
            ApplyTheme();

            // the theme the content shows changed (Windows switched it while the app follows): material and surfaces
            // are painted again
            ((FrameworkElement)this.Content).ActualThemeChanged += (s, e) =>
            {
                this.DispatcherQueue.TryEnqueue(() =>
                {
                    SetConfigurationSourceTheme();
                    UpdateAcrylicProperties();
                    UpdateSolidBackground();
                });
            };

            // the card slide animates the translation of the window content on its composition visual
            ElementCompositionPreview.SetIsTranslationEnabled(FlyoutWindowRoot, true);

            // escape closes every flyout, as it closes a native one; not the one a control used, such as an open
            // combo box closing its dropdown
            FlyoutWindowRoot.KeyDown += FlyoutWindowRoot_KeyDown;

            RootGrid.Loaded += RootGrid_Loaded;
            FlyoutRootBorder.SizeChanged += FlyoutRootBorder_SizeChanged;
            _appWindow.Closing += AppWindow_Closing;
            this.Activated += Window_Activated;

            _flyouts.Add(this);
        }


        // === open and hide ===

        // loads the content off screen and hides again, so the first open slides in at once instead of waiting for
        // the content to be built and measured
        public void Preload()
        {
            if (_isContentLoaded || IsOpen || _isOpenPending || _isPreloading) return;

            _isPreloading = true;
            _appWindow.MoveAndResize(new RectInt32(-32000, -32000, 400, 400));
            _appWindow.Show(false);
        }

        // opens the flyout at its anchor; the first open waits off screen until the content is measured
        public void ShowFlyout()
        {
            if (IsOpen) return;

            if (!_isContentLoaded && CardHeightRequest == null)
            {
                // off screen until RootGrid_Loaded can measure the body; a card of the requested height opens at once
                _isOpenPending = true;
                _appWindow.MoveAndResize(new RectInt32(-32000, -32000, 400, 400));
                if (Beside != null)
                {
                    _appWindow.Show(false);
                    return;
                }

                _appWindow.Show();
                Activate();
                return;
            }

            OpenAtAnchor();
        }

        // closes the flyout: the card slides out, then the window hides and the root page shows again
        public void HideFlyout()
        {
            if (_isHiding || !_appWindow.IsVisible) return;
            _isHiding = true;
            Closing?.Invoke();

            // the focus goes back to the flyout this one opened beside, so that one still closes on a click elsewhere
            if (Beside is { IsOpen: true } other && GetForegroundWindow() == _hwnd) other.Activate();

            SlideOut(() =>
            {
                _isHiding = false;
                _appWindow.Hide();
                ReturnToRoot();
                OpenChanged?.Invoke(false);
            });
        }

        // hides at once, without the slide (a Windows theme or transparency change the app rebuilds its windows on)
        public void HideImmediately()
        {
            if (!_appWindow.IsVisible) return;

            CancelSlideOut();
            _appWindow.Hide();
            ReturnToRoot();
            OpenChanged?.Invoke(false);
        }

        // places the window anew for a changed anchor, alignment or card height range; an open card stays where it
        // is on screen as long as its strip does not move
        public void UpdatePlacement()
        {
            if (!_isPlaced && !_isContentLoaded && CardHeightRequest == null) return;

            var placement = ComputePlacement();
            _slideDirection = SlideDirectionOf(placement.Edge);
            ApplyPlacement(placement);
        }

        // the card at the height the app asks for now, see CardHeightRequest
        public void UpdateHeight() => UpdateCardHeight(animate: false);

        // the card from its height now to the one CardHeightRequest asks for on every frame, ease-out cubic over
        // PageTransitionMs; step gets the eased progress of each frame before the card takes its height, the last
        // one 1 (a drawer the app opens in step with the card); a second call turns around from where the card is;
        // the window level construction jumps, one step at 1
        public void AnimateHeight(Action<double> step)
        {
            if (!_isPlaced || !_isCardWindow || !_appWindow.IsVisible)
            {
                StopCardHeightAnimation();
                step(1.0);
                UpdateCardHeight(animate: false);
                return;
            }

            _heightFrame = step;
            _heightClock.Restart();
            if (_isHeightAnimating) return;

            _isHeightAnimating = true;
            SetCardWindowRegion(null);
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnCardHeightFrame;
        }

        // applies the Windows transparency state again, see FollowsTransparency
        public void RefreshBackdrop() => SetBackdrop();

        // paints the tint again for a changed accent color
        public void RefreshMaterial()
        {
            UpdateAcrylicProperties();
            UpdateSolidBackground();
        }

        // closes an open flyout, opens a closed one
        public void Toggle()
        {
            if (IsOpen) HideFlyout();
            else ShowFlyout();
        }

        // closes every flyout of the app
        public static void HideAll()
        {
            foreach (var flyout in _flyouts) flyout.HideFlyout();
        }

        // placed while still hidden, then the card at its start before the window shows, so the first frame never
        // shows it at the final place; a reopen during the close turns around where the card is instead
        private void OpenAtAnchor()
        {
            var placement = ComputePlacement();
            _slideDirection = SlideDirectionOf(placement.Edge);
            ApplyPlacement(placement);

            Opening?.Invoke();
            PrepareSlideIn();

            if (Beside != null)
            {
                // under the other flyout, which keeps the focus
                _appWindow.Show(false);
                SetWindowPos(_hwnd, Beside._hwnd, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                SlideIn();
                OpenChanged?.Invoke(true);
                return;
            }

            _appWindow.Show();
            EnsureBehindTaskbarZOrder();
            Activate();
            BringToForeground();
            SlideIn();

            OpenChanged?.Invoke(true);
        }

        // the content is built and measured:
        // an open that waited for it runs now, a preload hides the window again
        private void RootGrid_Loaded(object sender, RoutedEventArgs e)
        {
            _isContentLoaded = true;

            if (_isOpenPending)
            {
                _isPreloading = false;
                _isOpenPending = false;
                OpenAtAnchor();
            }
            else if (_isPreloading)
            {
                _isPreloading = false;
                _appWindow.Hide();
            }
        }

        // --- workaround: foreground lock ---
        // problem: after a tray click the foreground stays with the taskbar, Windows refuses SetForegroundWindow to a
        // process that did not take the last input; the flyout shows without focus, never deactivates and stays open
        // on a click elsewhere (confirmed here: GetForegroundWindow still Shell_TrayWnd after the click)
        // fix: an empty mouse input first makes this process the one with the last input, as PowerToys does
        // (https://github.com/microsoft/PowerToys/issues/4270)
        private void BringToForeground()
        {
            if (GetForegroundWindow() == _hwnd) return;

            SendInput(1, [new INPUT { type = INPUT_MOUSE }], Marshal.SizeOf<INPUT>());
            SetForegroundWindow(_hwnd);
        }

        // behind the taskbar of the anchor, which may be a secondary one
        private void EnsureBehindTaskbarZOrder()
        {
            var taskbarHwnd = _placement.TaskbarHwnd;
            if (taskbarHwnd == IntPtr.Zero) taskbarHwnd = FindWindow("Shell_TrayWnd", null);
            if (taskbarHwnd != IntPtr.Zero)
            {
                SetWindowPos(_hwnd, taskbarHwnd, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            }
        }


        // === win32 message handling ===

        // WM_NCCALCSIZE: the client area takes the whole window, so no titlebar stripe is left
        // WM_SYSCOMMAND with SC_MOVE: swallowed, so the window cannot be moved
        private void OnWindowMessageReceived(object? sender, WindowMessageEventArgs e)
        {
            if (e.Message.MessageId == 0x0083) // WM_NCCALCSIZE
            {
                if (e.Message.WParam != 0)
                {
                    // client area covers the whole window rect
                    e.Result = IntPtr.Zero;
                    e.Handled = true;
                }
            }
            else if (e.Message.MessageId == 0x0112) // WM_SYSCOMMAND
            {
                if ((e.Message.WParam.ToUInt32() & 0xFFF0) == 0xF010) // SC_MOVE
                {
                    e.Result = IntPtr.Zero;
                    e.Handled = true;
                }
            }
        }


        // === user interaction & dismiss ===

        // the window lost the focus:
        // a flyout of its own closes at once, one of a group once the focus has settled outside the group
        //
        // the window got the focus:
        // it goes behind its taskbar again
        private void Window_Activated(object sender, WindowActivatedEventArgs args)
        {
            // always input active; a light-dismiss flyout is deactivated the moment focus leaves it, which would drop
            // the blur while it is still on screen
            if (_configurationSource != null)
            {
                _configurationSource.IsInputActive = true;
            }

            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                if (KeepOpenOnDeactivation?.Invoke() == true) return;

                // a flyout of its own hides at once; a group waits for the focus to settle
                if (_flyouts.Count == 1)
                {
                    if (!IsOpen) return;
                    LastDismissedTicks = Environment.TickCount64;
                    HideFlyout();
                    return;
                }

                ScheduleDismissCheck(DispatcherQueue);
            }
            else
            {
                EnsureBehindTaskbarZOrder();
            }
        }

        // light dismiss for the whole group: checked once the focus has settled, since a click from one flyout into
        // the other deactivates the first before the second is active
        private static void ScheduleDismissCheck(DispatcherQueue queue)
        {
            if (_dismissTimer == null)
            {
                _dismissTimer = queue.CreateTimer();
                _dismissTimer.Interval = TimeSpan.FromMilliseconds(DismissSettleMs);
                _dismissTimer.IsRepeating = false;
                _dismissTimer.Tick += (s, e) => DismissUnlessFocused();
            }

            _dismissTimer.Stop();
            _dismissTimer.Start();
        }

        // closes every flyout, unless an open one has the focus
        private static void DismissUnlessFocused()
        {
            IntPtr foreground = GetForegroundWindow();
            bool anyOpen = false;

            foreach (var flyout in _flyouts)
            {
                if (!flyout.IsOpen) continue;
                if (flyout._hwnd == foreground) return;
                anyOpen = true;
            }

            if (!anyOpen) return;

            LastDismissedTicks = Environment.TickCount64;
            HideAll();
        }

        // Escape:
        // closes every flyout
        private void FlyoutWindowRoot_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Escape) return;

            e.Handled = true;
            HideAll();
        }

        // --- memory leak: FlyoutWindow never released after close ---
        // problem: WinUI 3 never releases a closed secondary Window (confirmed, still open, even with empty content):
        // https://github.com/microsoft/microsoft-ui-xaml/issues/9063
        // fix: hide instead of closing; the app keeps every flyout for its whole life
        private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            args.Cancel = true;
            HideFlyout();
        }
    }
}
