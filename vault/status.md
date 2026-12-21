---
description: What monoshare v0.3.2 does today, how it was verified, and what is not built or not checked yet.
---
# Status (2026-12-21, v0.3.2)

## Built
- `src/Monoshare`: one NativeAOT EXE. Running it with no arguments registers the Explorer verb **Share with monoshare** for all users (HKLM, one UAC prompt). `--unregister` removes the verb.
- Share flow: the link (`https://<random>.trycloudflare.com/<token>`) is copied to the clipboard and a native Windows notification appears. The link stays online while it is used: it ends 20 min after the last request, never during a download, and after 24 h at most. Sharing the same file again stops a live link. While connecting, it shows progress. Use the Cancel button in the progress notification. Windows controls banner visibility.
- Pages by kind:
  - video: player, thumbnail `og:image`, `og:video`. A small MP4 is embedded as is; anything else gets the Media Foundation embed copy.
  - image: `og:image` is the image itself, or the shell thumbnail for HEIC, BMP, TIFF and images over 8 MB.
  - audio: cover `og:image`, `<audio>` player, and an `og:video` still-picture MP4 (cover or dark frame plus 128 kbps AAC) when the song fits the budget.
  - other: a download page. PDF, HTML, SVG and text files also get a View button (`?view`) that opens them in the browser.
- Diagnostics: `%LOCALAPPDATA%\monoshare\log.txt` records tunnel probes and share errors. It is overwritten at every start.
- cloudflared is pinned with SHA256 and downloaded to `%LOCALAPPDATA%\monoshare\tools`. MonoClip's existing copy is reused when present.

## Verified
- Unit tests (`tests/Monoshare.Tests`) pass. `--video <file>` runs probe, thumbnail and embed copy on a real file. `--audio <file>` does the same for the still-picture audio embed.
  - MP3, 3:28, with cover: 1.6 s, 4.6 MB. WAV, 6 s, no cover: dark frame, 0.3 s.
  - Live MP3 share through a tunnel: page tags, `audio/mpeg` file, and the embed played and seeked in a browser with the cover as the frame.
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
- The View button (`?view`) is unit-tested only: no live tunnel run or browser check of PDF and sandboxed HTML yet.
- Native notification button activation and how Discord renders the embed (including the audio still-picture embed).
- Folder sharing, a top-level Windows 11 menu entry, and code signing.
- The setup EXE was built but never run: install, the Program Files verb and uninstall are untested.
- Link time (2026-12-09): a fresh tunnel takes ~8-10 s (5 s for Cloudflare to assign the host, 1 s to register, 2.5 s settle, probe). monoshare now keeps its tunnel 30 min after the last share like MonoClip, so a share within that window gets its link in ~0.5 s (live-checked). Live-checked: a warm-tunnel share of a 21 MB MKV copied the link in 0.5 s, and the page GET waited ~7 s for the embed copy, then carried `og:video`. On 2026-12-21 a registered tunnel took about a minute to recover from HTTP 530. The probe now allows 80 s per attempt. A separate live test fetched a synthetic page. An isolated run with clipboard writes stubbed verified the cold-start, repeated Share, link-ready and stop popup sequence. A Windows reboot was not tested.
- Fresh quick tunnels often answer HTTP 530 at first. The 3-attempt retry usually recovers, but one run failed all 3 attempts after many tunnels were opened in a row.
