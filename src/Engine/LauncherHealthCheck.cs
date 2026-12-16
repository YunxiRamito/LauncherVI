using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace LauncherVI.Engine;

internal enum LauncherHealthLevel
{
    Pass,
    Warning,
    Error,
    Unknown,
}

internal sealed record LauncherHealthItem(string Area, LauncherHealthLevel Level, string Code);

internal static class LauncherHealthAreas
{
    internal const string Environment = "environment";
    internal const string Game = "game";
    internal const string Port = "port";
    internal const string Contract = "contract";
    internal const string Dependencies = "dependencies";
    internal const string Storage = "storage";

    internal static readonly string[] All =
    [
        Environment, Game, Port, Contract, Dependencies, Storage,
    ];
}

internal static class LauncherHealthCodes
{
    internal const string EnvironmentReady = "environment.ready";
    internal const string EnvironmentUnsupportedOs = "environment.unsupported_os";
    internal const string EnvironmentIntegrityLow = "environment.integrity_low";
    internal const string EnvironmentIntegrityUnknown = "environment.integrity_unknown";

    internal const string GameNotConfigured = "game.not_configured";
    internal const string GameDirMissing = "game.dir_missing";
    internal const string GameUnreadable = "game.unreadable";
    internal const string GameExeMissing = "game.exe_missing";
    internal const string GameNestedDirectory = "game.nested_directory";
    internal const string GameAmbiguousDirectory = "game.ambiguous_directory";
    internal const string GameReparsePoint = "game.reparse_point";
    internal const string GameArchivesMissing = "game.archives_missing";
    internal const string GameArchivesElsewhere = "game.archives_elsewhere";
    internal const string GameReady = "game.ready";

    internal const string PortNotInstalled = "port.not_installed";
    internal const string PortDirMissing = "port.dir_missing";
    internal const string PortReparsePoint = "port.reparse_point";
    internal const string PortExeMissing = "port.exe_missing";
    internal const string PortExeInvalid = "port.exe_invalid";
    internal const string PortBuildRecordMissing = "port.build_record_missing";
    internal const string PortIntegrityUnknown = "port.integrity_unknown";
    internal const string PortExeChanged = "port.exe_changed";
    internal const string PortUnreadable = "port.unreadable";
    internal const string PortReady = "port.ready";

    internal const string ContractInstalledMissing = "contract.installed_missing";
    internal const string ContractCatalogUnavailable = "contract.catalog_unavailable";
    internal const string ContractRepositoryMissing = "contract.repository_missing";
    internal const string ContractVersionMissing = "contract.version_missing";
    internal const string ContractInstalledRecordMissing = "contract.installed_record_missing";
    internal const string ContractBuildMismatch = "contract.build_mismatch";
    internal const string ContractInvalidExtras = "contract.invalid_extras";
    internal const string ContractMissingLaunch = "contract.missing_launch";
    internal const string ContractSnapshotReady = "contract.snapshot_ready";
    internal const string ContractReady = "contract.ready";
    internal const string ContractUnreadable = "contract.unreadable";

    internal const string DependenciesNotChecked = "dependencies.not_checked";
    internal const string DependenciesUnreadable = "dependencies.unreadable";
    internal const string DependenciesContractUnavailable = "dependencies.contract_unavailable";
    internal const string DependenciesTitleDllsMissing = "dependencies.title_dlls_missing";
    internal const string DependenciesRequiredTargetInvalid = "dependencies.required_target_invalid";
    internal const string DependenciesRequiredMissing = "dependencies.required_missing";
    internal const string DependenciesRequiredIntegrity = "dependencies.required_integrity";
    internal const string DependenciesReady = "dependencies.ready";

    internal const string StorageDiskUnknown = "storage.disk_unknown";
    internal const string StorageDiskLow = "storage.disk_low";
    internal const string StorageDiskOk = "storage.disk_ok";
    internal const string StorageCacheUnknown = "storage.cache_unknown";
    internal const string StorageCacheLarge = "storage.cache_large";
    internal const string StorageCacheOk = "storage.cache_ok";
    internal const string StorageReparsePoint = "storage.reparse_point";

    internal static readonly string[] All =
    [
        EnvironmentReady, EnvironmentUnsupportedOs, EnvironmentIntegrityLow, EnvironmentIntegrityUnknown,
        GameNotConfigured, GameDirMissing, GameUnreadable, GameExeMissing, GameNestedDirectory,
        GameAmbiguousDirectory, GameReparsePoint, GameArchivesMissing, GameArchivesElsewhere, GameReady,
        PortNotInstalled, PortDirMissing, PortReparsePoint, PortExeMissing, PortExeInvalid,
        PortBuildRecordMissing, PortIntegrityUnknown, PortExeChanged, PortUnreadable, PortReady,
        ContractInstalledMissing, ContractCatalogUnavailable, ContractRepositoryMissing,
        ContractVersionMissing, ContractInstalledRecordMissing, ContractBuildMismatch,
        ContractInvalidExtras, ContractMissingLaunch, ContractSnapshotReady, ContractReady, ContractUnreadable,
        DependenciesNotChecked, DependenciesUnreadable, DependenciesContractUnavailable,
        DependenciesTitleDllsMissing, DependenciesRequiredTargetInvalid, DependenciesRequiredMissing,
        DependenciesRequiredIntegrity, DependenciesReady,
        StorageDiskUnknown, StorageDiskLow, StorageDiskOk, StorageCacheUnknown, StorageCacheLarge,
        StorageCacheOk, StorageReparsePoint,
    ];
}

/// <summary>Read-only full health check. Never launches, downloads, logs in or modifies files.</summary>
internal static class LauncherHealthCheck
{
    private const long LowDiskBytes = 2L * 1024 * 1024 * 1024;
    private const long LargeCacheBytes = 8L * 1024 * 1024 * 1024;
    private const int MaxCacheDirectories = 2048;
    private const int MaxCacheEntries = 32768;
    private static readonly TimeSpan CacheScanBudget = TimeSpan.FromMilliseconds(750);

    internal static IReadOnlyList<string> Codes => LauncherHealthCodes.All;

    private enum PathSafety
    {
        Safe,
        Reparse,
        Invalid,
        Unreadable,
    }

    private sealed record PortSnapshot(string Repo, string PortDir, string Exe, string Version);

    private sealed record Snapshot(
        string Repo,
        string GameDir,
        string GameExe,
        string ShaderDir,
        PortSnapshot? Installed,
        RepositoryCatalog? Catalog);

    internal static Task<IReadOnlyList<LauncherHealthItem>> RunAsync(
        LauncherSettings settings, RepositoryCatalog? catalog, string repo, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(settings);
        token.ThrowIfCancellationRequested();
        string normalizedRepo = (repo ?? string.Empty).Trim();
        PortSnapshot? installed = null;
        if (normalizedRepo.Length > 0)
        {
            InstalledPort? entry = settings.FindInstalled(normalizedRepo);
            if (entry is not null)
            {
                installed = new PortSnapshot(
                    normalizedRepo,
                    entry.PortDir ?? string.Empty,
                    entry.Exe ?? string.Empty,
                    entry.Version ?? string.Empty);
            }
        }
        var snapshot = new Snapshot(
            normalizedRepo,
            settings.GameDir ?? string.Empty,
            settings.GameExe ?? string.Empty,
            settings.EffectiveShaderDir ?? string.Empty,
            installed,
            catalog);
        token.ThrowIfCancellationRequested();
        return Task.Run(() => RunCoreAsync(snapshot, token), token);
    }

    private static async Task<IReadOnlyList<LauncherHealthItem>> RunCoreAsync(
        Snapshot snapshot, CancellationToken token)
    {
        var items = new List<LauncherHealthItem>();
        token.ThrowIfCancellationRequested();
        CheckEnvironment(items);
        token.ThrowIfCancellationRequested();

        CheckGame(snapshot, items, out string safeGameExe, out string safeGameDir);
        token.ThrowIfCancellationRequested();

        if (snapshot.Repo.Length > 0)
        {
            InstalledBuild? buildRecord = FindBuildRecord(snapshot);
            CheckPort(snapshot, buildRecord, items, token, out bool portDirectoryUsable);
            token.ThrowIfCancellationRequested();
            RepositoryVersion? version = CheckContract(snapshot, buildRecord, items);
            token.ThrowIfCancellationRequested();
            await CheckDependenciesAsync(
                snapshot, safeGameExe, version, portDirectoryUsable, items, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        CheckStorage(
            snapshot, safeGameDir, snapshot.Repo.Length > 0 && snapshot.Installed is not null
                ? snapshot.Installed.PortDir : string.Empty, items, token);
        token.ThrowIfCancellationRequested();
        return items;
    }

    private static void CheckEnvironment(List<LauncherHealthItem> items)
    {
        if (!OperatingSystem.IsWindows())
        {
            items.Add(new(LauncherHealthAreas.Environment, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.EnvironmentUnsupportedOs));
            return;
        }
        LauncherIntegrityLevel level;
        try { level = LauncherIntegrity.Current; }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            level = LauncherIntegrityLevel.Unknown;
        }
        if (level == LauncherIntegrityLevel.Low)
            items.Add(new(LauncherHealthAreas.Environment, LauncherHealthLevel.Warning,
                LauncherHealthCodes.EnvironmentIntegrityLow));
        else if (level == LauncherIntegrityLevel.Unknown)
            items.Add(new(LauncherHealthAreas.Environment, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.EnvironmentIntegrityUnknown));
        else
            items.Add(new(LauncherHealthAreas.Environment, LauncherHealthLevel.Pass,
                LauncherHealthCodes.EnvironmentReady));
    }

    private static string ExpectedGameExecutable(Snapshot snapshot)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.GameExe))
        {
            try
            {
                string name = Path.GetFileName(snapshot.GameExe.Trim());
                if (name.Length > 0) return name;
            }
            catch (ArgumentException) { }
        }
        return LauncherGameAssets.ScarlettExecutable;
    }

    private static void CheckGame(Snapshot snapshot, List<LauncherHealthItem> items,
        out string safeGameExe, out string safeGameDir)
    {
        safeGameExe = string.Empty;
        safeGameDir = string.Empty;
        if (snapshot.GameDir.Trim().Length == 0)
        {
            items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.GameNotConfigured));
            return;
        }
        PathSafety dirSafety = InspectPathChain(snapshot.GameDir, out string gameDir);
        if (dirSafety == PathSafety.Reparse)
        {
            items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Warning,
                LauncherHealthCodes.GameReparsePoint));
            return;
        }
        if (dirSafety != PathSafety.Safe)
        {
            items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.GameUnreadable));
            return;
        }
        try
        {
            if (!Directory.Exists(gameDir))
            {
                items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Error,
                    LauncherHealthCodes.GameDirMissing));
                return;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.GameUnreadable));
            return;
        }
        safeGameDir = gameDir;
        string expectedExePath = Path.Combine(gameDir, ExpectedGameExecutable(snapshot));
        PathSafety expectedExeSafety = InspectPathChain(expectedExePath, out _);
        if (expectedExeSafety == PathSafety.Reparse)
        {
            items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Warning,
                LauncherHealthCodes.GameReparsePoint));
            return;
        }
        if (expectedExeSafety != PathSafety.Safe)
        {
            items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.GameUnreadable));
            return;
        }
        GameDirectoryProbe probe;
        try
        {
            probe = LauncherGameDirProbe.Inspect(gameDir, ExpectedGameExecutable(snapshot));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.GameUnreadable));
            return;
        }
        if (probe.State == GameDirectoryState.Unset)
        {
            items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.GameNotConfigured));
            return;
        }
        if (probe.State == GameDirectoryState.Missing)
        {
            items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Error,
                LauncherHealthCodes.GameDirMissing));
            return;
        }
        if (probe.State == GameDirectoryState.ExeMissing)
        {
            items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Error,
                LauncherHealthCodes.GameExeMissing));
            return;
        }
        if (probe.State == GameDirectoryState.Ambiguous)
            items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Warning,
                LauncherHealthCodes.GameAmbiguousDirectory));
        else if (probe.State == GameDirectoryState.Nested)
            items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Warning,
                LauncherHealthCodes.GameNestedDirectory));

        if (probe.HasExecutable)
        {
            PathSafety exeSafety = InspectPathChain(probe.Executable, out string exePath);
            if (exeSafety == PathSafety.Reparse)
            {
                items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Warning,
                    LauncherHealthCodes.GameReparsePoint));
                return;
            }
            if (exeSafety != PathSafety.Safe)
            {
                items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Unknown,
                    LauncherHealthCodes.GameUnreadable));
                return;
            }
            try
            {
                if (!File.Exists(exePath))
                {
                    items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Unknown,
                        LauncherHealthCodes.GameUnreadable));
                    return;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException)
            {
                items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Unknown,
                    LauncherHealthCodes.GameUnreadable));
                return;
            }
            safeGameExe = exePath;
            LauncherGameAssets.ArchiveCheck archives;
            try { archives = LauncherGameAssets.Inspect(exePath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException)
            {
                items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Unknown,
                    LauncherHealthCodes.GameUnreadable));
                return;
            }
            if (!archives.Ok)
            {
                if (archives.ArchiveDir.Length > 0)
                    items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Warning,
                        LauncherHealthCodes.GameArchivesElsewhere));
                else
                    items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Error,
                        LauncherHealthCodes.GameArchivesMissing));
            }
            else if (probe.State == GameDirectoryState.Ready)
            {
                items.Add(new(LauncherHealthAreas.Game, LauncherHealthLevel.Pass,
                    LauncherHealthCodes.GameReady));
            }
        }
    }

    private static PathSafety InspectPathChain(string raw, out string fullPath)
    {
        fullPath = string.Empty;
        string trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0 || !Path.IsPathFullyQualified(trimmed))
            return PathSafety.Invalid;
        if (trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            return PathSafety.Invalid;
        string full;
        string? root;
        try
        {
            full = Path.GetFullPath(trimmed);
            root = Path.GetPathRoot(full);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException
                                          or PathTooLongException)
        {
            return PathSafety.Invalid;
        }
        if (root is null || root.Length == 0 || full.StartsWith("\\\\", StringComparison.Ordinal))
            return PathSafety.Invalid;
        try
        {
            var drive = new DriveInfo(root);
            if (drive.DriveType == DriveType.Network)
                return PathSafety.Invalid;
            if (!drive.IsReady)
                return PathSafety.Unreadable;
        }
        catch (Exception error) when (error is ArgumentException or IOException
                                          or UnauthorizedAccessException)
        {
            return PathSafety.Unreadable;
        }
        string current = root;
        string remainder = full.Length > root.Length ? full[root.Length..] : string.Empty;
        foreach (string segment in remainder.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return PathSafety.Reparse;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                break;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException)
            {
                return PathSafety.Unreadable;
            }
        }
        fullPath = full;
        return PathSafety.Safe;
    }

    private static InstalledBuild? FindBuildRecord(Snapshot snapshot)
    {
        PortSnapshot? installed = snapshot.Installed;
        if (installed is null) return null;
        try
        {
            string portDir = SafeFullPath(installed.PortDir);
            string exeName = installed.Exe;
            if (exeName.Length > 0) exeName = Path.GetFileName(exeName.Replace('/', Path.DirectorySeparatorChar));
            return LauncherInstalledBuilds.Load().FirstOrDefault(record =>
                string.Equals(record.Repo, installed.Repo, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(record.Version, installed.Version, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(SafeFullPath(record.Directory), portDir, StringComparison.OrdinalIgnoreCase) &&
                (exeName.Length == 0 || string.Equals(record.FileName, exeName, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static void CheckPort(Snapshot snapshot, InstalledBuild? record,
        List<LauncherHealthItem> items, CancellationToken token, out bool portDirectoryUsable)
    {
        portDirectoryUsable = false;
        PortSnapshot? installed = snapshot.Installed;
        if (installed is null)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.PortNotInstalled));
            return;
        }
        string portDir = installed.PortDir;
        if (portDir.Trim().Length == 0)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Error,
                LauncherHealthCodes.PortDirMissing));
            return;
        }
        PathSafety dirSafety = InspectPathChain(portDir, out string portFull);
        if (dirSafety == PathSafety.Reparse)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Warning,
                LauncherHealthCodes.PortReparsePoint));
            return;
        }
        if (dirSafety != PathSafety.Safe)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.PortUnreadable));
            return;
        }
        try
        {
            if (!Directory.Exists(portFull))
            {
                items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Error,
                    LauncherHealthCodes.PortDirMissing));
                return;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.PortUnreadable));
            return;
        }
        portDirectoryUsable = true;

        string relativeExe = installed.Exe;
        if (relativeExe.Length == 0)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Error,
                LauncherHealthCodes.PortExeMissing));
            return;
        }
        string exePath;
        try
        {
            string candidate = Path.Combine(portFull, relativeExe.Replace('/', Path.DirectorySeparatorChar));
            if (!LauncherPaths.IsInside(portFull, candidate))
            {
                items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Error,
                    LauncherHealthCodes.PortExeInvalid));
                return;
            }
            exePath = Path.GetFullPath(candidate);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException
                                          or PathTooLongException or UnauthorizedAccessException)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.PortUnreadable));
            return;
        }
        PathSafety exeSafety = InspectPathChain(exePath, out string exeFull);
        if (exeSafety == PathSafety.Reparse)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Warning,
                LauncherHealthCodes.PortReparsePoint));
            return;
        }
        if (exeSafety != PathSafety.Safe)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.PortUnreadable));
            return;
        }
        try
        {
            if (!File.Exists(exeFull))
            {
                items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Error,
                    LauncherHealthCodes.PortExeMissing));
                return;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.PortUnreadable));
            return;
        }
        FileInfo info;
        try { info = new FileInfo(exeFull); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.PortUnreadable));
            return;
        }
        try
        {
            if (!info.Exists || info.Length <= 0)
            {
                items.Add(new(LauncherHealthAreas.Port,
                    info.Exists ? LauncherHealthLevel.Error : LauncherHealthLevel.Unknown,
                    info.Exists ? LauncherHealthCodes.PortExeInvalid : LauncherHealthCodes.PortUnreadable));
                return;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.PortUnreadable));
            return;
        }
        if (record is null)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Warning,
                LauncherHealthCodes.PortBuildRecordMissing));
            return;
        }
        if (record.SizeBytes > 0 && record.SizeBytes != info.Length)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Error,
                LauncherHealthCodes.PortExeChanged));
            return;
        }
        if (string.IsNullOrWhiteSpace(record.Sha256))
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.PortIntegrityUnknown));
            return;
        }
        string? actual = TryHashFile(exeFull, token);
        if (actual is null)
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.PortUnreadable));
            return;
        }
        if (!string.Equals(actual, record.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Error,
                LauncherHealthCodes.PortExeChanged));
            return;
        }
        items.Add(new(LauncherHealthAreas.Port, LauncherHealthLevel.Pass,
            LauncherHealthCodes.PortReady));
    }

    private static RepositoryVersion? CheckContract(Snapshot snapshot,
        InstalledBuild? record, List<LauncherHealthItem> items)
    {
        PortSnapshot? installed = snapshot.Installed;
        if (installed is null)
        {
            items.Add(new(LauncherHealthAreas.Contract, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.ContractInstalledMissing));
            return null;
        }
        RepositoryCatalog? offline = null;
        RepositoryRecord? repo = snapshot.Catalog?.Find(snapshot.Repo);
        RepositoryVersion? version = repo?.Versions.FirstOrDefault(v =>
            string.Equals(v.Name, installed.Version, StringComparison.OrdinalIgnoreCase));
        bool snapshotOnly = false;
        if (version is null)
        {
            try { offline = LauncherRepositoryContractCache.LoadOffline(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or InvalidDataException or ArgumentException)
            {
                items.Add(new(LauncherHealthAreas.Contract, LauncherHealthLevel.Unknown,
                    LauncherHealthCodes.ContractUnreadable));
                return null;
            }
            RepositoryRecord? offlineRepo = offline?.Find(snapshot.Repo);
            RepositoryVersion? offlineVersion = offlineRepo?.Versions.FirstOrDefault(v =>
                string.Equals(v.Name, installed.Version, StringComparison.OrdinalIgnoreCase));
            bool offlineMatch = record is not null && offlineVersion is not null &&
                offlineVersion.Builds.Any(build =>
                    LauncherRepositoryContractCache.MatchesBuild(record, build));
            if (offlineMatch)
            {
                version = offlineVersion;
                snapshotOnly = true;
            }
            else
            {
                if (snapshot.Catalog is null && offline is null)
                {
                    items.Add(new(LauncherHealthAreas.Contract, LauncherHealthLevel.Unknown,
                        LauncherHealthCodes.ContractCatalogUnavailable));
                    return null;
                }
                if (repo is null && offlineRepo is null)
                {
                    items.Add(new(LauncherHealthAreas.Contract, LauncherHealthLevel.Unknown,
                        LauncherHealthCodes.ContractRepositoryMissing));
                    return null;
                }
                items.Add(new(LauncherHealthAreas.Contract, LauncherHealthLevel.Warning,
                    LauncherHealthCodes.ContractVersionMissing));
                return null;
            }
        }
        if (version is null)
        {
            items.Add(new(LauncherHealthAreas.Contract, LauncherHealthLevel.Warning,
                string.IsNullOrEmpty(installed.Version)
                    ? LauncherHealthCodes.ContractVersionMissing
                    : LauncherHealthCodes.ContractBuildMismatch));
            return null;
        }
        if (record is null)
        {
            items.Add(new(LauncherHealthAreas.Contract, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.ContractInstalledRecordMissing));
            return null;
        }
        bool hasMatch = version.Builds.Any(build =>
            LauncherRepositoryContractCache.MatchesBuild(record, build));
        if (!hasMatch)
        {
            items.Add(new(LauncherHealthAreas.Contract, LauncherHealthLevel.Error,
                LauncherHealthCodes.ContractBuildMismatch));
            return null;
        }
        if (version.InvalidRequiredExtras)
        {
            items.Add(new(LauncherHealthAreas.Contract, LauncherHealthLevel.Error,
                LauncherHealthCodes.ContractInvalidExtras));
            return null;
        }
        if (!version.Launch.IsUsable)
        {
            items.Add(new(LauncherHealthAreas.Contract, LauncherHealthLevel.Error,
                LauncherHealthCodes.ContractMissingLaunch));
            return null;
        }
        items.Add(new(LauncherHealthAreas.Contract, LauncherHealthLevel.Pass,
            snapshotOnly ? LauncherHealthCodes.ContractSnapshotReady : LauncherHealthCodes.ContractReady));
        return version;
    }

    private static async Task CheckDependenciesAsync(Snapshot snapshot, string safeGameExe,
        RepositoryVersion? version, bool portDirectoryUsable,
        List<LauncherHealthItem> items, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool titleChecked = false;
        bool titleMissing = false;
        bool titleUnreadable = false;
        if (safeGameExe.Length > 0)
        {
            titleChecked = true;
            string gameDir = Path.GetDirectoryName(safeGameExe) ?? string.Empty;
            try
            {
                var missingTitleDlls = LauncherGameAssets.MissingTitleDlls(gameDir);
                if (missingTitleDlls.Count > 0)
                {
                    titleMissing = true;
                    items.Add(new(LauncherHealthAreas.Dependencies, LauncherHealthLevel.Error,
                        LauncherHealthCodes.DependenciesTitleDllsMissing));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException)
            {
                titleUnreadable = true;
                items.Add(new(LauncherHealthAreas.Dependencies, LauncherHealthLevel.Unknown,
                    LauncherHealthCodes.DependenciesUnreadable));
            }
        }

        PortSnapshot? installed = snapshot.Installed;
        bool requiredChecked = false;
        bool targetInvalid = false;
        bool missing = false;
        bool integrity = false;
        bool requiredUnreadable = false;
        if (version is not null && portDirectoryUsable && installed is not null)
        {
            requiredChecked = true;
            List<RepositoryExtra> required = version.Extras
                .Where(extra => extra.Required && !extra.IsMod)
                .ToList();
            var context = new VersionContractContext
            {
                InstallDir = installed.PortDir,
                GameDir = snapshot.GameDir,
                GameExe = safeGameExe,
                CacheDir = snapshot.ShaderDir,
                DataDir = LauncherPaths.DataDir,
                UserCacheDir = LauncherPaths.CacheDir,
                RepoSlug = LauncherPaths.RepoSegment(snapshot.Repo),
            };
            var targets = required
                .Select(extra => (Extra: extra, Target: LauncherVersionContract.Expand(extra.Target, context)))
                .ToList();
            targetInvalid = targets.Any(item => item.Target.Length == 0);
            if (!targetInvalid && targets.Count > 0)
            {
                try
                {
                    targetInvalid = !await RepositoryExtras.RequiredTargetsValidAsync(
                        targets, installed.PortDir, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                  or InvalidDataException or ArgumentException)
                {
                    requiredUnreadable = true;
                }
            }
            if (!targetInvalid && !requiredUnreadable)
            {
                foreach (var (extra, target) in targets)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var check = await RepositoryExtras.CheckRequiredFilesAsync(
                            extra, target, token, installed.PortDir).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (check.Installed) continue;
                        if (check.IntegrityFailure) integrity = true;
                        else missing = true;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                      or InvalidDataException or ArgumentException)
                    {
                        requiredUnreadable = true;
                        break;
                    }
                }
            }
            if (requiredUnreadable)
                items.Add(new(LauncherHealthAreas.Dependencies, LauncherHealthLevel.Unknown,
                    LauncherHealthCodes.DependenciesUnreadable));
            else if (targetInvalid)
                items.Add(new(LauncherHealthAreas.Dependencies, LauncherHealthLevel.Error,
                    LauncherHealthCodes.DependenciesRequiredTargetInvalid));
            else if (integrity)
                items.Add(new(LauncherHealthAreas.Dependencies, LauncherHealthLevel.Error,
                    LauncherHealthCodes.DependenciesRequiredIntegrity));
            else if (missing)
                items.Add(new(LauncherHealthAreas.Dependencies, LauncherHealthLevel.Error,
                    LauncherHealthCodes.DependenciesRequiredMissing));
        }

        bool incomplete = !titleChecked || !requiredChecked;
        if (!titleUnreadable && !requiredUnreadable && incomplete)
        {
            string code = version is null && installed is not null && titleChecked
                ? LauncherHealthCodes.DependenciesContractUnavailable
                : LauncherHealthCodes.DependenciesNotChecked;
            items.Add(new(LauncherHealthAreas.Dependencies, LauncherHealthLevel.Unknown, code));
        }
        bool failed = titleMissing || titleUnreadable || targetInvalid || integrity || missing || requiredUnreadable;
        if (!incomplete && !failed)
            items.Add(new(LauncherHealthAreas.Dependencies, LauncherHealthLevel.Pass,
                LauncherHealthCodes.DependenciesReady));
    }

    private sealed class CacheScanState
    {
        internal long Bytes;
        internal bool Reparse;
        internal bool Incomplete;
        internal bool Unreadable;
    }

    private static void CheckStorage(Snapshot snapshot, string safeGameDir, string portDir,
        List<LauncherHealthItem> items, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in new[] { safeGameDir, portDir, LauncherPaths.DataDir })
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (InspectPathChain(path, out string full) != PathSafety.Safe) continue;
            try
            {
                if (!Directory.Exists(full)) continue;
                string? root = Path.GetPathRoot(full);
                if (!string.IsNullOrWhiteSpace(root)) roots.Add(root);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException
                                              or PathTooLongException or UnauthorizedAccessException)
            {
            }
        }
        if (roots.Count == 0)
        {
            items.Add(new(LauncherHealthAreas.Storage, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.StorageDiskUnknown));
        }
        else
        {
            bool low = false;
            bool unknown = false;
            foreach (string root in roots)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var drive = new DriveInfo(root);
                    if (!drive.IsReady) { unknown = true; continue; }
                    if (drive.AvailableFreeSpace < LowDiskBytes) low = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                  or ArgumentException)
                {
                    unknown = true;
                }
            }
            if (low)
                items.Add(new(LauncherHealthAreas.Storage, LauncherHealthLevel.Warning,
                    LauncherHealthCodes.StorageDiskLow));
            else if (unknown)
                items.Add(new(LauncherHealthAreas.Storage, LauncherHealthLevel.Unknown,
                    LauncherHealthCodes.StorageDiskUnknown));
            else
                items.Add(new(LauncherHealthAreas.Storage, LauncherHealthLevel.Pass,
                    LauncherHealthCodes.StorageDiskOk));
        }

        var cacheRoots = new[] { LauncherPaths.CacheDir, LauncherPaths.ExtrasCacheDir, snapshot.ShaderDir }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var state = new CacheScanState();
        var clock = Stopwatch.StartNew();
        bool anyCache = false;
        foreach (string root in cacheRoots)
        {
            token.ThrowIfCancellationRequested();
            if (clock.Elapsed >= CacheScanBudget)
            {
                state.Incomplete = true;
                break;
            }
            PathSafety safety = InspectPathChain(root, out string fullRoot);
            if (safety == PathSafety.Reparse)
            {
                state.Reparse = true;
                continue;
            }
            if (safety != PathSafety.Safe)
            {
                state.Unreadable = true;
                continue;
            }
            FileAttributes attributes;
            try { attributes = File.GetAttributes(fullRoot); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException)
            {
                state.Unreadable = true;
                continue;
            }
            if ((attributes & FileAttributes.Directory) == 0)
            {
                state.Unreadable = true;
                continue;
            }
            string? driveRoot = Path.GetPathRoot(fullRoot);
            if (driveRoot is not null && string.Equals(
                    SafeFullPath(fullRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    SafeFullPath(driveRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                state.Incomplete = true;
                continue;
            }
            anyCache = true;
            MeasureDirectory(fullRoot, token, state, clock);
            if (state.Incomplete || state.Unreadable) break;
        }

        bool dataExists = InspectPathChain(LauncherPaths.DataDir, out string dataFull) == PathSafety.Safe
            && Directory.Exists(dataFull);
        if (state.Reparse)
            items.Add(new(LauncherHealthAreas.Storage, LauncherHealthLevel.Warning,
                LauncherHealthCodes.StorageReparsePoint));
        if (state.Unreadable || state.Incomplete)
        {
            items.Add(new(LauncherHealthAreas.Storage, LauncherHealthLevel.Unknown,
                LauncherHealthCodes.StorageCacheUnknown));
        }
        else if (!anyCache)
        {
            items.Add(new(LauncherHealthAreas.Storage,
                dataExists && !state.Reparse ? LauncherHealthLevel.Pass : LauncherHealthLevel.Unknown,
                dataExists && !state.Reparse ? LauncherHealthCodes.StorageCacheOk : LauncherHealthCodes.StorageCacheUnknown));
        }
        else if (state.Bytes > LargeCacheBytes)
            items.Add(new(LauncherHealthAreas.Storage, LauncherHealthLevel.Warning,
                LauncherHealthCodes.StorageCacheLarge));
        else if (!state.Reparse)
            items.Add(new(LauncherHealthAreas.Storage, LauncherHealthLevel.Pass,
                LauncherHealthCodes.StorageCacheOk));
    }

    private static void MeasureDirectory(string root, CancellationToken token,
        CacheScanState state, Stopwatch clock)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        int directories = 0;
        int entries = 0;
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            if (clock.Elapsed >= CacheScanBudget || directories >= MaxCacheDirectories || entries >= MaxCacheEntries)
            {
                state.Incomplete = true;
                return;
            }
            string current = pending.Pop();
            directories++;
            try
            {
                foreach (string file in Directory.EnumerateFiles(current))
                {
                    token.ThrowIfCancellationRequested();
                    if (clock.Elapsed >= CacheScanBudget || entries++ >= MaxCacheEntries)
                    {
                        state.Incomplete = true;
                        return;
                    }
                    try
                    {
                        var attributes = File.GetAttributes(file);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            state.Reparse = true;
                            continue;
                        }
                        state.Bytes += new FileInfo(file).Length;
                    }
                    catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                    {
                        state.Incomplete = true;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                      or ArgumentException or NotSupportedException)
                    {
                        state.Unreadable = true;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException)
            {
                state.Unreadable = true;
            }
            try
            {
                foreach (string directory in Directory.EnumerateDirectories(current))
                {
                    token.ThrowIfCancellationRequested();
                    if (clock.Elapsed >= CacheScanBudget || entries++ >= MaxCacheEntries)
                    {
                        state.Incomplete = true;
                        return;
                    }
                    try
                    {
                        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                        {
                            state.Reparse = true;
                            continue;
                        }
                        pending.Push(directory);
                    }
                    catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                    {
                        state.Incomplete = true;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                      or ArgumentException or NotSupportedException)
                    {
                        state.Unreadable = true;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException)
            {
                state.Unreadable = true;
            }
        }
    }

    private static string? TryHashFile(string path, CancellationToken token)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[131072];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string SafeFullPath(string path)
    {
        try { return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }
}
