---
description: Product spec for monoshare, a right-click file sharer forked from MonoClip's sharing feature.
---
# monoshare spec

A stripped-down fork of MonoClip that keeps only file sharing and improves it. Source of the requirements: the user, 2026-12-08.

## Flow
1. The user right-clicks any file in Explorer and picks **Share**.
2. monoshare works in the background. No window opens.
3. A small notification says the link is ready.
4. The link is on the clipboard, ready to paste into Discord.
5. Others download the file straight from the sharer's PC through a Cloudflare link.

## Requirements
- Entry point is the right-click menu only. No main window, no settings-first UX.
- Any file type and any file size. MonoClip's 1 GB cap and its MP4 remux step do not apply.
- Downloads are served from the sharer's PC through a Cloudflare quick tunnel. The sharer's IP stays hidden.
- The number of concurrent file transfers is limited to 6 (see decisions, 2026-12-08).
- Videos and images get a Discord and web preview (Open Graph tags, player or image).
- Every other file type gets a simple page with a download button.
- Same look as MonoClip: monochrome black and white, dark, calm.
- Ultra lightweight: small download and low RAM.

## Out of scope unless the user asks
Accounts, cloud upload, telemetry, Electron or WebView, an editor, a clip recorder.
