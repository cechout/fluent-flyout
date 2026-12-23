using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;


namespace FluentTaskbarKit.Taskbar
{
    // what an app puts into its taskbar widget, and what the widget asks of it:
    // - the content of every widget window, its length along the taskbar and the button padding around it
    // - the placement settings and the saved drag offsets
    // - the hooks of the window lifetime
    // every member is called on the ui thread
    public interface ITaskbarWidgetContent
    {
        // === content ===

        // the name of the button for screen readers, also the caption of an error message
        string Name { get; }

        // the content of one widget window; called once per window, so the lead, every follower and every rebuild
        // gets its own element
        UIElement CreateContent(TaskbarWidgetWindow window);

        // the length along the taskbar in DIP; asked again by every placement, TaskbarWidgetHost.Relayout after a change
        double GetLengthDip();

        // around the content, in DIP, on the given taskbar
        Thickness GetButtonPadding(WinTaskbarInfo taskbar);

        // a window lands on a taskbar or its taskbar moved: the content turns to the edge
        void ApplyEdgeLayout(TaskbarWidgetWindow window, WinTaskbarInfo taskbar);


        // === placement settings ===

        // right before the notification area instead of the drag offset; no dragging then
        bool IsBeforeTray { get; }

        // no dragging; a click still toggles
        bool IsPositionLocked { get; }

        // the chosen monitors (WinDisplayMonitor.Key), the main taskbar for null or empty
        IReadOnlyList<string>? MonitorKeys { get; }

        // the drag offsets in DIP from the taskbar start, one per edge; an edge left out takes the default
        IReadOnlyDictionary<ScreenEdge, int> LoadOffsets();

        // whether the widget is open (null from a follower, which saves its offsets only) and every drag offset
        void SaveState(bool? wasOpen, IReadOnlyDictionary<ScreenEdge, int> offsetsDip);


        // === lifetime ===

        // a click on the widget, not the end of a drag
        void OnClick(TaskbarWidgetWindow window);

        // the lead sits on its taskbar; restoreFlyout after a rebuild that interrupted an open flyout
        void OnLeadEmbedded(TaskbarWidgetWindow lead, bool restoreFlyout);

        // a window is shown again or put away; the content can stop drawing while it is hidden
        void OnRenderingActiveChanged(TaskbarWidgetWindow window, bool active);

        // the widget was closed; its windows are hidden and kept
        void OnHidden();

        // the windows are rebuilt (TaskbarWidgetHost.Recreate) and the content state is kept for the new ones
        void OnRebuilding();

        // no window shows the content state any more; the next CreateContent starts from scratch
        void OnReleased();

        // what hangs off the widget (its flyout) goes, before the widget moves or closes
        void HideAttached();

        // the text of the error message when the window could not be built, or not embedded after every attempt
        string GetInitFailedMessage(Exception ex);
        string GetEmbedFailedMessage(int attempts, string reason);
    }
}
