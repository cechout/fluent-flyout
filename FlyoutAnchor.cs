using System;
using Windows.Graphics;


namespace FluentTaskbarKit
{
    // the screen edge a taskbar sits on; the card slides out from behind it
    public enum FlyoutEdge { Bottom, Top, Left, Right }

    // where the card lines up with its anchor along the taskbar; on a vertical taskbar Left is the top end and Right
    // the bottom end
    public enum FlyoutAlignment { Left, Center, Right }

    // the material behind the card while Windows transparency is on; Solid and, with transparency off, Custom
    // Acrylic fill the card with the tint color, the others with the flat flyout surfaces
    public enum FlyoutMaterial { SystemAcrylic, CustomAcrylic, Mica, Solid }

    // what the flyout opens at, in screen px:
    // - the taskbar window it sits behind, its rect and the edge it is on
    // - the target it lines up with along the taskbar (a tray icon, a widget on the taskbar)
    // - the scale of that monitor
    public readonly record struct FlyoutAnchor(IntPtr TaskbarHwnd, RectInt32 Taskbar, FlyoutEdge Edge, RectInt32 Target, double Scale);
}
