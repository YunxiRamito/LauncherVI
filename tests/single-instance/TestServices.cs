// Use the real startup gate, named mutex, activation pipe and Win32 notice.
// Replace the installer, localization and settings so no user data is touched.
namespace LauncherVI.Updates
{
    internal static class UpdateWatchdog
    {
        internal static string TryGetCurrentInstallDirectory() =>
            Environment.GetCommandLineArgs().Contains("--launchervi-health-v1")
                ? throw new Exception("The health probe must not wait on its parent's installation lock")
                : "test";
        internal static bool WaitForInstallLockRelease(string path, TimeSpan timeout)
        {
            if (!Environment.GetCommandLineArgs().Contains("--wait-for-update")) return true;
            Console.WriteLine("WAIT");
            return Console.ReadLine() == "release";
        }
        internal static void CleanupReplacedArtifacts(string path) { }
    }
}

namespace LauncherVI.Engine
{
    internal static class LauncherLog
    {
        internal static void Write(string category, string message) { }
        internal static void Warn(string category, string message) { }
    }

    internal static class LauncherRuntime
    {
        internal static class Settings
        {
            internal static class Ui
            {
                internal const string Language = "en";
            }
        }
    }

    internal sealed class LauncherText
    {
        internal LauncherText(System.Globalization.CultureInfo culture, string language) { }
        internal string Get(string key) => "Launcher VI check " + Environment.GetEnvironmentVariable("VI_CHECK_ID");
    }
}
