---
description: What monoshare v0.1.0 does today, how it was verified, and what is not built or not checked yet.
---
# Status (2026-12-08, v0.1.0)

## Built
- `src/Monoshare`: one NativeAOT EXE. Running it with no arguments registers the Explorer verb **Share with monoshare** for all users (HKLM, one UAC prompt). `--unregister` removes the verb.
- Share flow: the link (`https://<random>.trycloudflare.com/<token>`) is copied to the clipboard and a balloon notification appears. The link stays online while it is used: it ends 20 min after the last request, never during a download, and after 24 h at most. Sharing the same file again stops it.
- Pages by kind:
  - video: player, thumbnail `og:image`, `og:video`. A small MP4 is embedded as is; anything else gets the Media Foundation embed copy.
  - image: `og:image` is the image itself, or the shell thumbnail for HEIC, BMP, TIFF and images over 8 MB.
  - other: a download page.
- Diagnostics: `%LOCALAPPDATA%\monoshare\log.txt` records tunnel probes and share errors. It is overwritten at every start.
- cloudflared is pinned with SHA256 and downloaded to `%LOCALAPPDATA%\monoshare\tools`. MonoClip's existing copy is reused when present.

## Verified
- Unit tests (`tests/Monoshare.Tests`) pass. `--video <file>` runs probe, thumbnail and embed copy on a real file.
  - MP4, 19 s: 1.3 s on the GPU, with sound.
  - MKV, 90 s: 5 s on the GPU, with sound.
- Live run of the AOT EXE through a real tunnel, with MP4, PNG and ZIP:
  - the link reached the clipboard;
  - a PNG and a ZIP shared at the same time ran together, and the second share reused the tunnel in 2 s;
  - the ZIP page has no media tags and serves the file as an `attachment`; the PNG is `inline` and is its own `og:image`;
  - the page, the file range, the preview and the embed all answered through Cloudflare;
  - a re-share stopped the link (404) and both processes exited;
  - the original file was untouched.

## Not checked or not built
- The look of the balloon notification on screen, and how Discord renders the embed.
- Folder sharing, a top-level Windows 11 menu entry, and code signing.
- The setup EXE was built but never run: install, the Program Files verb and uninstall are untested.
- Fresh quick tunnels often answer HTTP 530 at first. The 3-attempt retry usually recovers, but one run failed all 3 attempts after many tunnels were opened in a row.
