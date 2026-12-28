// Exercise the real startup gate, mutex and activation pipe without touching an installation.
namespace LauncherVI.Updates
{
    internal static class UpdateWatchdog
    {
        internal static string TryGetCurrentInstallDirectory() =>
            Environment.GetCommandLineArgs().Contains("--launchervi-health-v1")
                ? throw new Exception("The health probe must not wait on its parent's installation lock")
                : "test";
        internal static bool WaitForInstallLockRelease(string path, TimeSpan timeout, out bool waited)
        {
            waited = Environment.GetCommandLineArgs().Contains("--wait-for-update");
            if (!waited) return true;
            Console.WriteLine("WAIT");
            return Console.ReadLine() == "release";
        }
        internal sealed record Pending(bool RecoveryRequired, string NewVersion);
        internal static Pending? TryReadPendingUpdate(string path) =>
            Environment.GetCommandLineArgs().Contains("--interrupted") ? new(true, "2.0.0.0") :
            Environment.GetCommandLineArgs().Contains("--committed") ? new(false, "2.0.0.0") : null;
        internal static void CleanupReplacedArtifacts(string path)
        {
            if (TryReadPendingUpdate(path)?.RecoveryRequired == true)
                throw new Exception("Never clean up before recovery");
        }
    }

    internal static class UpdateHelperLauncher
    {
        internal static bool TryLaunchPendingRollbackSync(string path, string reason)
        {
            if (path != "test" || reason != "interrupted-update") throw new Exception("Wrong recovery request");
            Console.WriteLine("RECOVER");
            return !Environment.GetCommandLineArgs().Contains("--helper-failed");
        }
    }
}

namespace LauncherVI.Engine
{
    internal static class LauncherLog
    {
        internal static void Write(string category, string message) { }
        internal static void Warn(string category, string message) { }
        internal static void Error(string category, string message) { }
    }
}
