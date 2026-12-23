# Fluent Taskbar Kit Development Guidelines

A WinUI 3 class library: the tray flyout and the taskbar widget of Fluent Sensors, shared with the other apps that use
them. Each consumes it as a git submodule with a project reference, so this repository is usually edited from inside
one of them.

- The look and every metric come from the Fluent Sensors taskbar flyout and taskbar widget, measured there against
  the Windows flyouts and taskbar buttons.
  A change here reaches every app that uses it: check it in each before pushing.
- Keep it a shell. Content, settings and app state stay in the apps; the library takes values (`Theme`,
  `BackButtonName`, `IconPath`) instead of reading app settings.
- Native WinUI styles only; `SubtleBarButtonStyle` in `FlyoutResources.xaml` is the one own style.
- Everything is English. Text files are LF, `.editorconfig` and `.gitattributes` apply.
- Comments follow the style of the apps: plain `//` lines, lowercase fragments without a closing period, no XML doc
  comments, sections as `// === name ===`, and the tags `// --- workaround: ---`, `// --- memory leak: ---`,
  `// --- revisit: ---` for what they name.

## Build

```powershell
dotnet build FluentTaskbarKit.csproj -c Release -p:Platform=x64
```

The output path carries no runtime identifier, so the NoBuild publish of an app finds the dll.
