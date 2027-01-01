using LauncherVI.Engine;

namespace LauncherVI
{
    internal sealed class LauncherText
    {
        internal string Get(string key) => key;
        internal static string NormalizeLanguage(string language) => language;
    }
}

namespace LauncherVI.Mcp
{
    internal static class McpToolHelpers
    {
        internal static bool Running { get; set; }
        internal static (bool Running, object? Processes) DetectRunningGameProcesses(LauncherSettings _) => (Running, null);
    }
}

namespace LauncherVI.Engine
{
    // Only the host services outside the three launch actions are replaced. Save and
    // cache operations run against real files under a new, isolated launcher root.
    internal sealed class AdapterLaunch;
    internal sealed class AdapterPreload;
    internal static class GithubApi { internal static bool IsValidRepo(string? repo) => repo?.Contains('/') == true; }
    internal static class LauncherLog { internal static void Write(string category, string message) { } }
    internal static class LauncherIntegrity { internal static bool IsLow => false; }
    internal static class LauncherScan { internal const string GameExeName = "game_scarlett_master.exe"; }
    internal static class LauncherJob { internal static void KillTree(System.Diagnostics.Process process) => throw new NotSupportedException(); }
    internal static class LauncherArchive
    {
        internal const int MaxEntries = 60000;
        internal const long MaxExpandedBytes = 24L * 1024 * 1024 * 1024;
        internal static Task ExtractAsync(string file, string destination, object? _, CancellationToken ct) => throw new NotSupportedException();
    }
    internal static partial class LauncherPrecompile
    {
        internal static void LogOldCacheHint(LauncherSettings _) { }
        internal static CacheCleanupPlan OldCacheCleanupPlan(LauncherSettings settings) =>
            LauncherDataCleanup.Scan(LauncherPaths.DefaultPortsDir, settings.Installed.ToDictionary(
                pair => PortFolder(pair.Key), pair => (IReadOnlyCollection<string>)[pair.Value.Version]));
    }
    internal sealed record GpuAdapter(string Vendor, int DedicatedMemoryMiB, string Architecture);
    internal sealed class PortLaunchProfile { internal object? FindOption(string key) => null; }
    internal static class LauncherGpuInventory { internal static GpuAdapter[] Detect() => []; }
    internal static class LauncherLaunch
    {
        internal static LauncherLocalRepository.LocalLaunchPassThrough BuildLocalPassThrough(LaunchParamsSettings settings) =>
            new() { Res = settings.Res, Fps = settings.Fps, ExtraArgs = settings.ExtraArgs };
    }
    internal enum LauncherProxyMode { Disabled, Custom }
    internal enum LauncherNetworkScope { Download }
    internal sealed class LauncherConnectionRuntime
    {
        internal static LauncherConnectionRuntime Settings { get; } = new();
        internal (LauncherProxyMode, Uri?) ProxyFor(LauncherNetworkScope scope) => (LauncherProxyMode.Disabled, null);
    }
}
