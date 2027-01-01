# Launcher VI InfoHost

Launcher VI and Dafeiyu-Go share the same author's WinUI notification window. Its source lives in `Shared/` so Launcher VI builds independently.

`LauncherVI.InfoHost.csproj` builds the helper as a self-contained WinUI process. It stays a separate process on purpose — it owns its own `Application` instance (WinUI allows one per process), so a crash or a hang in the notice window cannot take the launcher's UI with it.

The main project does **not** copy the helper's whole output under `info-host/` any more. Of its 506 published files, 498 are byte-identical to the launcher's own self-contained payload (.NET runtime, Windows App SDK, Windows SDK projection); shipping both copies cost 210 MB. `tools/Sync-InfoHostPayload.ps1` therefore publishes the helper and copies only its own 8 files (`LauncherVI.InfoHost.*`, `App.xbf`, `Markdig.dll`) next to `LauncherVI.exe`, so the helper and the launcher share one runtime payload. Any same-named file that differs byte-for-byte fails the build: two Windows App SDK builds in one directory is the classic source of random UI-thread crashes. `LauncherInfoWindowClient` sends one bounded UTF-8 JSON message through a random, current-user-only named pipe for each notification. The helper displays the message using the source `InfoWindow` animation and closes automatically; the client serializes notifications and terminates an active helper when Launcher VI exits.

## Notification behavior

The named pipe accepts one UTF-8 JSON line with `Command = "Notice"`. A normal notice shows its title and plain text, stays above other windows without activation, and writes `visible` to redirected stdout once it has appeared. A tap dismisses it. Hovering pauses the eight-second countdown. The parent can dismiss a visible notice by posting the registered message `LauncherVI.InfoHost.Dismiss.v1` to the helper window.

`SoundOnly` plays a preview or a full-screen mention without creating a window. Release builds accept only `message` for previews. Debug builds also allow `scout` and `track1` through `track10`. An omitted sound is silent. The volume defaults to 50 on a scale of 0 to 100. The helper decodes the embedded MP3 in memory with Windows MediaPlayer.

`--star-scout-report` reads progress frames from stdin. Only a frame with `done` and `ok` both true can play the requested completion sound. An incomplete stream closes quietly. `--result-only` waits for the completion frame before showing the window. A frame with `silentClose` set dismisses it without showing a result. The silent `--star-scout-demo` is available in Debug builds only.

`--cloud-save-backup` reads silent progress updates from stdin. The progress bar and MB counter show the transferred bytes. The gold loading ring keeps spinning while the launcher waits for the server receipt, even when the bar is full. A standalone success shows a gold cloud and a single gold sweep. A failed result shows only an X. The launcher can also use `--result-only` for a queued result or a failure before upload.

When the same game session produces both notifications, the launcher shows the backup first. After the server confirms the upload, a progress frame with `switchToScout` set to true changes the same window to Star Scout without an intervening backup result. If the backup fails, the launcher shows the failure before Star Scout. A successful Star Scout report triggers one purple sweep and follows the user's sound preference. Both progress views have a pulsing outline and a shimmer confined to the filled part of the bar. Reduced motion and high contrast disable these effects and the completion sweep.

## Embedded audio

`EmbedSounds.ps1` adds and verifies native RCDATA in the intermediate apphost before the SDK copies it to build or publish output. ID 301 is the original message MP3. IDs 302–311 are the ten stereo scout clips in playlist-track order, encoded at 44.1 kHz and 128 kbps with a fixed −9 dB gain and a 350 ms quarter-sine fade-in applied to the original WAV segments before encoding. The default player volume is 50% for all categories. Ordinary notices keep the original MP3 and use its media clock to skip the silent lead-in and start the slide near the first tone. Each successful scout sound picks a group with weights 95, 4 and 1, then samples uniformly within tracks 1–5, 6–8 or 9–10 respectively. No loose audio files are required at runtime.
