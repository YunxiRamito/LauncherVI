namespace LauncherVI;

internal enum VisualRelease { None, Game, Tray }

internal static class HiddenVisualPolicy
{
    // A minimized taskbar window can still report AppWindow.IsVisible. A running game
    // takes precedence over the tray's full collection and working-set trim.
    internal static VisualRelease Select(bool gameRunning, bool minimized, bool inTray) =>
        gameRunning && (minimized || inTray) ? VisualRelease.Game :
        inTray ? VisualRelease.Tray : VisualRelease.None;

    // A custom video may have no poster. When the shell is visible again it needs
    // one frame, even if the game still owns playback and keeps the wallpaper paused.
    internal static bool NeedsRenderer(bool visible, bool gameRunning, bool hasPoster) =>
        visible && (!gameRunning || !hasPoster);
}
