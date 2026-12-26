namespace LauncherVI.Engine;

// Keep Settings normalization offline and prevent background work in the real store.
internal sealed class AdapterLaunch { }
internal sealed class AdapterPreload { }
internal static class GithubApi { internal static bool IsValidRepo(string? repo) => repo?.Contains('/') == true; }
internal static class LauncherLog { internal static void Write(string category, string message) { } }
internal static class LauncherIntegrity { internal static bool IsLow => false; }
internal static class LauncherScan { internal const string GameExeName = "game.exe"; }
internal static class LauncherText { internal static string NormalizeLanguage(string language) => language; }
internal static class LauncherLocalRepository
{
    internal const string Id = "@local";
    internal static string[] NormalizeArguments(string[] args) => args;
}
internal static partial class LauncherPrecompile
{
    internal static void LogOldCacheHint(LauncherSettings settings) { }
}
internal static class LauncherSaves
{
    internal static string ResolveSavesDir(LauncherSettings settings) => settings.Saves.Dir;
}
internal enum LauncherProxyMode { Disabled, Custom }
internal enum LauncherNetworkScope { Download }
internal sealed class LauncherConnectionRuntime
{
    internal static LauncherConnectionRuntime Settings { get; } = new();
    internal (LauncherProxyMode Mode, Uri? Address) ProxyFor(LauncherNetworkScope scope) =>
        (LauncherProxyMode.Disabled, null);
}
