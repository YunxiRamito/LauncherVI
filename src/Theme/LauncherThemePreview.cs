namespace LauncherVI;

// Optional local covers captured from the same layered scenes as the player.
// Never show another version's scene when a catalog entry changes.
internal static class LauncherThemePreview
{
    private const string Prefix = "LauncherVI.ThemePreview.";
    private static readonly System.Reflection.Assembly Assembly = typeof(LauncherThemePreview).Assembly;
    internal static Stream? Open(string id, string version) =>
        Assembly.GetManifestResourceStream(Prefix + id + "." + version + ".jpg");
}
