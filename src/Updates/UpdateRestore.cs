using LauncherVI.Updates;

namespace LauncherVI;

internal sealed class UpdateRestore(object settings, string directory, UpdateRelease? release, VerifiedUpdatePackage? package)
{
    internal bool Current(object owner, string? staging, UpdateRelease? available, VerifiedUpdatePackage? verified) =>
        ReferenceEquals(owner, settings) && StringComparer.OrdinalIgnoreCase.Equals(directory, staging) &&
        ReferenceEquals(available, release) && ReferenceEquals(verified, package);

    internal static bool Ignore(UpdateRelease release, string? skipped, RollbackStateRecord? rollback,
        out bool clearRollback) =>
        UpdateWatchdog.ShouldSuppressAutoUpdate(rollback, release.Version, out clearRollback) ||
        string.Equals(skipped, release.Version, StringComparison.OrdinalIgnoreCase);
}
