using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class WelcomeTheme
{
    internal static bool WasUsed(LauncherAppearanceSettings appearance, int installed) =>
        installed != 0 || !string.IsNullOrEmpty(appearance.ActiveThemePackId) ||
        appearance.UseLauncherIntro || appearance.UseGameLoadingScreen ||
        appearance.LoadingStatusBarScalePercent != 100 ||
        new LauncherThemeInstallRecords(Path.Combine(LauncherPaths.CacheDir, "theme-packs", "installed.json")).ReadAll().Count != 0;
}
