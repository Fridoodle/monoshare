---
description: Where MonoClip's source lives and which of its files monoshare ports, adapts or drops.
---
# MonoClip reuse map

## Where the source is
- The real repo is `C:\Users\Fritz\Projects\MonoClip-publish` (GitHub `Fridoodle/monoclip`), version 1.4.0 on `origin/main`.
- That checkout is behind `origin/main` and has uncommitted edits. Read files with `git -C C:\Users\Fritz\Projects\MonoClip-publish show origin/main:<path>`. Do not pull or check out there.
- `C:\Users\Fritz\Projects\MonoClip` and `C:\Users\Fritz\Documents\monoclip\monoclip` are stale (0.1.x) and have no sharing code. Ignore them.
- Stack: C# .NET 10, WinForms, `net10.0-windows`, x64, no NuGet dependencies. SDK: `%LOCALAPPDATA%\MonoClipBuild\dotnet\dotnet.exe` (fall back to `dotnet`).
- License: GPL-2.0-or-later. Ported code carries that license.

## Port and adapt
| MonoClip path | What it does | Change for monoshare |
|---|---|---|
| `src/MonoClip.Core/ClipShareServer.cs` | HTTP on 127.0.0.1, Range requests, connection slots, idle timeout | Serve any file from disk with a MIME type by extension, no copy |
| `src/MonoClip.Core/SharePage.cs` | OG player page HTML | Add an image variant and a plain download variant |
| `src/MonoClip.Core/SharePolicy.cs` | Link lifetime, `MaxConnections = 6`, token, Discord embed budget | Drop `MaxShareMegabytes` and `CheckShareable`'s size cap |
| `src/MonoClip.Core/Mp4Info.cs`, `Mp4FastStart.cs` | Read MP4 duration and size, move moov atom | Keep for video previews |
| `src/MonoClip.Windows/Share/CloudflaredTunnel.cs` | Download cloudflared, check SHA256, start quick tunnel, kill-on-close job | Keep as is. Change the folder under `%LOCALAPPDATA%` |
| `src/MonoClip.Windows/Share/ClipShare.cs` | Share orchestration: reuse tunnel for 30 min, probe until reachable, 3 retries, upload estimate | Make it generic over file kind (video, image, other) |
| `src/MonoClip.Windows/Share/ClipThumbnail.cs` | Windows shell thumbnail to JPEG | Use for image and video `og:image` |
| `src/MonoClip.Windows/Share/ClipEmbedCopy.cs`, `Mf.cs` | Media Foundation GPU transcode to a small MP4 for Discord | Videos only |
| `src/MonoClip.Windows/Share/ClipRemux.cs` | MKV to MP4 remux | Only if non-MP4 videos need an embed |
| `src/MonoClip.Windows/UI/WindowChrome.cs`, `MonoMenuColors.cs`, `SoundEffects.cs`, `TrayAppContext.MakeIcon` | Dark chrome, menu colors, synthesized sounds, monochrome tray icon | Art style source |
| `src/MonoClip.Windows/WindowsIntegration.cs` | HKCU registry helpers | Extend for the context-menu verb |
| `src/MonoClip.Launcher/Program.cs` | ~1 MB NativeAOT starter EXE | Model for a light entry point |
| `build.ps1`, `tools/package-portable.py` | Test, publish, portable ZIP | Copy the shape. Remove the OBS steps |

## Drop
`Capture/*`, the OBS runtime (`RuntimeContent.props`, `tools/prepare-runtime.py`), hotkeys and raw input, `SettingsForm`, `ShareEditorForm`, `ClipPlayer`, `TrimBar`, `Screenshots`, audio devices, `MonoClip.GameFixture`.

## Test pattern to inherit
Tests are plain console projects run with `dotnet run --project tests/<Name>`, not xUnit. Native or live tests are built EXEs with mode flags. MonoClip uses `--share-live` for a real Cloudflare tunnel.
