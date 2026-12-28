using System.Net.Http;

namespace LauncherVI.Engine
{
    internal static class LauncherRuntime
    {
        internal static LauncherPortOperation PortOperation { get; } = new();
        internal static class Settings
        {
            internal static class Updates
            {
                internal static readonly Dictionary<string, string> SkippedModVersions = new(StringComparer.OrdinalIgnoreCase);
            }
        }

        internal static void Save() { }
    }

    internal static class LauncherLog
    {
        internal static void Write(string area, string message) { }
    }

    internal static class LauncherIntegrity
    {
        internal static bool IsLow => false;
    }

    internal static class LauncherHttpAccess
    {
        internal static readonly HttpClient Client = new();
    }
}

namespace LauncherVI
{
    internal static class LauncherPluginHost
    {
        internal static string UserPluginRoot() =>
            Path.Combine(Engine.LauncherPaths.DataDir, "plugins");
    }
}
