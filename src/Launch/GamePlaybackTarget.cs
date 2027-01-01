using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class GamePlaybackTarget
{
    // A script host, intermediary, old PID or another repository is never a playback target.
    internal static int? VerifiedGamePid((Plugins.GameProcessEvent Session, System.Diagnostics.Process Process)? target, ModTargetBuild build)
    {
        if (target is not { } game) return null;
        var (session, process) = game;
        if (session.ProcessId <= 0 ||
            !session.RepositoryId.Equals(build.Repo, StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            if (process.HasExited || process.Id != session.ProcessId ||
                !LauncherPortRegistry.KnownProcessNames.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase) ||
                !LauncherPaths.TryResolveFileInside(build.Directory, build.FileName, out var actual) ||
                !LauncherWorkshopRegistry.SameNormalizedPath(session.Executable, actual) ||
                !LauncherWorkshopRegistry.SameNormalizedPath(process.MainModule?.FileName, actual))
                return null;
            return process.Id;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
