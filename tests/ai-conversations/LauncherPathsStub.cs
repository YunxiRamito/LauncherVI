namespace LauncherVI.Engine;

// Settings is linked for the real service mode. Tests must never read launcher settings.
internal static class LauncherPaths
{
    internal static string DataDir => throw new InvalidOperationException("Supply an isolated test directory.");
}
