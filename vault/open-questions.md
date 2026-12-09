---
description: Unresolved design risks for monoshare. Settle each one with the user, then move the answer to decisions.
---
# Open questions

Move a question to [[decisions]] once the user settles it, and delete it here.

1. *(Settled 2026-12-08: classic verb now, top-level later. See [[decisions]].)*
2. **Cloudflare is a relay, not true p2p.** Bytes still leave the sharer's PC, but they pass through Cloudflare's edge. Quick tunnels have no uptime guarantee and are rate limited (see the MonoClip README). Check Cloudflare's current terms for serving multi-GB non-web files before promising "all sizes".
3. *(Settled 2026-12-08. See [[decisions]].)*
4. *(Settled 2026-12-08. See [[decisions]].)*
5. *(Settled 2026-12-08. See [[decisions]].)*
6. **Notification.** Default for now: a Shell_NotifyIcon balloon whose icon is removed when the balloon hides. See [[decisions]]. The user has not confirmed it. Real toasts need an AppUserModelID.
7. **Folders and multi-select.** Default for now: folders are refused, and each file of a multi-selection gets its own share. The user has not confirmed this. Should a folder be zipped on the fly?
8. *(Settled 2026-12-08. See [[decisions]].)*
9. **ILCompiler advisory.** SDK 10.0.401 pulls `Microsoft.DotNet.ILCompiler` 10.0.12, which has advisory GHSA-p3jp-9v83-76w9 (warning NU1903, allowed in the csproj). Update the SDK when a fixed version ships.
10. *(Settled 2026-12-09. See [[decisions]].)*
