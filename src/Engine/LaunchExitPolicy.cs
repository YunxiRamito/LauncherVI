namespace LauncherVI.Engine;

internal static class LaunchExitPolicy
{
    // A process can spend a long time preparing its first window. Otherwise use
    // the existing two-second grace period, including for custom executables.
    internal static bool IsStartupFailure(int exitCode, double? seconds, bool exitedBeforeWindow,
        bool forced, bool? enteredWorld) =>
        !forced && enteredWorld != true && exitCode != 0 && exitCode != unchecked((int)0xC000013A)
        && (exitedBeforeWindow || seconds is >= 0 and <= 2);
}
