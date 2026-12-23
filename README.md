# Fluent Taskbar Kit

The two surfaces [Fluent Sensors](https://github.com/cechout/fluent-sensors) puts at the Windows taskbar, as a WinUI 3
class library:

- **The flyout:** a card that slides out from under the taskbar like the Windows quick settings, with the acrylic of
  the Windows flyouts, their shadow and light dismiss. Its body can drill into pages with a back button, the way the
  quick settings open the Bluetooth or Wi-Fi page.
- **The taskbar widget:** a button of the app inside the Windows taskbar, with any content.

Both are shared by the apps that use them as a git submodule with a project reference, so a change made in one app is
pulled into the other instead of being copied.

## Use

```xml
<ProjectReference Include="..\FluentTaskbarKit\FluentTaskbarKit.csproj" />
```

## Flyout

Merge the resources into `App.xaml` for the bar buttons of a footer:

```xml
<ResourceDictionary Source="ms-appx:///FluentTaskbarKit/FlyoutResources.xaml" />
```

```csharp
var flyout = new FlyoutWindow("My App", 360, new MainView(), new MainFooter()) { Theme = ElementTheme.Default };
flyout.ShowFlyout();

var details = new FlyoutPage("Details", new DetailsView());
details.ShownChanged += shown => { /* start or stop what the page shows */ };
flyout.Navigate(details);
```

`FlyoutWindow.HideAll` closes every flyout of the app, `LastDismissedTicks` tells a tray click that closed the flyout
from one that should open it, and `BackButtonName` takes the localized name of the back button.

Without an anchor the card opens above the tray end of the bottom taskbar. An app that opens it elsewhere, sizes the
card itself or picks the material sets:

- `AnchorProvider` and `Alignment`: the taskbar, its edge and the element to open at, lined up left, centered or right
- `CardHeightRequest` and `CardHeightRange`: the card height in pixels instead of the measured content, with
  `AnimateHeight` to grow it frame by frame inside the still window, and `PlacementChanged` to follow the height cap
- `Material`, `TintColor`, `TintOpacity`, `LuminosityOpacity`: system acrylic, custom acrylic, Mica or solid
- `SlideDistanceScale`, `KeepOpenOnDeactivation`, `FollowsTransparency`, and the `Opening` and `Closing` events

## Taskbar widget

`FluentTaskbarKit.Taskbar` puts a button of the app into the Windows taskbar, the way Fluent Sensors shows its graphs
there: a child window of the taskbar that looks and animates like the taskbar buttons, can be dragged along it or sit
before the notification area, follows the taskbar to every edge, monitor and Explorer restart, and repeats itself on
further monitors.

The app implements `ITaskbarWidgetContent`: the content of each window, its length along the taskbar, the padding
around it, the placement settings, the saved drag offsets, and the hooks for a click, an embedded widget, a rebuild
and a release.

```csharp
var widget = new TaskbarWidgetHost(new MyTaskbarContent());
widget.Show();

// the content got longer or shorter
widget.Relayout();
```

`TaskbarWidgetHost.Lead` is the window on the first chosen taskbar; pass it to a `FlyoutWindow` as its anchor.
`Recreate` rebuilds the windows after a Windows theme or transparency change, `ContainsScreenPoint` and
`IsCursorOnWidget` let a flyout leave a click on the widget to its toggle. The taskbar types under it
(`WinTaskbarService`, `WinTaskbarInfo`, `WinDisplayMonitors`, `WinHotkeyService`, `WinShellStateWatcher`) are public
too.

## Requirements

- .NET 10, Windows App SDK 2.2 or newer, x86, x64 or ARM64; the app may use newer packages than the library names
- an unpackaged app works; its icon is looked up at `Assets/Icon/Icon.ico` unless `IconPath` says otherwise

## License

MIT
