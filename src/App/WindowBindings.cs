using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record GameDirectoryAccess(Func<string> GameExePath, Func<string?, bool> SelectGameDirectory)
{
    internal bool GameReady() => GameExePath().Length > 0;
}

internal sealed record RepositoryAccess(PublishedSnapshot<RepositoryCatalog> Catalog, LaunchCatalog Launch,
    Func<CancellationToken, Task<RepositoryCatalog>> FetchCatalog,
    Func<LauncherCatalog> Local, Func<string?, LauncherAdapter?> AdapterFor,
    Func<LauncherSettings, string, InstalledBuild, LauncherAdapter?, InstalledPort> RegisterInstalledPort,
    Action<InstalledPort> SaveAdoption, LauncherRepositoryRegistration Registration)
{
    internal RepositoryCatalog? Current { get => Catalog.Current; set => Catalog.Current = value; }
    internal RepositoryCatalog? Read() => Current;
    internal void Publish(RepositoryCatalog? value) => Current = value;
}

internal sealed record LaunchSettingsWrites(
    Func<LauncherSettings, string, string, string, bool> MarkPipelineWarmed,
    Func<LauncherSettings, string, string, bool, bool> SetPrecompileUnsupported,
    Func<bool> TryRecordLaunch,
    Action<string, string> RecordLaunchedDirectory,
    Func<CustomRepositoryBaseline, string, string, string?, string[], bool, Dictionary<string, string>, bool> SaveCustomRepository,
    Func<string, Action<Dictionary<string, string>>, bool> EditExtras);

internal sealed record ScoutSettingsWrites(
    Func<ScoutChoiceSave> RetryScoutWithdrawal,
    Func<bool, bool, long, ScoutChoiceSave> CommitScoutChoice,
    Func<TelemetrySettings, Action<TelemetrySettings>, bool> EditScoutSync,
    Func<bool, string, bool, CancellationToken, Task<bool>> UpdateConsent,
    Func<HardwareTelemetryPayload> Hardware,
    Func<HardwareTelemetryPayload, CancellationToken, Task<bool>> ReportHardware);

internal sealed record UpdateSettingsWrites(Func<string, bool> SetMode, Func<bool, string, bool> SetSource,
    Func<string, bool> SkipVersion);

internal sealed record ProtocolListener(bool NotificationProbe,
    Func<Func<LauncherProtocolRequest, bool>, CancellationToken, Task> RunAsync);

internal sealed record DashboardSource(Func<LauncherDashboardCardOptions> Read,
    Func<string, int, CancellationToken, Task<LauncherDashboardCardsSnapshot>> FetchAsync);
