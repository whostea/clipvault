# ClipVault

Unlimited clipboard history for Windows, on **Win+V**.

The built-in clipboard history keeps 25 items, forgets them on reboot, drops images over 4 MB and loses text
after a few pictures. ClipVault replaces it: every text, image and file list you copy is kept on disk in
SQLite, forever, and the list loads page by page as you scroll, so ten thousand items open as fast as ten.

<p>
  <img src="docs/screenshot-dark.png" width="380" alt="ClipVault, dark theme">
  <img src="docs/screenshot-light.png" width="380" alt="ClipVault, light theme">
</p>

## Install

Download `ClipVaultSetup.exe` from the [latest release](https://github.com/whostea/clipvault/releases/latest) and run it.
It installs for the current user (no admin rights), starts with Windows and takes over Win+V right away.
Needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).

ClipVault updates itself: it checks GitHub every few hours, downloads the new version in the background and
restarts quietly when you are not using it. If a new version ever fails to start, the previous one is put back
automatically. Tray menu → *Check for updates* does it right now.

## Use

| Key | |
|---|---|
| **Win+V** | open or close the history at the text cursor |
| type | search everything (any language, case-insensitive) |
| ↑ ↓, PgUp PgDn | move |
| **Enter** / click | paste into the window you were in |
| **Ctrl+P** | pin to the top |
| **Shift+Del** | delete |
| **Esc** / click outside | close |

The tray icon has *Pause capture*, *Start with Windows*, *Check for updates* and *Open data folder*.

## What it keeps

- **Text**: plain Unicode text, any size.
- **Images**: stored as PNG files, including transparency. When a program copies a picture *and* text at once
  (browsers do), both are kept.
- **Files**: the list of paths copied in Explorer.

Rich formatting (HTML/RTF) is not stored: pasting from history gives plain text.

Programs that mark what they copy as private (password managers, private browser windows) are respected, the
same way the built-in history does.

## Where the data is

`%LOCALAPPDATA%\ClipVault`: `history.db` (SQLite), `images\`, `log.txt`. Uninstalling asks whether to delete it.
Nothing ever leaves your computer except the update check against GitHub.

## Build

```powershell
.\build.ps1
```

Produces `dist\ClipVault.exe` (single file), `dist\ClipVault.exe.gz` (what the updater downloads) and
`dist\ClipVaultSetup.exe` (installer with the app inside). The version is in `Directory.Build.props`.
A release is a GitHub release tagged `vX.Y.Z` with all three files attached.

Checks without touching your clipboard or history:

```powershell
dist\ClipVault.exe --selftest report.txt     # image decoders, store, search
dist\ClipVault.exe --updatetest report.txt   # downloads the latest release into a temp copy
$env:CLIPVAULT_DATA = "$env:TEMP\cv-demo"; dist\ClipVault.exe --demo; dist\ClipVault.exe --shot shot.png dark
```

## How it works

| File | |
|---|---|
| `Program.cs` | entry point, tray, capture loop with retries, paste, quiet self-update |
| `Capture.cs` | reads the clipboard with plain Win32 (no OLE), decodes DIB/DIBV5 keeping alpha |
| `Hooks.cs` | Win+V, Esc and click-outside hooks on their own thread, so Windows never drops them |
| `Store.cs` | SQLite history (Windows' own `winsqlite3.dll`), deduplicated by content hash |
| `Popup.cs` | the window: Windows 11 look, system accent and theme, animations synced to the display |
| `Updater.cs` | GitHub releases, parallel ranged download, checksum, swap and rollback |
| `setup/` | the installer |

## License

MIT
