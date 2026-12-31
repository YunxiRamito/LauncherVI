namespace LauncherVI.Engine;

internal static class LauncherRuntime
{
    internal static LauncherSettings Settings { get; set; } = new();
    internal static LauncherUpdateCoordinator UpdateCoordinator { get; } = new(() => Settings.Updates.MaxConcurrency);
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
    internal Dictionary<string, string> Preferences { get; } = [];
    internal IReadOnlyDictionary<string, string> LaunchProfileFor(string repo) => Preferences;
    internal string GameDir => "";
    internal FixturePort? Port { get; set; }
    internal FixturePort? FindInstalled(string repo) => Port;
    internal sealed record FixturePort(string Version, string PortDir, string Exe, string Source);
    internal string EffectivePortsDir { get; set; } = Path.Combine(LauncherPaths.DataDir, "ports");
    internal string RepoDirFor(string repo, string version, string build) =>
        Path.Combine(EffectivePortsDir, LauncherPaths.RepoSegment(repo), LauncherPaths.SafeSegment(version),
            LauncherPaths.SafeSegment(build));
}

internal static class RepositoryExtras
{
    internal static string ChoiceScope(string version, string build) => version + ":" + build;
    internal static IReadOnlyDictionary<string, string> ChoicesFor(IReadOnlyDictionary<string, string> profile, string scope) => profile;
    internal const string PreviousBuildKey = "extra.previousBuild";
    internal static bool RemoveOldEnabled(IReadOnlyDictionary<string, string> profile) => profile.GetValueOrDefault("removeOld") == "1";
    internal const string ChosenKey = "chosen";
    internal static HashSet<string> ParseIdList(string? value) => [];
    internal static HashSet<string>? MigrationExclusions(IReadOnlyDictionary<string, string> profile) => null;
}

internal sealed record ModMigrationSummary(int MigratedCount, int SkippedCount,
    IReadOnlyList<string> MigratedModNames, IReadOnlyList<string> Warnings);

internal static class LauncherTelemetryClient
{
    internal static Task ReportRepoDeployAsync(string repo, CancellationToken cancellation) => Task.CompletedTask;
}
