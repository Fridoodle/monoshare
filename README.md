# MonoShare

Right-click file sharing for Windows. Pick **Share with MonoShare** on any file, and a link lands on your clipboard. Others download the file straight from your PC through a Cloudflare quick tunnel. No upload, no account, no main window.

> Windows 11 x64. Built from the sharing feature of [MonoClip](https://github.com/Fridoodle/monoclip).

## Features

- Any file type, any size. The file streams from your disk; nothing is uploaded first.
- Videos get a player and a Discord/web preview. Large or non-MP4 videos get a small preview copy made on the GPU (Media Foundation).
- Images get an image preview. Other files get a download page.
- Your IP stays hidden behind Cloudflare. Downloads resume (HTTP Range) and connections are capped.
- Windows shows a quiet progress notification. There is no permanent tray icon or background service.
- One small NativeAOT EXE, no runtime to install, no telemetry.

## Install

Download `MonoShare-<version>-setup.exe` from [Releases](https://github.com/Fridoodle/monoshare/releases) and run it. It installs for all users and adds **Share with MonoShare** to the right-click menu.

Portable instead: extract `monoshare-<version>-win-x64-portable.zip` and run `monoshare.exe` once. It asks for administrator approval once to add the menu entry. If you move the folder, run it again.

On Windows 11 the entry is under **Show more options** (or Shift+right-click).

## Usage

1. Right-click a file and pick **Share with MonoShare**.
2. A Windows notification shows progress. Choose **Cancel** to stop connecting. Choosing Share again while connecting shows the current status.
3. When **Link copied** appears, paste the link. Share the same file again to stop sharing it.

A link ends 20 minutes after its last request (never during a download) and after 24 hours at most. MonoShare keeps the tunnel ready for 30 minutes after the last share.

On first use MonoShare downloads `cloudflared` (checked by SHA256) to `%LOCALAPPDATA%\monoshare\tools`. The log is at `%LOCALAPPDATA%\monoshare\log.txt`.

## Command line

| Command | Does |
|---|---|
| `monoshare.exe` | Adds the right-click entry (one UAC prompt) |
| `monoshare.exe --share <file>` | Shares the file, or stops sharing it |
| `monoshare.exe --unregister` | Removes the right-click entry |

## Build

Needs the .NET 10 SDK, Visual Studio Build Tools (MSVC linker for NativeAOT) and, for the installer, [Inno Setup 6](https://jrsoftware.org/isinfo.php).

```powershell
.\build.ps1
```

This runs the tests, publishes `dist\monoshare\monoshare.exe`, and writes the portable ZIP and the setup EXE to `dist\`.

## License

GPL-2.0. See [LICENSE](LICENSE).
