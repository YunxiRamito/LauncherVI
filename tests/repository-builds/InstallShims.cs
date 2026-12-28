namespace LauncherVI.Engine;

internal static class LauncherRuntime
{
    internal static LauncherSettings Settings { get; set; } = new();
    internal static LauncherUpdateCoordinator UpdateCoordinator { get; } = new();
}

internal sealed class UpdateSettings
{
    internal int MaxConcurrency => 2;
    internal static int NormalizeMaxConcurrency(int value) => value;
}

internal sealed class LauncherSettings
{
    internal UpdateSettings Updates { get; } = new();
    internal LauncherSettings Stats => this;
    internal LauncherSettings Ui => this;
    internal string Language => "zh-CN";
    internal string? LastLaunchedDirectory(string repo) => null;
    internal IReadOnlyDictionary<string, string> LaunchProfileFor(string repo) => new Dictionary<string, string>();
    internal string EffectivePortsDir { get; set; } = Path.Combine(LauncherPaths.DataDir, "ports");
    internal string RepoDirFor(string repo, string version, string build) =>
        Path.Combine(EffectivePortsDir, LauncherPaths.RepoSegment(repo), LauncherPaths.SafeSegment(version),
            LauncherPaths.SafeSegment(build));
}

internal static class RepositoryExtras
{
    internal const string ChosenKey = "chosen";
    internal static HashSet<string> ParseIdList(string? value) => [];
    internal static HashSet<string>? MigrationExclusions(IReadOnlyDictionary<string, string> profile) => null;
}

internal sealed record ModMigrationSummary(int MigratedCount, int SkippedCount,
    IReadOnlyList<string> MigratedModNames, IReadOnlyList<string> Warnings);

internal static class LauncherWorkshopStore
{
    internal static ModMigrationSummary MigrateDefaultMods(InstalledBuild build, string? lastUsed,
        IReadOnlySet<string>? excludedIds, IReadOnlySet<string>? chosen) => new(0, 0, [], []);
}

internal static class LauncherTelemetryClient
{
    internal static Task ReportRepoDeployAsync(string repo, CancellationToken cancellation) => Task.CompletedTask;
}
