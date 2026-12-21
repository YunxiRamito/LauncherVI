namespace LauncherVI.Engine;

// Keep the real installer and storage paths under test without loading the UI, migrating mods or sending telemetry.
internal sealed class LauncherSettings
{
    internal IReadOnlyDictionary<string, string> LaunchProfileFor(string repo) => new Dictionary<string, string>();
    internal string EffectivePortsDir => Path.Combine(LauncherPaths.DataDir, "ports");
    internal string RepoDirFor(string repo, string version, string build) =>
        Path.Combine(EffectivePortsDir, repo, version, build);
}

internal static class RepositoryExtras
{
    internal static HashSet<string>? MigrationExclusions(IReadOnlyDictionary<string, string> profile) => null;
}

internal static class LauncherWorkshopStore
{
    internal static (int MigratedCount, int SkippedCount) MigrateModsOnRepoUpgrade(InstalledBuild build, IReadOnlySet<string>? excludedIds) => (0, 0);
}

internal static class LauncherTelemetryClient
{
    internal static Task ReportRepoDeployAsync(string repo, CancellationToken cancellation) => Task.CompletedTask;
}
