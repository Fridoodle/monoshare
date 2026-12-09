# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project
monoshare is a fully background Windows file sharer. The user right-clicks a file and picks Share. A notification appears, the link is copied to the clipboard, and others download the file straight from the sharer's PC through a Cloudflare quick tunnel. Videos, images and audio get Discord and web previews. Other files get a download page. The look is MonoClip's monochrome style, and the app must stay ultra lightweight. It is a stripped-down fork of MonoClip's sharing feature. Full spec: `vault/spec.md`.

## Knowledge vault (read before working)
`vault/` holds the project memory as plain markdown, and Obsidian opens the same files. The repo root is the Obsidian vault, and `.obsidian/app.json` hides code folders.
- At the start of a task, read `vault/_index.md`, then only the notes the task needs. Do not read the whole vault.
- At the end of a task, update the notes the task changed. Log each decision in `vault/decisions.md` as one dated line. When the user settles an item in `vault/open-questions.md`, move it to decisions.
- New topic: create one short note with a `description:` frontmatter line, and add one line for it to `_index.md`.
- The vault holds decisions, design and status. Do not copy into it what the code or git already shows.
- Auto-memory holds only user preferences. Project facts go in the vault.
- Settled items in `vault/decisions.md` are final. Do not reopen them unless the user asks.

## Working style (required in this project)
- **Ponytail** (full level): make the smallest complete change.
- **Caveman** voice: keep chat replies terse. Code, commits and vault notes stay in normal prose.
- Both load through the user's SessionStart hooks. If they did not load, invoke the Skill tool with `ponytail:ponytail` and `caveman:caveman`.
- **New sessions:** at the end of every finished task, remind the user in one line to start a new session for the next unrelated task. The vault carries the context, so a fresh session is cheaper than a long one. If a new message is unrelated to the current task, recommend a new session before you start.

## Subagents: pick model and effort every time
The user authorizes Claude to set `model` and `effort` on every Agent call in this project. Pick the cheapest tier that can do the job:

| Work | Agent type | model | effort |
|---|---|---|---|
| Locate code, grep, map files, read MonoClip source | `Explore` / `caveman:cavecrew-investigator` | haiku | low |
| Mechanical 1-2 file edit, rename, boilerplate port | `caveman:cavecrew-builder` | haiku | low |
| Normal feature work, tests, diff review | `general-purpose` / `caveman:cavecrew-reviewer` | sonnet | medium |
| Hard design, native interop (COM shell extension, Media Foundation, Win32), HTTP server security, concurrency bugs | `Plan` / `general-purpose` | opus | high |
| Only when opus failed or the problem spans the whole architecture | `general-purpose` | fable | high |

- Price per MTok in/out: haiku $0.10/$0.50, sonnet $2/$10, opus $4/$20, fable $8/$40.
- `subagent_type: "fork"` ignores both `model` and `effort`. Do not fork for cheap work.
- Do not spawn an agent for a handful of tool calls. Do those inline.

## MonoClip source
Port code from `C:\Users\Fritz\Projects\MonoClip-publish`, reading it at `origin/main` with `git -C C:\Users\Fritz\Projects\MonoClip-publish show origin/main:<path>`. That local checkout is behind and has uncommitted edits, so do not pull or check out there. The other MonoClip folders on disk are stale. The port and drop list is in `vault/monoclip-reuse.md`.

## Commands
- SDK: `%LOCALAPPDATA%\MonoClipBuild\dotnet\dotnet.exe` (fall back to `dotnet`). Target: .NET 10, `net10.0-windows`, win-x64, NativeAOT.
- Build and package: `.\build.ps1` runs the tests, publishes the NativeAOT EXE to `dist/monoshare/`, and zips `dist/monoshare-<version>-win-x64-portable.zip`. NativeAOT needs the MSVC linker (VS Build Tools); build.ps1 puts vswhere on PATH.
- Tests: `dotnet run --project tests/Monoshare.Tests`. Add `-- --video <file>` to run probe, thumbnail and embed copy on a real video.
- Live check: run `dist\monoshare\monoshare.exe --share <file>` in the background. Read the link with `Get-Clipboard`, curl it, then run the same command again to stop it.

## Architecture (settled 2026-12-08; see vault/decisions.md)
- The Explorer context-menu verb starts `monoshare.exe --share "<path>"`. It is a classic verb under HKLM, because Windows 11's November 2026 menu ignores HKCU verbs. Running the EXE without arguments writes it after one UAC prompt. A top-level entry comes later.
- One resident process (hidden message-only window, no tray icon) owns the share server and the tunnel. Later invocations hand their path to it over WM_COPYDATA. Sharing the same file again stops it. When nothing is shared, the process keeps its tunnel warm for 30 min, then exits (10 s when no tunnel is open).
- The local HTTP server on 127.0.0.1 streams the file from disk with Range support and a connection cap. A cloudflared quick tunnel exposes it, and the tunnel is reused between shares.
- The page depends on file kind: video gets an OG player (plus a small Media Foundation MP4 copy for Discord when the original is too large), an image gets `og:image`, audio gets an `<audio>` player plus a still-picture MP4 as `og:video` (Discord ignores `og:audio`), and anything else gets a download page.
- The link is copied to the clipboard and a notification is shown.

Remaining open items are in `vault/open-questions.md`.
