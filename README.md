# DeskSplit

A small Windows 11 app that shows your virtual desktops side by side and lets you spread your open windows across them.

- **Drag** a window onto another desktop, or onto **New desktop**
- **Split by app** gives each app its own desktop
- **Merge into one** brings everything back to the first desktop
- **Undo** reverses the last move, split, merge or closed desktop
- **Layouts** saves which desktop each app is on and brings it back in one click
- Rename, close and switch desktops from the same window

## Shortcuts

| Keys | Action |
|---|---|
| Alt+Shift+1 to 9 | Send the window you're using to that desktop |
| Alt+Shift+D | Open DeskSplit |

The shortcuts work while DeskSplit is open or minimized. Closing the window quits it completely: nothing stays in the background.

## Saved layouts

Put your windows where you want them, then choose **Layouts > Save current layout**. Picking it later moves your open apps back, restores the desktop names and closes leftover empty desktops. Apps that aren't in the layout stay where they are, and apps that aren't open are not started.

Layouts are stored only on your PC, in `%APPDATA%\DeskSplit\layouts.json`.

## Build

No SDK needed. It uses the C# compiler that ships with Windows:

```powershell
powershell -ExecutionPolicy Bypass -File src\build.ps1
```

This creates `DeskSplit.exe` in the main folder.

## Compatibility

Tested on Windows 11 25H2 (build 26200). Windows has no public API for moving other apps' windows between desktops, so DeskSplit uses internal shell interfaces that a Windows update can change.

## Credits

The internal interface definitions come from [MScholtes/VirtualDesktop](https://github.com/MScholtes/VirtualDesktop) (MIT). See [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
