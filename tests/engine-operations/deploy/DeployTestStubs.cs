using System.Text.Json.Nodes;

namespace LauncherVI.Engine;

// Keep downloads offline. Each case seeds a local archive of the declared size.
internal static class LauncherHttpAccess
{
    internal static HttpClient Client => throw new InvalidOperationException("Unexpected network request");
}

internal static class LauncherLog
{
    internal static void WriteGameOutput(string area, string line) => Write(area, line);
    internal static void FlushGameOutput() { }
    internal static void Write(string category, string message) => Console.WriteLine($"[{category}] {message}");
}

internal sealed class LauncherCatalog { }
internal static class LauncherClones
{
    internal static AdapterClone? ParseDeclared(JsonNode? node) => null;
}

internal static class LauncherPrecompile
{
    internal static void LogOldCacheHint(LauncherSettings settings) { }
    internal static string PortCacheDir(LauncherSettings settings, string repo) => throw new NotSupportedException();
}

internal static class LauncherLocalRepository
{
    internal const string Id = "local";
    internal static string[] NormalizeArguments(string[] args) => args;
}

internal static class LauncherScan { internal const string GameExeName = "game.exe"; }
internal static class LauncherText { internal static string NormalizeLanguage(string language) => language; }
internal enum LauncherProxyMode { Disabled, Custom }
internal enum LauncherNetworkScope { Download }
internal sealed class LauncherConnectionRuntime
{
    internal static LauncherConnectionRuntime Settings { get; } = new();
    internal (LauncherProxyMode Mode, Uri? Address) ProxyFor(LauncherNetworkScope scope) =>
        (LauncherProxyMode.Disabled, null);
}
