# Launcher VI InfoHost

This module vendors Dafeiyu-Go's WinUI information window for Launcher VI.

Source repository: `G:/DeepSeek DSH/DSH Works/Project/Dafeiyu-Go/Dafeiyu-Go-DeepSeek-Harness-Click-To-Run`

Source revision: `19ba427d17575aa2465adf3e6619d49cba07694f`, with the source working-tree changes present on November 28, 2026. The copied files are kept under `Shared/` so Launcher VI builds do not depend on the sibling checkout.

`LauncherVI.InfoHost.csproj` builds the helper as a self-contained WinUI process. It stays a separate process on purpose — it owns its own `Application` instance (WinUI allows one per process), so a crash or a hang in the notice window cannot take the launcher's UI with it.

The main project does **not** copy the helper's whole output under `info-host/` any more. Of its 506 published files, 498 are byte-identical to the launcher's own self-contained payload (.NET runtime, Windows App SDK, Windows SDK projection); shipping both copies cost 210 MB. `tools/Sync-InfoHostPayload.ps1` therefore publishes the helper and copies only its own 8 files (`LauncherVI.InfoHost.*`, `App.xbf`, `Markdig.dll`) next to `LauncherVI.exe`, so the helper and the launcher share one runtime payload. Any same-named file that differs byte-for-byte fails the build: two Windows App SDK builds in one directory is the classic source of random UI-thread crashes. `LauncherInfoWindowClient` sends one bounded UTF-8 JSON message through a random, current-user-only named pipe for each notification. The helper displays the message using the source `InfoWindow` animation and closes automatically; the client serializes notifications and terminates an active helper when Launcher VI exits.

The current protocol accepts display-only `Notice` messages. It does not carry commands, remote URLs, credentials, or update instructions. Notifications are muted and auto-dismiss after the normal information-window interval.
