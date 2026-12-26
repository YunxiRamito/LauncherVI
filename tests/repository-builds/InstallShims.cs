namespace LauncherVI.Engine;

// Keep the real installer and storage paths under test without loading the UI, migrating mods or sending telemetry.
internal sealed class LauncherSettings
{
    internal LauncherSettings Stats => this;
    internal LauncherSettings Ui => this;
    internal LauncherSettings Precompile => this;
    internal Dictionary<string, InstalledBuild> Installed { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string> SeenVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> PortProfilePromptedRepos { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, Dictionary<string, string>> LaunchProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string> Compiled { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string> Unsupported { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal string SelectedRepo { get; set; } = string.Empty;
    internal string SelectedVersion { get; set; } = string.Empty;
    internal string Language => "zh-CN";
    internal string? LastLaunchedDirectory(string repo) => null;
    internal IReadOnlyDictionary<string, string> LaunchProfileFor(string repo) => new Dictionary<string, string>();
    internal string EffectivePortsDir => Path.Combine(LauncherPaths.DataDir, "ports");
    internal string RepoDirFor(string repo, string version, string build) =>
        Path.Combine(EffectivePortsDir, repo, version, build);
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
