using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using WinRT;
using WinUIEx;
using WinUIEx.Messaging;
using VirtualKey = Windows.System.VirtualKey;


namespace FluentFlyout
{
    // a flyout at the tray:
    // a card with a body and an optional footer, at the notification area end of the primary taskbar; the
    // construction is the taskbar flyout of FluentSensors:
    // 1. no titlebar stripe, WM_NCCALCSIZE returning 0
    // 2. a height that follows the body, capped against the work area, the body scrolls past it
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
        // === win32 api imports ===

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
        private static extern IntPtr GetClassLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
        private static extern IntPtr SetClassLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRectRgn(int x1, int y1, int x2, int y2);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        // the union holds its largest member only, MOUSEINPUT, which keeps the size SendInput checks (40 bytes on x64)
        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public MOUSEINPUT mi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        private const uint INPUT_MOUSE = 0;

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS
        {
            public int cxLeftWidth;
            public int cxRightWidth;
            public int cyTopHeight;
            public int cyBottomHeight;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS pMarInset);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, uint dwAttribute, ref int pvAttribute, uint cbAttribute);

        private const int GCL_STYLE = -26;
        private const int CS_DROPSHADOW = 0x00020000;
        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_POPUP = unchecked((int)0x80000000);
        private const int WS_THICKFRAME = 0x00040000;
        private const int WS_CAPTION = 0x00C00000;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const uint SWP_NOOWNERZORDER = 0x0200;

        private const uint DWMWA_NCRENDERING_POLICY = 2;
        private const uint DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const uint DWMWA_BORDER_COLOR = 34;
        private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
        private const int DWMNCRP_DISABLED = 1; // no shadow
        private const int DWMWCP_DONOTROUND = 1;
        private const int DWMWCP_ROUND = 2; // 8 px

        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int MDT_EFFECTIVE_DPI = 0;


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
        // the new page slides in by the offset (from the right going in, from the left going back), the old one fades
        // (first cut)
        public const int PageTransitionMs = 250;
        public const int PageFadeOutMs = 100;
        public const float PageSlideOffsetDip = 40;

        // --- placement ---
        // in dip
        public const int FlyoutMarginDip = 12; // to the taskbar and to the screen edges
        private const int MinCardHeightDip = 120; // the floor of the height cap on a tiny work area

        // the window is the card plus a transparent margin the shadow falls into, on every side; larger below the
        // card when no taskbar is there to cut the shadow, so it fades out in full
        public const int FlyoutShadowMarginDip = 12;
        public const int FlyoutShadowFalloffMarginDip = 32;

        // a deactivation hides the flyouts once the focus has settled this long on something else
        private const int DismissSettleMs = 80;


        // === fields ===

        private readonly AppWindow _appWindow;
        private readonly IntPtr _hwnd;
        private readonly WindowMessageMonitor _messageMonitor;
        private UISettings? _uiSettings;

        private readonly double _widthDip;
        private ElementTheme _theme = ElementTheme.Default;

        // the content builds on the first activation only, so the first open measures it off screen first
        private bool _isContentLoaded;
        private bool _isOpenPending;

        private bool _isPlaced; // set once ApplyPlacement has placed the window
        private bool _isHiding;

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

        // slide toward the taskbar edge, a unit vector in screen axes; set per placement
        private Vector3 _slideDirection = new(0, 1, 0);

        // the close in flight; its batch completes after the animations and hides the window, a newer slide replaces
        // it and its completion is ignored
        private CompositionScopedBatch? _exitBatch;
        private bool _isSlideTurningAround;

        // every flyout of the app, for the shared dismiss; (flyouts are never closed, see AppWindow_Closing)
        private static readonly List<FlyoutWindow> _flyouts = new();
        private static DispatcherQueueTimer? _dismissTimer;

        // system backdrop; null while Windows transparency is off
        private DesktopAcrylicController? _acrylicController;
        private SystemBackdropConfiguration? _configurationSource;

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

            if (footer != null)
            {
                FooterPresenter.Content = footer;
                FooterBorder.Visibility = Visibility.Visible;
            }
            else
            {
                BodySurface.CornerRadius = new CornerRadius(7);
            }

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

            // escape closes every flyout, as it closes a native one
            FlyoutWindowRoot.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(FlyoutWindowRoot_KeyDown), true);

            RootGrid.Loaded += RootGrid_Loaded;
            FlyoutRootBorder.SizeChanged += FlyoutRootBorder_SizeChanged;
            _appWindow.Closing += AppWindow_Closing;
            this.Activated += Window_Activated;

            _flyouts.Add(this);
        }


        // === open and hide ===

        public void ShowFlyout()
        {
            if (IsOpen) return;

            if (!_isContentLoaded)
            {
                // off screen until RootGrid_Loaded can measure the body
                _isOpenPending = true;
                _appWindow.MoveAndResize(new RectInt32(-32000, -32000, 400, 400));
                _appWindow.Show();
                Activate();
                return;
            }

            OpenAtAnchor();
        }

        public void HideFlyout()
        {
            if (_isHiding || !_appWindow.IsVisible) return;
            _isHiding = true;

            SlideOut(() =>
            {
                _isHiding = false;
                _appWindow.Hide();
                ReturnToRoot();
                OpenChanged?.Invoke(false);
            });
        }

        public void Toggle()
        {
            if (IsOpen) HideFlyout();
            else ShowFlyout();
        }

        public static void HideAll()
        {
            foreach (var flyout in _flyouts) flyout.HideFlyout();
        }

        // the card at its start before the window moves into place, so no frame shows it at its end; a reopen
        // during the close turns around where the card is instead
        private void OpenAtAnchor()
        {
            var placement = ComputePlacement();
            _slideDirection = SlideDirectionOf(placement.Edge);

            PrepareSlideIn();
            ApplyPlacement(placement);

            _appWindow.Show();
            EnsureBehindTaskbarZOrder();
            Activate();
            BringToForeground();
            SlideIn();

            OpenChanged?.Invoke(true);
        }

        private void RootGrid_Loaded(object sender, RoutedEventArgs e)
        {
            _isContentLoaded = true;

            if (_isOpenPending)
            {
                _isOpenPending = false;
                OpenAtAnchor();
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

        private void EnsureBehindTaskbarZOrder()
        {
            var taskbarHwnd = FindWindow("Shell_TrayWnd", null);
            if (taskbarHwnd != IntPtr.Zero)
            {
                SetWindowPos(_hwnd, taskbarHwnd, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            }
        }


        // === pages ===

        // one page in the body: its header (none on the root) and its content top aligned in a scroll viewer of its
        // own
        private sealed class PageLayer
        {
            public required FlyoutPage? Page { get; init; }
            public required Grid Root { get; init; }
            public required ContentPresenter Presenter { get; init; }
            public FlyoutPageHeader? Header { get; init; }

            // what had the focus when the next page opened over this one, focused again on the way back
            public UIElement? ReturnFocus { get; set; }
        }

        // the root page first, the shown page last
        private readonly List<PageLayer> _layers = new();

        // the page change in flight: the page leaving, taken out of the body when it was popped; its batch completes
        // after the fade, a newer change replaces it and its completion is ignored
        private PageLayer? _leavingLayer;
        private bool _isLeavingRemoved;
        private CompositionScopedBatch? _pageBatch;

        // the shown page; null on the root
        public FlyoutPage? CurrentPage => _layers[^1].Page;

        // drills into a page over the shown one
        public void Navigate(FlyoutPage page)
        {
            CompletePageChange();

            var from = _layers[^1];
            from.ReturnFocus = Content.XamlRoot != null ? FocusManager.GetFocusedElement(Content.XamlRoot) as UIElement : null;

            var to = CreateLayer(page, page.Content);
            _layers.Add(to);
            PageHost.Children.Add(to.Root);

            from.Page?.RaiseShownChanged(false);
            page.RaiseShownChanged(true);
            ChangePage(from, to, forward: true);

            // the focus moves into the page, as on a page of the Windows quick settings
            DispatcherQueue.TryEnqueue(() => to.Header?.FocusBackButton());
        }

        // back to the page below the shown one
        public void GoBack()
        {
            if (_layers.Count < 2) return;

            CompletePageChange();

            var from = _layers[^1];
            _layers.RemoveAt(_layers.Count - 1);
            var to = _layers[^1];

            from.Page?.RaiseShownChanged(false);
            to.Page?.RaiseShownChanged(true);
            ChangePage(from, to, forward: false);

            var focus = to.ReturnFocus;
            to.ReturnFocus = null;
            if (focus != null) DispatcherQueue.TryEnqueue(() => focus.Focus(FocusState.Programmatic));
        }

        private PageLayer CreateLayer(FlyoutPage? page, UIElement content)
        {
            var presenter = new ContentPresenter { Content = content, VerticalAlignment = VerticalAlignment.Top };
            var scroller = new ScrollViewer
            {
                Content = presenter,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                ZoomMode = ZoomMode.Disabled
            };

            // held at the body height of its card by UpdateCardHeight, top aligned while the card moves to it
            var root = new Grid { VerticalAlignment = VerticalAlignment.Top };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(scroller, 1);
            root.Children.Add(scroller);

            // after the scroll viewer, so the line under the header lies over the content
            FlyoutPageHeader? header = null;
            if (page != null)
            {
                header = new FlyoutPageHeader(page.Title);
                header.BackRequested += GoBack;
                root.Children.Add(header);
            }

            // the page slides and fades on its own visual
            ElementCompositionPreview.SetIsTranslationEnabled(root, true);

            var layer = new PageLayer { Page = page, Root = root, Presenter = presenter, Header = header };

            // the content grew or shrank while shown (a section showed up, a label took a second line); the card
            // follows
            presenter.SizeChanged += (s, e) =>
            {
                if (layer != _layers[^1] || !IsOpen || !_isPlaced || e.PreviousSize.Height == e.NewSize.Height) return;
                UpdateCardHeight(animate: _isHeightAnimating);
            };

            return layer;
        }

        // the new page slides in and the old one fades, while the card moves to the height of the new one; without a
        // shown card, or on the window level construction, the change is immediate
        private void ChangePage(PageLayer from, PageLayer to, bool forward)
        {
            bool removeFrom = !forward;
            to.Root.Visibility = Visibility.Visible;
            to.Root.IsHitTestVisible = true;

            if (!IsOpen || !_isPlaced || !_isCardWindow)
            {
                LeaveLayer(from, removeFrom);
                if (_isPlaced) UpdateCardHeight(animate: false);
                return;
            }

            from.Root.IsHitTestVisible = false;
            _leavingLayer = from;
            _isLeavingRemoved = removeFrom;

            var compositor = ElementCompositionPreview.GetElementVisual(PageHost).Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(1f / 3f, 1f), new Vector2(2f / 3f, 1f));
            float direction = forward ? 1f : -1f;

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _pageBatch = batch;

            PlayPageAnimation(from, null, 0f, null, new Vector3(-direction * PageSlideOffsetDip, 0, 0), PageFadeOutMs, compositor, easing);
            PlayPageAnimation(to, 0f, 1f, new Vector3(direction * PageSlideOffsetDip, 0, 0), Vector3.Zero, PageTransitionMs, compositor, easing);

            batch.End();
            batch.Completed += (s, e) => DispatcherQueue.TryEnqueue(() =>
            {
                if (_pageBatch != batch) return;
                CompletePageChange();
            });

            UpdateCardHeight(animate: true);
        }

        // opacity over the given time, the slide over the whole page change; from null starts at the current value
        private static void PlayPageAnimation(
            PageLayer layer, float? fromOpacity, float toOpacity, Vector3? fromOffset, Vector3 toOffset, int fadeMs,
            Compositor compositor, CompositionEasingFunction easing)
        {
            var visual = ElementCompositionPreview.GetElementVisual(layer.Root);

            var fade = compositor.CreateScalarKeyFrameAnimation();
            if (fromOpacity is float opacity) fade.InsertKeyFrame(0f, opacity);
            else fade.InsertExpressionKeyFrame(0f, "this.StartingValue");
            fade.InsertKeyFrame(1f, toOpacity, easing);
            fade.Duration = TimeSpan.FromMilliseconds(fadeMs);
            visual.StartAnimation("Opacity", fade);

            var slide = compositor.CreateVector3KeyFrameAnimation();
            if (fromOffset is Vector3 offset) slide.InsertKeyFrame(0f, offset);
            else slide.InsertExpressionKeyFrame(0f, "this.StartingValue");
            slide.InsertKeyFrame(1f, toOffset, easing);
            slide.Duration = TimeSpan.FromMilliseconds(PageTransitionMs);
            visual.StartAnimation("Translation", slide);
        }

        // ends a page change in flight at its end state: the old page gone, the new one in place, the card at its
        // height
        private void CompletePageChange()
        {
            _pageBatch = null;

            if (_leavingLayer is PageLayer leaving)
            {
                _leavingLayer = null;
                LeaveLayer(leaving, _isLeavingRemoved);
            }

            ResetLayerVisual(_layers[^1]);

            if (_isHeightAnimating)
            {
                StopCardHeightAnimation();
                SetCardHeight(_heightToPx);
            }
        }

        private void LeaveLayer(PageLayer layer, bool remove)
        {
            ResetLayerVisual(layer);
            layer.Root.Visibility = Visibility.Collapsed;
            if (remove) PageHost.Children.Remove(layer.Root);
        }

        private static void ResetLayerVisual(PageLayer layer)
        {
            var visual = ElementCompositionPreview.GetElementVisual(layer.Root);
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            layer.Root.IsHitTestVisible = true;
        }

        // the flyout opens on the root page again once it hid, as the Windows quick settings do
        private void ReturnToRoot()
        {
            CompletePageChange();
            if (_layers.Count < 2) return;

            var shown = _layers[^1];
            while (_layers.Count > 1)
            {
                PageHost.Children.Remove(_layers[^1].Root);
                _layers.RemoveAt(_layers.Count - 1);
            }

            var root = _layers[0];
            root.ReturnFocus = null;
            root.Root.Visibility = Visibility.Visible;
            ResetLayerVisual(root);

            shown.Page?.RaiseShownChanged(false);
        }

        // the pages slide inside the body, never over the card edges
        private void PageHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            PageHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        }


        // === backdrop link ===

        // creates the link and hangs its visual behind the card; without it the flyout keeps the window level
        // construction
        private void EnsureBackdropLink()
        {
            if (_backdropLink != null) return;

            WinBackdropLink? link = null;
            try
            {
                var compositor = ElementCompositionPreview.GetElementVisual(FlyoutBackdropHost).Compositor;
                link = WinBackdropLink.Create(compositor);
                link.BorderMode = BackdropLinkBorderMode;
                link.PlacementVisual.BorderMode = BackdropPlacementBorderMode;

                ElementCompositionPreview.SetElementChildVisual(FlyoutBackdropHost, link.PlacementVisual);
                FlyoutBackdropHost.SizeChanged += FlyoutBackdropHost_SizeChanged;

                _backdropLink = link;
                Debug.WriteLine($"[BackdropLink] created via {link.ActivationRoute}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BackdropLink] failed: 0x{ex.HResult:X8} {ex.GetType().Name}: {ex.Message}");
                if (link != null) RetireLink(link);
            }
        }

        // the material stops inside the card stroke, so the stroke lies over the backdrop and the shadow like the
        // native one; sizes are in dip, the inset follows the pixel snapped stroke (a scale change resizes the host)
        private void FlyoutBackdropHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_backdropLink == null) return;

            var visual = _backdropLink.PlacementVisual;
            float width = (float)e.NewSize.Width;
            float height = (float)e.NewSize.Height;
            visual.Size = new Vector2(width, height);

            double scale = FlyoutBackdropHost.XamlRoot?.RasterizationScale ?? 1.0;
            float inset = (float)(CardStrokePx(scale) / scale);
            // the corners 1 px tighter: clip and stroke antialias the same corner pixels, and their partial coverages
            // left a hairline of backdrop between them; this way the material reaches under the stroke edge there
            var radius = new Vector2(CardCornerRadiusDip - inset - (float)(1.0 / scale));
            visual.Clip = visual.Compositor.CreateRectangleClip(
                inset, inset, width - inset, height - inset, radius, radius, radius, radius);
        }

        // the card stroke in physical px; layout rounding snaps the 1 dip stroke to whole pixels (2 at 175 percent),
        // so material and shadow cut-out start behind that
        private static double CardStrokePx(double scale) => Math.Max(1.0, Math.Round(CardBorderDip * scale));

        // drops the link for good: no controller may target it any more (UI thread only, see _backdropLink)
        private void RetireBackdropLink()
        {
            if (_backdropLink == null) return;

            var link = _backdropLink;
            _backdropLink = null;
            FlyoutBackdropHost.SizeChanged -= FlyoutBackdropHost_SizeChanged;

            try
            {
                ElementCompositionPreview.SetElementChildVisual(FlyoutBackdropHost, null);
            }
            catch { }

            RetireLink(link);
        }

        private static void RetireLink(WinBackdropLink link)
        {
            _retiredBackdropLinks.Add(link);
            try
            {
                link.Close();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BackdropLink] close failed: 0x{ex.HResult:X8} {ex.Message}");
            }
        }

        // the card construction, whenever the link exists: the window is transparent, the material rides the card
        private bool UsesCardWindow => _backdropLink != null;


        // === shadow policy ===

        private void InitializeShadowPolicy()
        {
            try
            {
                _uiSettings = new UISettings();
                _uiSettings.AdvancedEffectsEnabledChanged += OnTransparencyChanged;
                UpdateShadowPolicy();
            }
            catch
            {
                // UISettings unavailable; no shadow policy
            }
        }

        // Windows transparency switched; the material comes and goes with it (raised off the ui thread)
        private void OnTransparencyChanged(UISettings sender, object args)
        {
            this.DispatcherQueue.TryEnqueue(SetBackdrop);
        }

        private bool IsTransparencyEnabled => _uiSettings != null && _uiSettings.AdvancedEffectsEnabled;

        private void UpdateShadowPolicy()
        {
            if (_hwnd == IntPtr.Zero) return;

            // the card window takes the flat branch in both states; the card draws corners and border itself
            if (IsTransparencyEnabled && !UsesCardWindow)
            {
                // transparency on; DWM rounds the corners and clips the acrylic (the native shadow comes with it)
                int cornerPreference = DWMWCP_ROUND;
                DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPreference, sizeof(int));

                var margins = new MARGINS { cxLeftWidth = 0, cxRightWidth = 0, cyTopHeight = 1, cyBottomHeight = 0 };
                DwmExtendFrameIntoClientArea(_hwnd, ref margins);

                int policy = DWMNCRP_DISABLED;
                DwmSetWindowAttribute(_hwnd, DWMWA_NCRENDERING_POLICY, ref policy, sizeof(int));
            }
            else
            {
                // transparency off or the card window; no DWM rounding and no shadow, the XAML border draws the 8px
                // corners
                int cornerPreference = DWMWCP_DONOTROUND;
                DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPreference, sizeof(int));

                var margins = new MARGINS { cxLeftWidth = 0, cxRightWidth = 0, cyTopHeight = 0, cyBottomHeight = 0 };
                DwmExtendFrameIntoClientArea(_hwnd, ref margins);

                int policy = DWMNCRP_DISABLED;
                DwmSetWindowAttribute(_hwnd, DWMWA_NCRENDERING_POLICY, ref policy, sizeof(int));

                int borderColor = DWMWA_COLOR_NONE;
                DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
            }

            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }


        // === win32 message handling ===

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


        // === card slide and content fade ===

        // the card at its start, translated toward the taskbar and the content faded out; a reopen during the close
        // turns around where the card is instead
        private void PrepareSlideIn()
        {
            CancelSlideOut();
            _isSlideTurningAround = _appWindow.IsVisible && _isPlaced;

            if (_isSlideTurningAround) return;

            ElementCompositionPreview.GetElementVisual(RootGrid).Opacity = EnterFadeStartOpacity;

            if (UsesCardWindow)
            {
                var visual = ElementCompositionPreview.GetElementVisual(FlyoutWindowRoot);
                visual.StopAnimation("Translation");
                visual.Properties.InsertVector3("Translation", _slideDirection * SlideDistanceDip);
            }
        }

        // out from behind the taskbar edge, our ease-out cubic; the window level construction only fades, its
        // backdrop fills the window rect and would stay behind as a plate
        private void SlideIn()
        {
            CancelSlideOut();

            var compositor = ElementCompositionPreview.GetElementVisual(FlyoutWindowRoot).Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(1f / 3f, 1f), new Vector2(2f / 3f, 1f));

            PlayContentFade(_isSlideTurningAround ? null : EnterFadeStartOpacity, EnterFadeEndOpacity, EnterAnimationDurationMs, easing);

            if (_isCardWindow)
            {
                PlayCardSlide(_isSlideTurningAround ? null : _slideDirection * SlideDistanceDip, Vector3.Zero, EnterAnimationDurationMs, easing);
            }
        }

        // back behind the taskbar edge on the Quick Settings curve, from wherever the open has got to; the window
        // hides once the batch completes
        private void SlideOut(Action onCompleted)
        {
            var compositor = ElementCompositionPreview.GetElementVisual(FlyoutWindowRoot).Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(ExitEasingControlPoint1, ExitEasingControlPoint2);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _exitBatch = batch;

            PlayContentFade(null, ExitFadeEndOpacity, ExitAnimationDurationMs, easing);

            if (_isCardWindow)
            {
                PlayCardSlide(null, _slideDirection * ExitSlideDistanceDip, ExitAnimationDurationMs, easing);
            }

            batch.End();
            batch.Completed += (s, e) => DispatcherQueue.TryEnqueue(() =>
            {
                if (_exitBatch != batch) return;
                _exitBatch = null;
                onCompleted();
            });
        }

        // drops a close in flight, so its completion no longer hides the window (a reopen during the close)
        private void CancelSlideOut()
        {
            _exitBatch = null;
            _isHiding = false;
        }

        // opacity of the content only; from null starts at the current value, so a close can interrupt an open
        private void PlayContentFade(float? fromOpacity, float toOpacity, int durationMs, CompositionEasingFunction easing)
        {
            var visual = ElementCompositionPreview.GetElementVisual(RootGrid);

            var opacityAnim = visual.Compositor.CreateScalarKeyFrameAnimation();
            if (fromOpacity is float from)
            {
                opacityAnim.InsertKeyFrame(0.0f, from);
            }
            else
            {
                opacityAnim.InsertExpressionKeyFrame(0.0f, "this.StartingValue");
            }
            opacityAnim.InsertKeyFrame(1.0f, toOpacity, easing);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(durationMs);
            visual.StartAnimation("Opacity", opacityAnim);
        }

        // the translation of the whole window content (shadow, material, card), in dip; from null as above
        // on the handoff visual only (start value included, see PrepareSlideIn); the XAML Translation property is
        // never set, a static value there wins against the animation and leaves the card at its start
        private void PlayCardSlide(Vector3? from, Vector3 to, int durationMs, CompositionEasingFunction easing)
        {
            var visual = ElementCompositionPreview.GetElementVisual(FlyoutWindowRoot);

            var slideAnim = visual.Compositor.CreateVector3KeyFrameAnimation();
            if (from is Vector3 start)
            {
                slideAnim.InsertKeyFrame(0.0f, start);
            }
            else
            {
                slideAnim.InsertExpressionKeyFrame(0.0f, "this.StartingValue");
            }
            slideAnim.InsertKeyFrame(1.0f, to, easing);
            slideAnim.Duration = TimeSpan.FromMilliseconds(durationMs);
            visual.StartAnimation("Translation", slideAnim);
        }


        // === placement ===

        private enum TaskbarEdge { Bottom, Top, Left, Right }

        // the card at its tallest on screen in px, the taskbar edge it slides from and the scale it was computed at
        private readonly record struct Placement(RectInt32 MaxCard, TaskbarEdge Edge, double Scale);

        // the card sits in the corner of the work area at the end of the primary taskbar; at its tallest it reaches
        // the far side of the work area, and it grows away from the taskbar
        private Placement ComputePlacement()
        {
            var display = DisplayArea.Primary;
            var work = display.WorkArea;
            var edge = TaskbarEdgeOf(work, display.OuterBounds);
            double scale = ScaleAt(work);

            int margin = Px(FlyoutMarginDip, scale);
            int width = Px(_widthDip, scale);
            int maxHeight = Math.Max(Px(MinCardHeightDip, scale), work.Height - (2 * margin));

            // inside the work area; the start edges win when the card does not fit
            int x = edge == TaskbarEdge.Left ? work.X + margin : work.X + work.Width - margin - width;
            x = Math.Max(work.X + margin, x);
            int y = work.Y + margin;

            return new Placement(new RectInt32(x, y, width, maxHeight), edge, scale);
        }

        // the window around the card: on the card construction the strip the tallest card fills, grown by the shadow
        // margin, the larger one below unless the taskbar sits there and cuts the shadow at its edge; the window level
        // construction is the card itself
        private void ApplyPlacement(Placement placement)
        {
            double scale = placement.Scale;
            var max = placement.MaxCard;

            _placement = placement;
            _isCardWindow = UsesCardWindow;
            _cardShadowTopPx = _isCardWindow ? Px(FlyoutShadowMarginDip, scale) : 0;
            _cardShadowBottomPx = !_isCardWindow ? 0 : Px(
                placement.Edge == TaskbarEdge.Bottom ? FlyoutShadowMarginDip : FlyoutShadowFalloffMarginDip, scale);
            _shadowScale = scale;
            _isPlaced = true;

            if (_isCardWindow)
            {
                int sidePx = _cardShadowTopPx;
                MoveWindow(new RectInt32(
                    max.X - sidePx,
                    max.Y - _cardShadowTopPx,
                    max.Width + (2 * sidePx),
                    max.Height + _cardShadowTopPx + _cardShadowBottomPx));
            }

            UpdateShadowPolicy();
            UpdateCardHeight(animate: false);
        }

        // the card at the given height inside the still window, on its taskbar end; the window level construction
        // moves the window instead
        private void SetCardHeight(int heightPx)
        {
            _cardHeightPx = heightPx;
            double scale = _placement.Scale;
            var max = _placement.MaxCard;
            int cardY = _placement.Edge == TaskbarEdge.Top ? 0 : max.Height - heightPx;

            if (!_isCardWindow)
            {
                MoveWindow(new RectInt32(max.X, max.Y + cardY, max.Width, heightPx));
                FlyoutRootBorder.Margin = new Thickness(0);
                FlyoutBackdropHost.Margin = new Thickness(0);
                _shadowCardRectPx = new RectInt32(0, 0, max.Width, heightPx);
                RenderCardShadow();
                return;
            }

            // the same pixels as XAML margin, so the card lands on exactly this rect
            var card = new RectInt32(_cardShadowTopPx, _cardShadowTopPx + cardY, max.Width, heightPx);
            var cardMargin = new Thickness(
                card.X / scale,
                card.Y / scale,
                (_windowRect.Width - card.X - card.Width) / scale,
                (_windowRect.Height - card.Y - card.Height) / scale);
            FlyoutRootBorder.Margin = cardMargin;
            FlyoutBackdropHost.Margin = cardMargin;
            _shadowCardRectPx = card;

            if (_isHeightAnimating)
            {
                StretchCardShadow();
                return;
            }

            Canvas.SetTop(FlyoutShadowImage, 0);
            FlyoutShadowImage.NineGrid = new Thickness(0);
            FlyoutShadowImage.Height = _windowRect.Height / scale;
            RenderCardShadow();
            SetCardWindowRegion(card);
        }

        // the card height the shown page asks for, capped at the tallest card; the page is held at the body height
        // of that card, so its layout stays put while the card moves to it
        private void UpdateCardHeight(bool animate)
        {
            if (!_isPlaced) return;

            double scale = _placement.Scale;
            int strokePx = (int)CardStrokePx(scale);
            var layer = _layers[^1];

            // rounded up and with the stroke in whole pixels, as layout rounding draws it, so the body never falls a
            // pixel short and scrolls
            double naturalDip = MeasureLayerHeightDip(layer);
            double footerDip = MeasureFooterHeightDip();
            int heightPx = (int)Math.Ceiling((naturalDip + footerDip) * scale) + (2 * strokePx);
            heightPx = Math.Min(heightPx, _placement.MaxCard.Height);

            double bodyDip = ((heightPx - (2 * strokePx)) / scale) - footerDip;
            layer.Root.Height = Math.Max(0, bodyDip);
            layer.Header?.ShowLine(naturalDip > bodyDip + 0.5);

            if (animate && _isCardWindow && heightPx != _cardHeightPx)
            {
                AnimateCardHeight(heightPx);
                return;
            }

            StopCardHeightAnimation();
            SetCardHeight(heightPx);
        }

        private double MeasureLayerHeightDip(PageLayer layer)
        {
            var available = new Size(_widthDip - (2 * CardBorderDip), double.PositiveInfinity);
            double height = 0;

            if (layer.Header != null)
            {
                layer.Header.Measure(available);
                height += layer.Header.DesiredSize.Height;
            }

            layer.Presenter.Measure(available);
            return height + layer.Presenter.DesiredSize.Height;
        }

        private double MeasureFooterHeightDip()
        {
            if (FooterBorder.Visibility != Visibility.Visible) return 0;

            FooterBorder.Measure(new Size(_widthDip - (2 * CardBorderDip), double.PositiveInfinity));
            return FooterBorder.DesiredSize.Height;
        }

        // moves the window only when its rect changes, a reopen at the same place leaves it alone
        private void MoveWindow(RectInt32 rect)
        {
            if (_hasWindowRect && rect == _windowRect) return;

            _windowRect = rect;
            _hasWindowRect = true;
            _shadowWindowSizePx = new SizeInt32(rect.Width, rect.Height);
            _appWindow.MoveAndResize(rect);
        }

        // clips the window to the card and its shadow margin, so the rest of the strip lets clicks through to the
        // desktop; null lifts it while the card changes its height
        private void SetCardWindowRegion(RectInt32? card)
        {
            if (card is not RectInt32 rect)
            {
                SetWindowRgn(_hwnd, IntPtr.Zero, true);
                return;
            }

            int top = Math.Max(0, rect.Y - _cardShadowTopPx);
            int bottom = Math.Min(_windowRect.Height, rect.Y + rect.Height + _cardShadowBottomPx);

            // the window owns the region from here on
            SetWindowRgn(_hwnd, CreateRectRgn(0, top, _windowRect.Width, bottom), true);
        }


        // === card height ===

        // the card from its height now to the new one, ease-out cubic like the drawer of FluentSensors; the window
        // region is lifted meanwhile and the shadow stretched, see SetCardHeight
        private void AnimateCardHeight(int heightPx)
        {
            _heightFromPx = _cardHeightPx;
            _heightToPx = heightPx;
            _heightClock.Restart();

            if (_isHeightAnimating) return;

            _isHeightAnimating = true;
            SetCardWindowRegion(null);
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnCardHeightFrame;
        }

        private void OnCardHeightFrame(object? sender, object e)
        {
            double t = Math.Min(1.0, _heightClock.Elapsed.TotalMilliseconds / PageTransitionMs);
            double eased = 1.0 - Math.Pow(1.0 - t, 3);

            if (t >= 1.0) StopCardHeightAnimation();

            SetCardHeight(_heightFromPx + (int)Math.Round((_heightToPx - _heightFromPx) * eased));
        }

        private void StopCardHeightAnimation()
        {
            if (!_isHeightAnimating) return;

            _isHeightAnimating = false;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnCardHeightFrame;
        }

        // during a height change the last shadow bitmap follows the card edges, a render per frame is too slow; a
        // nine grid keeps the shadow above and below the card with its corners unscaled and stretches only the sides
        // between (the grid in bitmap pixels, the image in dip)
        private void StretchCardShadow()
        {
            var rendered = _shadowRenderedFor.Card;
            if (FlyoutShadowImage.Source == null || rendered.Height <= 0) return;

            double scale = _shadowScale;
            int capPx = (int)Math.Ceiling(CardCornerRadiusDip * scale) + 2;
            FlyoutShadowImage.NineGrid = new Thickness(
                0, rendered.Y + capPx, 0, _shadowWindowSizePx.Height - (rendered.Y + rendered.Height) + capPx);

            int topDeltaPx = _shadowCardRectPx.Y - rendered.Y;
            int bottomDeltaPx = (_shadowCardRectPx.Y + _shadowCardRectPx.Height) - (rendered.Y + rendered.Height);
            Canvas.SetTop(FlyoutShadowImage, topDeltaPx / scale);
            FlyoutShadowImage.Height = (_shadowWindowSizePx.Height - topDeltaPx + bottomDeltaPx) / scale;
        }


        // the side the work area is inset from; an auto hidden taskbar insets nothing and counts as the bottom
        private static TaskbarEdge TaskbarEdgeOf(RectInt32 work, RectInt32 outer)
        {
            if (work.Y > outer.Y) return TaskbarEdge.Top;
            if (work.X > outer.X) return TaskbarEdge.Left;
            if (work.X + work.Width < outer.X + outer.Width) return TaskbarEdge.Right;
            return TaskbarEdge.Bottom;
        }

        private static Vector3 SlideDirectionOf(TaskbarEdge edge) => edge switch
        {
            TaskbarEdge.Top => new Vector3(0, -1, 0),
            TaskbarEdge.Left => new Vector3(-1, 0, 0),
            TaskbarEdge.Right => new Vector3(1, 0, 0),
            _ => new Vector3(0, 1, 0)
        };

        // the scale of the monitor the work area is on, which need not be the one the window is on yet
        private static double ScaleAt(RectInt32 work)
        {
            var monitor = MonitorFromPoint(new POINT { X = work.X + 1, Y = work.Y + 1 }, MONITOR_DEFAULTTONEAREST);
            return GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1.0;
        }

        private static int Px(double dip, double scale) => (int)Math.Round(dip * scale);


        // === user interaction & dismiss ===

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

        private void FlyoutWindowRoot_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Escape) return;

            e.Handled = true;
            HideAll();
        }

        // --- memory leak: FlyoutWindow never released after close ---
        // problem: WinUI 3 never releases a closed secondary Window (confirmed, still open, even with empty content):
        // https://github.com/microsoft/microsoft-ui-xaml/issues/9063
        // fix: hide instead of closing; FlyoutHost keeps every flyout for the life of the app
        private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            args.Cancel = true;
            HideFlyout();
        }


        // === theme and backdrop ===

        // an in-app theme switch is a plain repaint, never a rebuild
        private void ApplyTheme()
        {
            if (this.Content is FrameworkElement rootElement)
            {
                rootElement.RequestedTheme = _theme;
            }

            FlyoutRootBorder.RequestedTheme = _theme;

            SetConfigurationSourceTheme();
            UpdateAcrylicProperties();
            UpdateSolidBackground();
        }

        private bool IsCurrentThemeLight()
        {
            if (_theme == ElementTheme.Light) return true;
            if (_theme == ElementTheme.Dark) return false;

            try
            {
                return this.Content is FrameworkElement fe && fe.ActualTheme == ElementTheme.Light;
            }
            catch
            {
                return false;
            }
        }

        // the Windows flyout acrylic; over a flat backdrop the controller resolves to lerp(backdrop, tint, luminosity),
        // the native shell flyouts measure as 4 percent backdrop transmission in dark and 9.4 in light
        // the tint blend carries hue and saturation only, so a gray tint takes the color out of what shows through;
        // tints are the Fluent acrylic base tones (AcrylicBackgroundFillColorBaseBrush):
        // https://github.com/microsoft/microsoft-ui-xaml/blob/6aed8d97fdecfe9b19d70c36bd1dacd9c6add7c1/dev/Materials/Acrylic/AcrylicBrush_19h1_themeresources.xaml
        private static readonly Windows.UI.Color AcrylicDarkTintColor = Windows.UI.Color.FromArgb(255, 0x20, 0x20, 0x20);
        private const float AcrylicDarkLuminosity = 0.96f;
        private const float AcrylicDarkTintOpacity = 0.8f;

        private static readonly Windows.UI.Color AcrylicLightTintColor = Windows.UI.Color.FromArgb(255, 0xF3, 0xF3, 0xF3);
        private const float AcrylicLightLuminosity = 0.902f;
        private const float AcrylicLightTintOpacity = 0.5f;

        private void UpdateAcrylicProperties()
        {
            if (_acrylicController == null) return;

            bool isLight = IsCurrentThemeLight();
            var tint = isLight ? AcrylicLightTintColor : AcrylicDarkTintColor;
            _acrylicController.TintColor = tint;
            _acrylicController.TintOpacity = isLight ? AcrylicLightTintOpacity : AcrylicDarkTintOpacity;
            _acrylicController.LuminosityOpacity = isLight ? AcrylicLightLuminosity : AcrylicDarkLuminosity;
            _acrylicController.FallbackColor = tint;
        }

        // paints the surfaces for the current backdrop:
        // 1. acrylic; root and footer transparent, the body keeps its translucent lift
        // 2. Windows transparency off; every surface its own flat opaque color
        // colors come from the theme dictionary of the window; (the XAML {ThemeResource} is only the first paint, a
        // local value from here outranks it)
        private void UpdateSolidBackground()
        {
            bool isLight = IsCurrentThemeLight();
            var themeDictionary = (ResourceDictionary)FlyoutWindowRoot.Resources
                .ThemeDictionaries[isLight ? "Light" : "Default"];

            var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            bool onGlass = _acrylicController != null;

            if (onGlass)
            {
                FlyoutRootBorder.Background = transparent;
                FooterBorder.Background = transparent;
                BodySurface.Background = (Brush)themeDictionary["FlyoutBodyBackground"];
            }
            else
            {
                FlyoutRootBorder.Background = (Brush)themeDictionary["FlyoutWindowBackground"];
                FooterBorder.Background = (Brush)themeDictionary["FlyoutFooterBackground"];
                BodySurface.Background = transparent;
            }

            // both strokes are translucent: the card stroke the same in every mode, the separator with its own alpha
            // on glass, tuned against the material instead of the opaque surfaces
            FlyoutRootBorder.BorderBrush = (Brush)themeDictionary["FlyoutWindowBorderBrush"];
            FooterBorder.BorderBrush = (Brush)themeDictionary[
                onGlass ? "FlyoutFooterSeparatorOnGlassBrush" : "FlyoutFooterSeparatorBrush"];

            // the grain belongs to the acrylic look
            Grain.Show(onGlass, FlyoutRootBorder.ActualWidth, FlyoutRootBorder.ActualHeight);

            // the shadow opacities follow the theme
            RenderCardShadow();
        }

        // acrylic while Windows transparency is on, the flat surfaces of UpdateSolidBackground otherwise
        private void SetBackdrop()
        {
            DispatcherQueue.EnsureSystemDispatcherQueue();

            if (_configurationSource == null)
            {
                _configurationSource = new SystemBackdropConfiguration { IsInputActive = true };
            }

            SetConfigurationSourceTheme();

            _acrylicController?.Dispose();
            _acrylicController = null;
            this.SystemBackdrop = null;

            if (IsTransparencyEnabled && DesktopAcrylicController.IsSupported())
            {
                _acrylicController = new DesktopAcrylicController();
                // Base is the variant the Windows 11 shell surfaces use:
                // https://learn.microsoft.com/windows/windows-app-sdk/api/winrt/microsoft.ui.composition.systembackdrops.desktopacrylickind
                _acrylicController.Kind = DesktopAcrylicKind.Base;
                AddBackdropTarget(_acrylicController);
                _acrylicController.SetSystemBackdropConfiguration(_configurationSource);

                UpdateAcrylicProperties();
            }

            // the card window stays transparent under the link material, the window level one only without a
            // controller
            if (UsesCardWindow || _acrylicController == null)
            {
                this.SystemBackdrop = new TransparentTintBackdrop();
            }

            UpdateSolidBackground();

            // a retired link switches the construction, which moves the window around the card
            if (_isPlaced && _isCardWindow != UsesCardWindow)
            {
                ApplyPlacement(ComputePlacement());
            }
            else
            {
                UpdateShadowPolicy();
            }
        }

        // the link when there is one, the window otherwise; a link the controller refuses is retired, so the flyout
        // falls back to the window level construction for good (SetBackdrop then re-places the window)
        private void AddBackdropTarget(ISystemBackdropControllerWithTargets controller)
        {
            if (_backdropLink != null)
            {
                try
                {
                    controller.AddSystemBackdropTarget(_backdropLink.Target);
                    return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[BackdropLink] target refused: 0x{ex.HResult:X8} {ex.Message}");
                    RetireBackdropLink();
                }
            }

            controller.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        }

        private void SetConfigurationSourceTheme()
        {
            if (_configurationSource == null) return;

            _configurationSource.Theme = IsCurrentThemeLight()
                ? SystemBackdropTheme.Light
                : SystemBackdropTheme.Dark;
        }


        // === card shadow ===

        // the Windows shell shadow (Quick Settings), fitted over every margin pixel of a 1022 px card at 175 percent:
        // three layers composed as 1 - (1 - a1)(1 - a2)(1 - a3), each a box around the card with Gaussian blurred
        // edges; same geometry in both themes, light about half as strong; only with Windows transparency on, the
        // shell draws none without it
        // the third layer fades the sides out toward the top, over a stretch that grows with the card height, so its
        // top edge scales
        private const double ShadowFitScale = 1.75;
        private const double ShadowFitCardHeightPx = 1022;
        private static readonly ShadowLayer[] CardShadowLayers =
        [
            // tight
            new(SigmaXPx: 5.91, SpreadXPx: -5.76, TopPx: 8.80, TopSigmaPx: 5.91, BottomPx: -2.72, BottomSigmaPx: 5.91,
                TopScalesWithHeight: false, DarkOpacity: 0.685, LightOpacity: 0.277),
            // wide, further down
            new(SigmaXPx: 13.08, SpreadXPx: -9.60, TopPx: 30.32, TopSigmaPx: 13.08, BottomPx: 11.12, BottomSigmaPx: 13.08,
                TopScalesWithHeight: false, DarkOpacity: 0.314, LightOpacity: 0.151),
            // side ramp
            new(SigmaXPx: 10.35, SpreadXPx: 1.25, TopPx: 185.16, TopSigmaPx: 78.09, BottomPx: 8.40, BottomSigmaPx: 14.94,
                TopScalesWithHeight: true, DarkOpacity: 0.150, LightOpacity: 0.080),
        ];

        // one layer, in px at ShadowFitScale: the card rect grown sideways by SpreadXPx, its top edge moved down by
        // TopPx and its bottom edge by BottomPx, each edge blurred with its own sigma
        private readonly record struct ShadowLayer(
            double SigmaXPx, double SpreadXPx, double TopPx, double TopSigmaPx, double BottomPx, double BottomSigmaPx,
            bool TopScalesWithHeight, double DarkOpacity, double LightOpacity);

        // geometry from SetCardHeight, in physical px; the card rect is window local
        private SizeInt32 _shadowWindowSizePx;
        private RectInt32 _shadowCardRectPx;
        private double _shadowScale;

        // what the current bitmap was rendered for, so an unchanged open does not render again
        private (SizeInt32 Window, RectInt32 Card, double Scale, bool IsLight) _shadowRenderedFor;

        private void RenderCardShadow()
        {
            bool show = UsesCardWindow && IsTransparencyEnabled && _shadowWindowSizePx.Width > 0 && _shadowScale > 0;
            FlyoutShadowImage.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) return;

            bool isLight = IsCurrentThemeLight();
            var renderFor = (_shadowWindowSizePx, _shadowCardRectPx, _shadowScale, isLight);
            if (FlyoutShadowImage.Source != null && renderFor == _shadowRenderedFor) return;

            int width = _shadowWindowSizePx.Width;
            int height = _shadowWindowSizePx.Height;
            var card = _shadowCardRectPx;
            double fitToWindow = _shadowScale / ShadowFitScale;

            // transmission per pixel, multiplied up layer by layer; a blurred rect is separable, so each layer is one
            // profile across and one down
            var transmission = new double[width * height];
            Array.Fill(transmission, 1.0);

            double heightScale = card.Height / (ShadowFitCardHeightPx * fitToWindow);

            // the rows the window region shows, the card and its margins; the rest of the strip stays clear
            int firstRow = Math.Max(0, card.Y - _cardShadowTopPx);
            int lastRow = Math.Min(height, card.Y + card.Height + _cardShadowBottomPx);

            foreach (var layer in CardShadowLayers)
            {
                double topScale = layer.TopScalesWithHeight ? fitToWindow * heightScale : fitToWindow;
                double spreadX = layer.SpreadXPx * fitToWindow;
                double sigmaX = layer.SigmaXPx * fitToWindow;
                double opacity = isLight ? layer.LightOpacity : layer.DarkOpacity;

                var across = BlurredEdgeProfile(width,
                    card.X - spreadX, sigmaX,
                    card.X + card.Width + spreadX, sigmaX);
                var down = BlurredEdgeProfile(height,
                    card.Y + (layer.TopPx * topScale), layer.TopSigmaPx * topScale,
                    card.Y + card.Height + (layer.BottomPx * fitToWindow), layer.BottomSigmaPx * fitToWindow);

                for (int y = firstRow; y < lastRow; y++)
                {
                    double row = opacity * down[y];
                    if (row <= 0) continue;

                    int offset = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        transmission[offset + x] *= 1.0 - (row * across[x]);
                    }
                }
            }

            // black with alpha, premultiplied; cut out under the material, inside the card stroke (the stroke lies
            // over the shadow, as on the native flyouts), antialiased along the rounded edge
            double inset = CardStrokePx(_shadowScale);
            double radius = (CardCornerRadiusDip * _shadowScale) - inset;
            var pixels = new byte[width * height * 4];
            for (int y = firstRow; y < lastRow; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    double alpha = 1.0 - transmission[(y * width) + x];
                    alpha *= 1.0 - RoundedRectCoverage(x + 0.5, y + 0.5, card, inset, radius);
                    pixels[(((y * width) + x) * 4) + 3] = (byte)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * 255.0);
                }
            }

            var bitmap = new WriteableBitmap(width, height);
            using (var stream = bitmap.PixelBuffer.AsStream())
            {
                stream.Write(pixels, 0, pixels.Length);
            }
            bitmap.Invalidate();

            // one bitmap pixel per physical pixel
            FlyoutShadowImage.Width = width / _shadowScale;
            FlyoutShadowImage.Height = height / _shadowScale;
            FlyoutShadowImage.Source = bitmap;
            _shadowRenderedFor = renderFor;
        }

        // a box from start to end, each edge blurred with its own Gaussian, sampled at the pixel centers
        private static double[] BlurredEdgeProfile(int length, double start, double startSigma, double end, double endSigma)
        {
            var profile = new double[length];
            for (int i = 0; i < length; i++)
            {
                double center = i + 0.5;
                profile[i] = Math.Max(0.0, NormalCdf((center - start) / startSigma) - NormalCdf((center - end) / endSigma));
            }
            return profile;
        }

        // how much of the pixel at the point the rect, shrunk by inset, covers, from the signed distance to its
        // rounded outline
        private static double RoundedRectCoverage(double px, double py, RectInt32 rect, double inset, double radius)
        {
            double centerX = rect.X + (rect.Width / 2.0);
            double centerY = rect.Y + (rect.Height / 2.0);
            double halfWidth = (rect.Width / 2.0) - inset;
            double halfHeight = (rect.Height / 2.0) - inset;
            double qx = Math.Abs(px - centerX) - (halfWidth - radius);
            double qy = Math.Abs(py - centerY) - (halfHeight - radius);
            double outside = Math.Sqrt(Math.Pow(Math.Max(qx, 0), 2) + Math.Pow(Math.Max(qy, 0), 2));
            double distance = outside + Math.Min(Math.Max(qx, qy), 0) - radius;
            return Math.Clamp(0.5 - distance, 0.0, 1.0);
        }

        // standard normal cumulative distribution; Abramowitz and Stegun 7.1.26 for erf, error below 1.5e-7
        private static double NormalCdf(double z)
        {
            double x = Math.Abs(z) / Math.Sqrt(2.0);
            double t = 1.0 / (1.0 + (0.3275911 * x));
            double polynomial = t * (0.254829592 + (t * (-0.284496736 + (t * (1.421413741 + (t * (-1.453152027 + (t * 1.061405429))))))));
            double erf = 1.0 - (polynomial * Math.Exp(-x * x));
            return z >= 0 ? 0.5 * (1.0 + erf) : 0.5 * (1.0 - erf);
        }


        // === acrylic grain ===

        // created on first use; the first SetBackdrop runs from the constructor
        private AcrylicGrain? _grain;
        private AcrylicGrain Grain => _grain ??= new AcrylicGrain(FlyoutNoiseHost, FlyoutNoiseOverlay, FlyoutRootBorder);

        private void FlyoutRootBorder_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!Grain.IsVisible) return;

            Grain.Ensure(e.NewSize.Width, e.NewSize.Height);
        }
    }
}
