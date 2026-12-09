# PerMonitorDesktops

Independent virtual desktops **per monitor** for Windows 10/11. Switch the desktop on one screen without touching the others.


## Features

- **Per-monitor desktops.** `Alt+Left` / `Alt+Right` switch desktops on the monitor under your mouse. Every other monitor stays put.
- **Desktops grow as you need them.** Each monitor always has exactly one empty desktop at the end. Open an app on it (or drag a window onto it) and a new empty one appears to its right; desktops that become empty disappear.
- **Clean overview.** `Alt+Q` opens one overlay per monitor showing *only that monitor's* desktops. Each window appears exactly once. Click a window or desktop to go there, drag a window onto any desktop card (including on another monitor) to move it, or drag a desktop card to reorder that monitor's desktops.
- **Notifications take you there.** When an app brings back a window that's on another desktop (e.g. you click its notification), that monitor switches to the window's desktop instead of the window jumping to you. Toggle in the tray menu.
- **Move the focused window.** `Alt+Shift+Left` / `Alt+Shift+Right` send the focused window to the neighbouring desktop and follow it.
- **Survives sleep and monitor dropouts.** Monitors are identified by hardware ID, not by position. When displays disconnect or reconnect (sleep, screen power-off, DisplayPort monitors dropping out, docking), the app freezes, waits for the displays to settle, then puts every window back on the monitor and desktop it came from.
- **Crash-safe.** State is saved to disk continuously. If the app is killed, restarting it re-adopts any hidden windows. *Exit* and *Show all windows* from the tray always bring everything back.
- **Starts with Windows** (toggle in the tray menu).
- Portable, no installer, no admin rights, no telemetry.

## Install

1. Download `PerMonitorDesktops.exe` from the [latest release](../../releases/latest).
   It needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). Windows will offer to install it on first launch if it's missing.
2. Put it somewhere permanent (e.g. `%LOCALAPPDATA%\Programs\PerMonitorDesktops\`) and run it.
   On first run it registers itself to start with Windows.

To uninstall: tray icon → *Exit*, untick *Start with Windows* first (or delete the `PerMonitorDesktops` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`), then delete the exe and `%LOCALAPPDATA%\PerMonitorDesktops`.

## Settings

Tray menu: wrap-around, follow windows opened by notifications, switch indicator, start with Windows.

Everything else lives in `%LOCALAPPDATA%\PerMonitorDesktops\settings.json` (restart the app after editing):

```json
{
  "WrapAround": false,
  "ShowSwitchIndicator": true,
  "TargetMonitor": "cursor",
  "FollowActivatedWindows": true,
  "Hotkeys": {
    "PreviousDesktop": "Alt+Left",
    "NextDesktop": "Alt+Right",
    "Overview": "Alt+Q",
    "MoveWindowToPreviousDesktop": "Alt+Shift+Left",
    "MoveWindowToNextDesktop": "Alt+Shift+Right",
    "GoToDesktop1": "Ctrl+Alt+1"
  }
}
```

- `TargetMonitor`: `"cursor"` (monitor under the mouse) or `"focus"` (monitor of the focused window).
- Hotkeys use modifiers `Alt`, `Ctrl`, `Shift`, `Win` plus a [key name](https://learn.microsoft.com/dotnet/api/system.windows.forms.keys) (`Left`, `Q`, `F5`, `1`…). Set a hotkey to `""` to disable it. `GoToDesktop1`…`GoToDesktop9` are optional.

## How it works

Windows' built-in virtual desktops are global across all monitors, so this app doesn't use them. Instead, each window is assigned to a *(monitor, desktop)* slot:

- Windows that are visible always belong to the current desktop of the monitor they're on.
- Switching away from a desktop records each window's exact position, state (normal / maximized / minimized, snapped size) and stacking order, then hides it. Switching back restores all of that.
- A snapshot of window positions is kept while the monitor layout is stable. When the layout changes, reassignment stops until the displays have settled for a few seconds, then windows are moved back from the snapshot. A monitor that stays missing for 90 seconds (e.g. you undocked) has its windows moved to the primary monitor, and they all go back to their own monitor and desktop when it's plugged in again. If no physical monitor is attached at all (lid closed, asleep), the virtual display Windows substitutes is ignored.

Logs: `%LOCALAPPDATA%\PerMonitorDesktops\log.txt`.

## Limitations

- Windows running **as administrator** can't be hidden by a normal app (Windows security). They stay visible on every desktop. Run PerMonitorDesktops as admin if you need to manage them.
- `Alt+Left` / `Alt+Right` override "Back/Forward" in browsers. Change the hotkeys if that bothers you.
- Hidden windows disappear from the taskbar and Alt+Tab (that's the point), but they're still running.
- Previews: apps that stop rendering while covered (Chromium/Electron) may show their icon instead of a preview.

## Building

```powershell
dotnet build src/PerMonitorDesktops -c Release
# single-file exe:
dotnet publish src/PerMonitorDesktops -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

## License

[MIT](LICENSE)
