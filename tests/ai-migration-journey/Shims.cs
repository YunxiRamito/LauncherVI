using LauncherVI.Engine;

namespace LauncherVI.Mcp
{
    internal static class McpToolHelpers
    {
        internal static (bool Running, object? Processes) DetectRunningGameProcesses(LauncherSettings settings) => (false, null);
    }
}

namespace LauncherVI
{
    internal static class LauncherPluginHost
    {
        internal static string UserPluginRoot() => Path.Combine(LauncherPaths.DataDir, "plugins");
    }
}
