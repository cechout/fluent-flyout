using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Graphics;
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


        // === fields ===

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
        private const TaskbarAnchor Anchor = TaskbarAnchor.Start;

        // --- taskbar startup animation settings ---
        public const int TaskbarStartupSlideDistanceDip = 40;
        public const int TaskbarStartupDurationMs = 260;
        public const int TaskbarStartupDelayMs = 1200; // until window and content are ready
        public const float TaskbarStartupStartOpacity = 0.0f;

        // --- placement animations ---
        // in ms; the follow slide moves the window along the startup curve (Fluent 2 decelerate), the exit plays the
        // startup slide backwards on the mirrored curve (Fluent 2 accelerate)
        private const int TrayFollowDurationMs = 260; // a move after the tray or the task buttons, same size only
        private const int TaskbarExitDurationMs = 200; // on close
        private const int RoomFadeDurationMs = 120; // out when the task buttons leave no room, in once they do again

        // --- drag-to-reposition settings ---
        private const int DragThresholdPixels = 4; // physical px before a drag starts
        private bool _isPotentialDrag;
        private bool _isDragging;
        private bool _suppressClick;
        private int _dragStartCursorAlong; // along the taskbar, at press
        private int _dragStartWindowAlong;
        private WinTaskbarInfo? _dragTaskbar;
        private RectInt32 _currentScreenRect;

        // tray and task button bounds, so the widget never covers a button
        private readonly WinTaskbarTrayTracker _trayTracker = new();

        // the follow slide: the window rect it started from and goes to, per frame on _moveTimer
        private DispatcherQueueTimer? _moveTimer;
        private readonly System.Diagnostics.Stopwatch _moveClock = new();
        private RectInt32 _moveFrom;
        private RectInt32 _moveTo;
        private RectInt32 _moveShown; // where the window is right now while sliding

        private bool _isContentFadedOut; // no room, the button is faded out (RoomFadeDurationMs)
        private bool _isClosingAnimated; // the exit plays, CloseWidget finishes once it is done
        private int _contentAnimationId; // a newer content animation makes the completion of an older one a no-op

        // taskbar snapshot the widget was last laid out for; FollowTaskbar compares against it to skip polls that
        // only changed a secondary taskbar
        private WinTaskbarInfo? _placedTaskbar;

        private ScreenEdge PlacedEdge => _placedTaskbar?.Edge ?? ScreenEdge.Bottom;

        private int CurrentOffsetDip
        {
            get => _host.OffsetsDip.TryGetValue(PlacedEdge, out int offsetDip) ? offsetDip : AnchorOffsetDip;
            set => _host.OffsetsDip[PlacedEdge] = value;
        }

        // --- taskbar button animation settings ---
        // in ms; (each one matches the Windows taskbar button)
        private const int HoverBackgroundDelayMs = 0;
        private const int HoverBackgroundDurationMs = 83; // ControlFasterAnimationDuration
        private const int HoverStrokeDurationMs = 0;
        private const int ExitBackgroundDurationMs = 167; // ControlFastAnimationDuration
        private const int ExitStrokeDurationMs = 40;
        private const int PressDurationMs = 50;
        private const float PressContentOpacity = 0.75f; // content dim while held; both themes

        // embedding can fail transiently (start menu open, another app mid-embed), so it is retried before reporting
        private const int MaxEmbedAttempts = 5;
        private static readonly TimeSpan EmbedRetryDelay = TimeSpan.FromMilliseconds(500);
        private int _embedAttempt;

        private AppWindow _appWindow = null!; // set in Initialize
        private IntPtr _hwnd;
        private IntPtr _taskbarHwnd; // the parent; zero while detached
        private WindowMessageMonitor? _nonActivatingMonitor; // see WinNonActivatingWindow.Apply; must stay alive in field
        private bool _isEmbedded;
        private bool _embedGaveUp;
        public bool IsEmbedded => _isEmbedded;

        // only on a window a rebuild creates (and on a follower):
        // - skips the startup animation
        // - reopens an interrupted flyout
        private bool _isRebuild;
        private bool _restoreFlyoutAfterEmbed;

        // the widget this window belongs to, with the followers and the hidden windows
        private readonly TaskbarWidgetHost _host;
        private ITaskbarWidgetContent App => _host.Content;
        public TaskbarWidgetHost Host => _host;

        // the content state this window shows (TaskbarWidgetHost.Generation); a spare of an older one is dropped
        internal int Generation { get; private set; }

        // the content of the app inside the button
        public UIElement? ContentElement { get; private set; }

        // a follower sits on another chosen taskbar (SyncFollowers); a removed one is hidden and kept for reuse, like
        // TaskbarWidgetHost.Retained (see the memory leak note at AppWindow_Closing)
        private readonly bool _isFollower;
        private IntPtr _followerTaskbarHwnd; // the taskbar a follower sits on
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
                AutomationProperties.SetName(TaskbarButton, App.Name);
                ContentElement = App.CreateContent(this);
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
                _appWindow.Move(new Windows.Graphics.PointInt32(-10000, -10000));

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
                ((FrameworkElement)this.Content).Loaded += (s, e) =>
                {
                    if (!_isEmbedded && !_embedGaveUp)
                    {
                        EmbedIntoTaskbar();
                    }
                };

                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_isEmbedded && !_embedGaveUp)
                    {
                        EmbedIntoTaskbar();
                    }
                });

                if (!_isFollower)
                {
                    _host.Lead = this;
                    _host.RaiseStateChanged();
                }

                this.Activate();
            }
            catch (Exception ex)
            {
                ShowErrorMessage(App.Name, App.GetInitFailedMessage(ex));
            }
        }


        // === showing again ===

        // the lead shows again: an exit in progress is kept from finishing, and a window that never embedded or gave
        // up embeds again; configure lets the app bring its content up to date first
        internal void ShowAgain(Action<TaskbarWidgetWindow>? configure)
        {
            CancelAnimatedClose();
            configure?.Invoke(this);
            App.OnRenderingActiveChanged(this, true);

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

        // the hidden TaskbarWidgetHost.Retained comes back as the lead (same pattern as the desktop widget of the app)
        internal void ShowRetained(Action<TaskbarWidgetWindow>? configure)
        {
            _embedAttempt = 0;
            _embedGaveUp = false;
            configure?.Invoke(this);
            App.OnRenderingActiveChanged(this, true);

            // detached on hide, so this embeds again rather than just showing
            _appWindow.Show(false);
            EmbedIntoTaskbar();
            _host.RaiseStateChanged();
        }

        private bool _isClosed = false;
        private bool _isOrphaned; // the HWND died with explorer.exe; Hide and Close must not reach this window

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
            catch { }

            // detached first, or AppWindow_Closing cancels the Close below and brings this
            // window back as TaskbarWidgetHost.Retained
            try
            {
                _appWindow.Closing -= AppWindow_Closing;
            }
            catch { }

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
            catch { }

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
            catch { }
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
                    const uint WM_SETCURSOR = 0x0020;
                    const uint WM_MOUSEMOVE = 0x0200;
                    const uint WM_MOUSELEAVE = 0x02A3;
                    const uint WM_NCDESTROY = 0x0082;

                    // explorer.exe died and took its child with it; our own destroy always sets _isClosed first
                    if (e.Message.MessageId == WM_NCDESTROY && !_isClosed)
                    {
                        _isOrphaned = true;
                        return;
                    }

                    if (e.Message.MessageId == WM_SETCURSOR || e.Message.MessageId == WM_MOUSEMOVE)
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
                    else if (e.Message.MessageId == WM_MOUSELEAVE)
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
                        catch { }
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
                App.OnLeadEmbedded(this, restoreFlyout);

                SyncFollowers();
            }
            catch (Exception ex)
            {
                RetryOrReportFailure(ex.Message);
            }
        }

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
            double scale = taskbar.Dpi / 96.0;
            int lengthPx = (int)(App.GetLengthDip() * scale);
            int innerMarginPx = (int)Math.Round((taskbar.IsCompact ? CompactInnerMarginDip : InnerMarginDip) * scale);
            int outerMarginPx = (int)Math.Round((taskbar.IsCompact ? CompactOuterMarginDip : OuterMarginDip) * scale);
            int offsetPx = ClampOffsetPx(taskbar, (int)(CurrentOffsetDip * scale), lengthPx);
            int buttonGapPx = (int)Math.Round(TaskButtonGapDip * scale);

            var (tray, taskButtons) = _trayTracker.Read(taskbar.Hwnd);

            if (App.IsBeforeTray && tray is RectInt32 trayRect)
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
                Anchor,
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

            // no room any more: fade out, then shrink to nothing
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

        private static bool HasLength(RectInt32 rect) => rect.Width > 0 && rect.Height > 0;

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
                _moveTimer.Interval = TimeSpan.FromMilliseconds(16);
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

        private void StopMoveAnimation()
        {
            _moveTimer?.Stop();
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

        // on: no dragging, the widget moves to the tray; off: back to the saved drag offset
        internal void OnBeforeTrayChanged()
        {
            this.DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;

                EndDrag();
                _trayTracker.Reset();

                if (_isEmbedded && _taskbarHwnd != IntPtr.Zero)
                {
                    App.HideAttached();
                    PositionOnTaskbar();
                }
            });
        }

        // keeps an offset along the taskbar at least TaskbarEndPaddingDip away from both of its ends; the start end
        // wins when the widget is too long to honor both
        private static int ClampOffsetPx(WinTaskbarInfo taskbar, int offsetPx, int lengthPx)
        {
            double scale = taskbar.Dpi / 96.0;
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

            App.ApplyEdgeLayout(this, taskbar);
            TaskbarButton.Padding = App.GetButtonPadding(taskbar);
        }

        // the startup slide comes in from the screen edge the taskbar is docked to
        private static Vector3 GetStartupSlideOffset(WinTaskbarInfo taskbar)
        {
            float distance = (float)(TaskbarStartupSlideDistanceDip * (taskbar.Dpi / 96.0));

            return taskbar.Edge switch
            {
                ScreenEdge.Top => new Vector3(0, -distance, 0),
                ScreenEdge.Left => new Vector3(-distance, 0, 0),
                ScreenEdge.Right => new Vector3(distance, 0, 0),
                _ => new Vector3(0, distance, 0)
            };
        }

        // retries a few times before giving up; a transient failure (start menu open, another app mid-embed, a dormant
        // Widgets host) usually clears a moment later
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
                ShowErrorMessage(App.Name, App.GetEmbedFailedMessage(MaxEmbedAttempts, reason));
            }
        }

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
                App.HideAttached();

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

        private void CloseWidgetNow()
        {
            App.HideAttached();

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
            _host.Retained = this;

            App.OnRenderingActiveChanged(this, false);
            App.OnHidden();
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
            App.SaveState(_isFollower ? null : wasOpen, _host.OffsetsDip);
        }

        // --- memory leak: TaskbarWidgetWindow never released after close ---
        // problem: WinUI 3 never releases a closed secondary Window (confirmed, still open, even with empty content):
        // https://github.com/microsoft/microsoft-ui-xaml/issues/9063
        // fix: hide instead of closing and keep the instance as TaskbarWidgetHost.Retained
        private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            // SafeDestroy is closing for real; a closed window must not land in TaskbarWidgetHost.Retained
            // for TaskbarWidgetHost.Show to reuse
            if (_isClosed) return;

            args.Cancel = true;
            CloseWidget();
        }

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

        // === taskbar tracking ===

        private bool _isTrackingTaskbar;
        private DispatcherQueueTimer? _zOrderTimer;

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
                WinTaskbarService.Instance.StartMonitoring();
            }

            // on a timer, since explorer.exe builds its taskbar island at no fixed point after a restart; the same tick
            // follows the task buttons and the tray
            _zOrderTimer = DispatcherQueue.CreateTimer();
            _zOrderTimer.Interval = TimeSpan.FromSeconds(1);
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

        private void StopTrackingTaskbar()
        {
            if (!_isTrackingTaskbar) return;
            _isTrackingTaskbar = false;

            if (!_isFollower)
            {
                WinTaskbarService.Instance.TaskbarsChanged -= OnTaskbarsChanged;
                WinTaskbarService.Instance.StopMonitoring();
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

                App.HideAttached();
                _host.Recreate(restoreFlyout: false);
                return;
            }

            App.HideAttached();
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
        internal void OnMonitorsChanged()
        {
            this.DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || !_isEmbedded || _host.Lead != this) return;

                var targetTaskbar = FindTargetTaskbar(WinTaskbarService.Instance.DiscoverNow());
                if (targetTaskbar != null && targetTaskbar.Hwnd != _taskbarHwnd)
                {
                    App.HideAttached();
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
                    App.OnRenderingActiveChanged(follower, true);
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

            App.OnRenderingActiveChanged(follower, false);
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


        // === user interaction and composition visual states ===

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

        private bool _isFlyoutActive;
        private bool _isPointerOver;
        private bool _isPressed;

        public void SetFlyoutActive(bool active)
        {
            if (_isFlyoutActive == active) return;
            _isFlyoutActive = active;
            this.DispatcherQueue.TryEnqueue(UpdateVisualState);
        }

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

        // previous engagement snapshot; the cross-state fades run only when this flips
        private bool _wasEngaged;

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

        // --- pointer: hover, press and the drag along the taskbar ---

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

        private void TaskbarButton_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var ptr = e?.GetCurrentPoint(TaskbarButton);
            if (ptr != null && !ptr.Properties.IsLeftButtonPressed) return;

            _suppressClick = false;

            // skip all drag bookkeeping while the position is locked or follows the tray; press feedback and
            // click-to-toggle stay live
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

        private void TaskbarButton_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            EndDrag();
            TaskbarButton_PointerExited(sender, e);
        }

        private void TaskbarButton_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            EndDrag();
            TaskbarButton_PointerExited(sender, e);
        }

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

        private void TaskbarButton_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressClick)
            {
                _suppressClick = false;
                return;
            }

            App.OnClick(this);
        }

        private void ShowErrorMessage(string title, string message)
        {
            MessageBoxW(_hwnd, message, title, 0x00000010); // MB_OK | MB_ICONERROR
        }
    }
}
