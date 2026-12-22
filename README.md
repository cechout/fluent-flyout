# Fluent Flyout

The tray flyout of [Fluent Sensors](https://github.com/cechout/fluent-sensors) as a WinUI 3 class library: a card
that slides out from under the taskbar like the Windows quick settings, with the acrylic of the Windows flyouts, their
shadow and light dismiss. Its body can drill into pages with a back button, the way the quick settings open the
Bluetooth or Wi-Fi page.

It is shared by the apps that use it as a git submodule with a project reference, so a change made in one app is
pulled into the other instead of being copied.

## Use

```xml
<ProjectReference Include="..\FluentFlyout\FluentFlyout.csproj" />
```

Merge the resources into `App.xaml` for the bar buttons of a footer:

```xml
<ResourceDictionary Source="ms-appx:///FluentFlyout/FlyoutResources.xaml" />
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

## Requirements

- .NET 10, Windows App SDK 2.2 or newer, x86, x64 or ARM64; the app may use newer packages than the library names
- an unpackaged app works; its icon is looked up at `Assets/Icon/Icon.ico` unless `IconPath` says otherwise

## License

MIT
