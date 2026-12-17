# Minecraft loading theme

The Minecraft theme uses the application's WebView2 renderer to play a muted loading video on repeat. The independent native audio player loops the background music. Loading updates and video loops do not restart either player. The launcher intro still uses the existing native video player, with its original audio.

Use a launcher build containing `gameLaunchLoopVideo` and `gameVariant: "minecraft"` support. Released version 0.5.2.1 and earlier cannot import this theme.

The Minecraft loading HUD is horizontally centered near the bottom of the picture. Its bottom edge sits 14.5% above the video boundary. The fill and moving segment stay inset on all four sides. A known percentage shows an inset white fill inside a straight white outline, with `(42%) Loading information...` above it. An unknown percentage shows a moving white segment and the information without an invented percentage. The HUD uses the package's `media/fonts/minecraft-ae.woff2` and falls back to system fonts. Its width and text scale with the video bounds and the existing loading scale setting.

## Prepare and package local media

Supply your own media and pack these files alongside the manifest in a ZIP archive with the `.vitheme` extension. Use forward slashes for paths.

```text
theme.json
media/launcher-intro.mp4
media/loading-loop.mp4
media/loading-music.m4a
media/fonts/minecraft-ae.woff2
sounds/selected.wav
sounds/select.wav
sounds/back.wav
sounds/toggle.wav
sounds/progress.wav
```

Use WOFF2 with the full Unicode character map so dynamic status messages and filenames can display correctly. Keep the font in `optionalFiles`. The renderer comes from the launcher. Do not include HTML or scripts in a theme.

The root manifest includes:

```json
{
  "schemaVersion": 1,
  "id": "minecraft-loading",
  "displayName": "Minecraft",
  "gameVariant": "minecraft",
  "danmakuAccent": "#77B854",
  "loadingTextLayout": "VI",
  "frameDurationMilliseconds": 42,
  "launcherIntroVideo": "media/launcher-intro.mp4",
  "gameLaunchLoopVideo": "media/loading-loop.mp4",
  "gameLaunchAudioTracks": ["media/loading-music.m4a"],
  "launcherIntroFrames": [],
  "gameLaunchIntroFrames": [],
  "gameLaunchLoopFrames": [],
  "optionalFiles": ["media/fonts/minecraft-ae.woff2"],
  "buttonSounds": [
    { "profileId": "minecraft", "profileLabel": "Minecraft", "id": "selected", "label": "selected", "file": "sounds/selected.wav" },
    { "profileId": "minecraft", "profileLabel": "Minecraft", "id": "select", "label": "select", "file": "sounds/select.wav" },
    { "profileId": "minecraft", "profileLabel": "Minecraft", "id": "back", "label": "back", "file": "sounds/back.wav" },
    { "profileId": "minecraft", "profileLabel": "Minecraft", "id": "toggle", "label": "toggle", "file": "sounds/toggle.wav" },
    { "profileId": "minecraft", "profileLabel": "Minecraft", "id": "progress", "label": "progress", "file": "sounds/progress.wav" }
  ]
}
```

`loadingTextLayout: "VI"` preserves the host's existing caption protocol; `gameVariant: "minecraft"` selects the Minecraft HUD and font. Other variants continue using their existing HUDs. A theme with a loading video can omit its launcher intro; a loading video takes priority over game scene and frame lists.

Import the resulting `.vitheme` through Settings → Appearance → Theme pack, select Minecraft, and use the existing intro and loading preview buttons. Choose Minecraft separately in the button sound selector. Confirm, selection and progress play the same click at full, one-third and one-quarter volume. Back plays the lever switching off at pitch 0.5. Toggle plays the lever switching on at pitch 0.6.

## Focused checks

```powershell
dotnet run --project tests/themepack-store/ThemePackStoreChecks.csproj -c Release -- --loading-video
node --test tests/theme-player/video-renderer.test.mjs tests/theme-player/minecraft-loading.test.mjs
```

Native playback verification must use isolated data and WebView profile directories on the project drive. Verify a video loop while the music continues, known and unknown progress, hidden/restored video, and closing/reopening without a leftover player. The existing reduced-motion and high-contrast modes retain their text loading fallback.

The media and font are distributed separately from the launcher.
