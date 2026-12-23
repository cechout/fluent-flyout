using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Dispatching;


namespace FluentTaskbarKit.Taskbar
{
    // the taskbar widget of an app:
    // the lead window on the first chosen taskbar, a follower on each other one, and the windows kept hidden for reuse;
    // the app gives the content and the settings (ITaskbarWidgetContent) and drives it through Show, Close, Recreate and
    // the change methods below; one per app, created and used on the ui thread
    public sealed class TaskbarWidgetHost
    {
        // === fields ===

        private readonly DispatcherQueue _dispatcher;
        private bool _isRecreating;

        // drag offsets from the taskbar start, one per screen edge, so the widget is where it was left
        // when the taskbar comes back; shared by every widget window, on every monitor
        internal readonly Dictionary<ScreenEdge, int> OffsetsDip = new();
        private bool _areOffsetsLoaded;

        // the lead, hidden after a close and shown again by the next Show
        internal TaskbarWidgetWindow? Retained;

        // the windows on the other chosen taskbars, and the removed ones kept hidden for reuse
        internal readonly List<TaskbarWidgetWindow> Followers = new();
        internal readonly List<TaskbarWidgetWindow> SpareFollowers = new();

        // windows explorer.exe took with it; never closed or finalized (TaskbarWidgetWindow.SafeDestroy)
        internal readonly List<TaskbarWidgetWindow> Orphaned = new();

        // counts the content states; ITaskbarWidgetContent.OnReleased starts a new one
        internal int Generation;


        // === constructor ===

        public TaskbarWidgetHost(ITaskbarWidgetContent content)
        {
            Content = content;
            _dispatcher = DispatcherQueue.GetForCurrentThread();
        }


        // === public api ===

        public ITaskbarWidgetContent Content { get; }

        // the window on the first chosen taskbar while the widget is open, null while it is closed
        public TaskbarWidgetWindow? Lead { get; internal set; }

        // the widget opened, closed or gave up embedding
        public event Action? StateChanged;

        // the windows on the taskbars right now: the lead first, then the followers
        public IEnumerable<TaskbarWidgetWindow> ShownWindows => Followers.Prepend(Lead).OfType<TaskbarWidgetWindow>();

        // every window that still exists, the hidden ones included
        public IEnumerable<TaskbarWidgetWindow> Windows =>
            Followers.Prepend(Lead).Concat(SpareFollowers).Append(Retained).OfType<TaskbarWidgetWindow>();

        // shows the widget, reusing the hidden lead if there is one; configure runs on a reused window first, so the
        // app brings its content up to date (a new window takes the content CreateContent gives it)
        public void Show(Action<TaskbarWidgetWindow>? configure = null)
        {
            if (Lead != null)
            {
                Lead.ShowAgain(configure);
                return;
            }

            if (Retained != null)
            {
                var window = Retained;
                Retained = null;
                Lead = window;
                window.ShowRetained(configure);
                return;
            }

            _ = new TaskbarWidgetWindow(this, isRebuild: false, restoreFlyout: false);
        }

        // hides widget and attached flyout and detaches from the taskbar; the windows are kept
        public void Close() => Lead?.CloseWidget();

        // destroys and rebuilds the widget, on an OS theme or transparency change and when explorer.exe rebuilt the
        // taskbar; tells the new window whether to bring an open flyout back
        public void Recreate(bool restoreFlyout)
        {
            if (_isRecreating) return;
            if (Lead == null && Retained == null) return;
            _isRecreating = true;

            try
            {
                var live = Lead;

                // the followers are rebuilt by the new lead once it is embedded
                DestroyFollowers();

                // the content state is kept, so the app refreshes it for a change mid-rebuild (an accent change)
                if (live != null) Content.OnRebuilding();

                if (live != null)
                {
                    Lead = null;
                    live.SafeDestroy(releaseContent: false);
                }

                // a hidden widget is dropped, not rebuilt; the next Show builds a fresh one
                if (Retained != null)
                {
                    var old = Retained;
                    Retained = null;
                    old.SafeDestroy(releaseContent: true);
                }

                if (live == null) return;

                // one dispatcher hop, so the Close above drains before the replacement window is built
                var queue = DispatcherQueue.GetForCurrentThread() ?? _dispatcher;
                if (queue == null || !queue.TryEnqueue(() => _ = new TaskbarWidgetWindow(this, isRebuild: true, restoreFlyout)))
                {
                    _ = new TaskbarWidgetWindow(this, isRebuild: true, restoreFlyout);
                }
            }
            finally
            {
                _isRecreating = false;
            }
        }

        // the content length changed: every embedded window is placed again
        public void Relayout()
        {
            foreach (var window in ShownWindows.ToList())
            {
                if (window.IsEmbedded && window.TaskbarHwnd != IntPtr.Zero) window.PositionOnTaskbar();
            }
        }

        // ITaskbarWidgetContent.IsBeforeTray changed
        public void OnBeforeTrayChanged()
        {
            foreach (var window in Windows.ToList())
            {
                window.OnBeforeTrayChanged();
            }
        }

        // ITaskbarWidgetContent.MonitorKeys changed: a new first taskbar rebuilds the lead there, otherwise only the
        // followers change
        public void OnMonitorsChanged() => Lead?.OnMonitorsChanged();

        // whether the point lies on any widget window; a flyout leaves such a click to the widget toggle
        public bool ContainsScreenPoint(int x, int y) => ShownWindows.Any(w => w.ContainsScreenPoint(x, y));

        // the same for the cursor
        public bool IsCursorOnWidget() =>
            NativeMethods.GetCursorPos(out var cursorPos) && ContainsScreenPoint(cursorPos.X, cursorPos.Y);

        // the taskbars of the chosen monitors of this widget
        public List<WinTaskbarInfo> ResolveTargetTaskbars(IReadOnlyList<WinTaskbarInfo> taskbars) =>
            ResolveTargetTaskbars(taskbars, Content.MonitorKeys);

        // the taskbars of the chosen monitors, the main one first (WinTaskbarService finds Shell_TrayWnd first); the main
        // taskbar alone without a choice, or when the choice matches no taskbar (a monitor unplugged, the taskbar only
        // on the main display)
        public static List<WinTaskbarInfo> ResolveTargetTaskbars(IReadOnlyList<WinTaskbarInfo> taskbars, IReadOnlyList<string>? chosen)
        {
            var result = new List<WinTaskbarInfo>();

            if (chosen != null && chosen.Count > 0)
            {
                var keys = new Dictionary<IntPtr, string>();
                foreach (var monitor in WinDisplayMonitors.GetAll())
                {
                    keys.TryAdd(monitor.Handle, monitor.Key);
                }

                foreach (var taskbar in taskbars)
                {
                    if (keys.TryGetValue(taskbar.Monitor, out var key) && chosen.Contains(key, StringComparer.OrdinalIgnoreCase))
                    {
                        result.Add(taskbar);
                    }
                }
            }

            if (result.Count == 0 && taskbars.Count > 0)
            {
                result.Add(taskbars[0]);
            }

            return result;
        }


        // === internal ===

        internal void RaiseStateChanged() => StateChanged?.Invoke();

        // the drag offsets of the app, read once
        internal void LoadOffsets()
        {
            if (_areOffsetsLoaded) return;
            _areOffsetsLoaded = true;

            foreach (var pair in Content.LoadOffsets())
            {
                OffsetsDip[pair.Key] = pair.Value;
            }
        }

        // no window shows the content state any more
        internal void Release()
        {
            Generation++;
            Content.OnReleased();
        }

        // destroys every follower, for a rebuild where every window is replaced
        internal void DestroyFollowers()
        {
            foreach (var follower in Followers.Concat(SpareFollowers).ToList())
            {
                follower.SafeDestroy(releaseContent: false);
            }

            Followers.Clear();
            SpareFollowers.Clear();
        }
    }
}
