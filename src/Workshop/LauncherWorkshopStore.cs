using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LauncherVI.Engine;

namespace LauncherVI;

internal enum ResolvedModDeployMode
{
    NativeModsDir,
    DllLoaderDir,
    ProxyRoot,
    AppDataMods,
}

internal enum WorkshopInstallState
{
    NotInstalled,
    Installed,
    UpdateAvailable,
    BuiltIn,
    RepoExtraOnly,
}

internal sealed record ModTargetBuild(
    string Repo,
    string Version,
    string BuildId,
    string Directory,
    string FileName = "");

internal sealed class WorkshopInstalledRecord
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "plugin";

    [JsonPropertyName("sourceType")]
    public string SourceType { get; set; } = "workshop";

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("targetRepo")]
    public string TargetRepo { get; set; } = string.Empty;

    [JsonPropertyName("targetVersion")]
    public string TargetVersion { get; set; } = string.Empty;

    [JsonPropertyName("targetBuildId")]
    public string TargetBuildId { get; set; } = string.Empty;

    [JsonPropertyName("installedPath")]
    public string InstalledPath { get; set; } = string.Empty;

    [JsonPropertyName("files")]
    public List<string> Files { get; set; } = [];

    [JsonPropertyName("fileHashes")]
    public Dictionary<string, string> FileHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("disabledFiles")]
    public List<string> DisabledFiles { get; set; } = [];

    [JsonPropertyName("installLayout")]
    public string InstallLayout { get; set; } = LauncherWorkshopCatalogParser.LayoutModsDir;

    [JsonPropertyName("proxyFiles")]
    public List<string> ProxyFiles { get; set; } = [];

    [JsonPropertyName("proxyMarker")]
    public string ProxyMarker { get; set; } = string.Empty;

    [JsonPropertyName("configPath")]
    public string ConfigPath { get; set; } = string.Empty;

    [JsonPropertyName("installedAt")]
    public string InstalledAt { get; set; } = string.Empty;

    [JsonIgnore]
    internal string EffectiveDisplayName =>
        !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName : Id;
}

internal sealed record WorkshopOperationResult(
    bool Ok,
    string Message,
    string? InstalledPath = null,
    WorkshopInstalledRecord? Record = null,
    bool ProxyConflict = false,
    bool ProcessLocked = false);

internal sealed record ModRepoOperationDetail(
    string Repo,
    string Directory,
    bool Ok,
    string Action,
    string Message,
    bool ProxyConflict = false,
    bool ProcessLocked = false);

internal sealed record ModBatchOperationResult(
    bool Ok,
    string Summary,
    int InstalledCount,
    int UninstalledCount,
    int FailedCount,
    IReadOnlyList<ModRepoOperationDetail> Details,
    bool ShowBackupNotice = false);

internal sealed record WorkshopModInstallSummary(
    IReadOnlyList<WorkshopInstalledRecord> ActiveRecords,
    int InstalledRepoCount,
    int OutdatedRepoCount,
    int EnabledRepoCount,
    bool HasUpdate);

internal sealed record ModMigrationSummary(
    int MigratedCount,
    int SkippedCount,
    IReadOnlyList<string> MigratedModNames,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Persists exact installed Workshop plugin &amp; mod records in <c>workshop-installed.json</c> (v2 schema,
/// fully backward-compatible with v1 root-array files) so multi-repo installs, toggles, migrations,
/// updates, and uninstalls only touch tracked files and never damage user-placed mod files.
/// </summary>
internal sealed class LauncherWorkshopRegistry
{
    internal const int CurrentSchemaVersion = 2;

    private static readonly object s_gate = new();
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _filePath;

    internal LauncherWorkshopRegistry(string filePath)
    {
        _filePath = filePath;
    }

    internal static LauncherWorkshopRegistry Default() =>
        new(Path.Combine(LauncherPaths.DataDir, "workshop-installed.json"));

    private sealed class RegistryEnvelopeV2
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        [JsonPropertyName("records")]
        public List<WorkshopInstalledRecord> Records { get; set; } = [];
    }

    internal List<WorkshopInstalledRecord> Load()
    {
        lock (s_gate)
        {
            return LoadCore();
        }
    }

    private List<WorkshopInstalledRecord> LoadCore()
    {
        if (!File.Exists(_filePath))
            return [];
        try
        {
            string raw = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(raw))
                return [];

            List<WorkshopInstalledRecord>? list = null;
            using (var doc = JsonDocument.Parse(raw))
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    list = JsonSerializer.Deserialize<List<WorkshopInstalledRecord>>(raw, s_jsonOptions);
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var envelope = JsonSerializer.Deserialize<RegistryEnvelopeV2>(raw, s_jsonOptions);
                    list = envelope?.Records;
                }
            }

            if (list is null)
                return [];

            var normalized = new List<WorkshopInstalledRecord>(list.Count);
            foreach (var r in list)
            {
                if (r is null || string.IsNullOrWhiteSpace(r.Id))
                    continue;
                NormalizeRecord(r);
                normalized.Add(r);
            }
            return normalized;
        }
        catch
        {
            return [];
        }
    }

    private static void NormalizeRecord(WorkshopInstalledRecord r)
    {
        r.Kind = string.IsNullOrWhiteSpace(r.Kind) ? "plugin" : r.Kind.Trim().ToLowerInvariant();
        r.SourceType = string.Equals(r.SourceType, "local", StringComparison.OrdinalIgnoreCase) ? "local" : "workshop";
        r.InstallLayout = LauncherWorkshopCatalogParser.NormalizeInstallLayout(r.InstallLayout);
        r.Files ??= [];
        r.DisabledFiles ??= [];
        r.ProxyFiles ??= [];
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (r.FileHashes is not null)
        {
            foreach (var pair in r.FileHashes)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                    hashes[pair.Key.Replace('\\', '/')] = pair.Value.Trim().ToLowerInvariant();
            }
        }
        r.FileHashes = hashes;
        r.ConfigPath = LauncherWorkshopCatalogParser.NormalizeSafeConfigPathToken(r.ConfigPath);
    }

    internal void Save(IReadOnlyList<WorkshopInstalledRecord> records)
    {
        lock (s_gate)
        {
            SaveCore(records);
        }
    }

    private void SaveCore(IReadOnlyList<WorkshopInstalledRecord> records)
    {
        string? dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var envelope = new RegistryEnvelopeV2
        {
            SchemaVersion = CurrentSchemaVersion,
            Records = records.ToList(),
        };
        string json = JsonSerializer.Serialize(envelope, s_jsonOptions);
        LauncherPaths.WriteAllTextAtomic(_filePath, json);
    }

    internal WorkshopInstalledRecord? Find(string kind, string id) =>
        Load().FirstOrDefault(r =>
            string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));

    internal List<WorkshopInstalledRecord> FindAll(string kind, string id) =>
        Load().Where(r =>
            string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();

    internal WorkshopInstalledRecord? FindForTarget(string kind, string id, string targetRepo, string? installedPath = null) =>
        Load().FirstOrDefault(r => MatchesModTarget(r, kind, id, targetRepo, installedPath));

    internal List<WorkshopInstalledRecord> FindByRepo(string targetRepo) =>
        Load().Where(r =>
            string.Equals(r.Kind, "mod", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.TargetRepo, targetRepo, StringComparison.OrdinalIgnoreCase)).ToList();

    internal void Upsert(WorkshopInstalledRecord record)
    {
        NormalizeRecord(record);
        lock (s_gate)
        {
            var list = LoadCore();
            int idx = FindMatchingIndex(list, record);
            if (idx >= 0)
                list[idx] = record;
            else
                list.Add(record);
            SaveCore(list);
        }
    }

    internal void ReplaceRecord(WorkshopInstalledRecord previous, WorkshopInstalledRecord replacement)
    {
        NormalizeRecord(replacement);
        lock (s_gate)
        {
            var list = LoadCore();
            int oldIdx = FindExactIndex(list, previous);
            if (oldIdx >= 0)
                list.RemoveAt(oldIdx);
            int dupIdx = FindMatchingIndex(list, replacement);
            if (dupIdx >= 0)
                list[dupIdx] = replacement;
            else
                list.Add(replacement);
            SaveCore(list);
        }
    }

    internal bool Remove(string kind, string id)
    {
        lock (s_gate)
        {
            var list = LoadCore();
            int removed = list.RemoveAll(r =>
                string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
                SaveCore(list);
            return removed > 0;
        }
    }

    internal bool RemoveForTarget(string kind, string id, string targetRepo, string? installedPath)
    {
        lock (s_gate)
        {
            var list = LoadCore();
            int removed = list.RemoveAll(r => MatchesModTarget(r, kind, id, targetRepo, installedPath));
            if (removed > 0)
                SaveCore(list);
            return removed > 0;
        }
    }

    internal bool RemoveRecord(WorkshopInstalledRecord target)
    {
        lock (s_gate)
        {
            var list = LoadCore();
            int idx = FindExactIndex(list, target);
            if (idx < 0)
                return false;
            list.RemoveAt(idx);
            SaveCore(list);
            return true;
        }
    }

    private static int FindMatchingIndex(List<WorkshopInstalledRecord> list, WorkshopInstalledRecord record)
    {
        if (!string.Equals(record.Kind, "mod", StringComparison.OrdinalIgnoreCase))
        {
            return list.FindIndex(r =>
                string.Equals(r.Kind, record.Kind, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.Id, record.Id, StringComparison.OrdinalIgnoreCase));
        }

        return list.FindIndex(r => MatchesModTarget(r, record.Kind, record.Id, record.TargetRepo, record.InstalledPath));
    }

    private static int FindExactIndex(List<WorkshopInstalledRecord> list, WorkshopInstalledRecord target) =>
        list.FindIndex(r =>
            string.Equals(r.Kind, target.Kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Id, target.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.TargetRepo, target.TargetRepo, StringComparison.OrdinalIgnoreCase) &&
            SameNormalizedPath(r.InstalledPath, target.InstalledPath));

    internal static bool MatchesModTarget(
        WorkshopInstalledRecord record,
        string kind,
        string id,
        string targetRepo,
        string? installedPath)
    {
        if (!string.Equals(record.Kind, kind, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(record.Id, id, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.Equals(kind, "mod", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.Equals(record.TargetRepo, targetRepo, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrWhiteSpace(installedPath))
            return true;

        return MatchesBuildPath(record.InstalledPath, installedPath);
    }

    internal static bool MatchesBuildPath(string? recordedPath, string? buildOrModsPath)
    {
        if (SameNormalizedPath(recordedPath, buildOrModsPath))
            return true;
        if (string.IsNullOrWhiteSpace(recordedPath) || string.IsNullOrWhiteSpace(buildOrModsPath))
            return false;

        // Treat legacy v1 "<buildDir>/mods" as belonging to the same build as "<buildDir>".
        string a = NormalizePath(recordedPath);
        string b = NormalizePath(buildOrModsPath);
        string aMods = NormalizePath(Path.Combine(a, "mods"));
        string bMods = NormalizePath(Path.Combine(b, "mods"));
        return string.Equals(a, bMods, StringComparison.OrdinalIgnoreCase)
            || string.Equals(aMods, b, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool SameNormalizedPath(string? left, string? right) =>
        string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);

    internal static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        try
        {
            return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}

/// <summary>
/// Safe download, SHA-256 verification, multi-repo deployment, process-lock detection,
/// proxy DLL conflict protection, per-repo enable/disable, repo-upgrade auto-migration,
/// local .zip/.dll import, and exact-ledger uninstall engine for Workshop extensions.
/// Themes delegate to <see cref="LauncherThemePackStore"/>.
/// </summary>
internal static class LauncherWorkshopStore
{
    internal const long MaxPackageBytes = 128L * 1024 * 1024;
    internal const string DisabledSuffix = ".disabled";

    private static readonly HashSet<string> s_nativeModsRepos = new(StringComparer.OrdinalIgnoreCase)
    {
        "gamingwithhomie/larp",
        "Decbuan/Larp-D",
        "iceboerg00/larp-amd",
        "DelusionalWizard/DelusionFix",
        "kodachromez/nerr-kodachrome",
        "skuza-oss/vodka",
        "Androtim/MiniXS",
    };

    private static readonly HashSet<string> s_proxyRequiredRepos = new(StringComparer.OrdinalIgnoreCase)
    {
        "recklessfish/CNF-Larp",
    };

    private static readonly HashSet<string> s_knownPortProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "larp",
        "vodka",
        "minixs",
        "darner",
        "victory",
        "revictory",
        "leonida",
        "vida",
        "mandy",
        "jaxe",
        "foxhound",
        "game_scarlett_master",
    };

    internal static IReadOnlyList<ModTargetBuild> LoadDeployedBuilds()
    {
        var result = new List<ModTargetBuild>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var build in LauncherInstalledBuilds.Load()
            .OrderByDescending(b => b.InstalledAt, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(build.Repo) || string.IsNullOrWhiteSpace(build.Directory))
                continue;
            if (!Directory.Exists(build.Directory))
                continue;
            if (!string.IsNullOrWhiteSpace(build.FileName))
            {
                string exePath = Path.Combine(build.Directory, build.FileName);
                if (!File.Exists(exePath))
                    continue;
            }
            string key = $"{build.Repo}|{LauncherWorkshopRegistry.NormalizePath(build.Directory)}";
            if (!seen.Add(key))
                continue;
            result.Add(new ModTargetBuild(build.Repo, build.Version, build.BuildId, build.Directory, build.FileName));
        }
        return result;
    }

    internal static string ResolveAppDataModsDir(string? repo, string fallbackId) =>
        Path.Combine(LauncherPaths.DataDir, "mods", LauncherPaths.SafeSegment(string.IsNullOrWhiteSpace(repo) ? fallbackId : repo));

    /// <summary>
    /// Layout-aware match between a tracked Mod ledger record and a deployed repository build.
    /// For <c>appdata-mods</c> (stored under <c>&lt;DataDir&gt;/mods/&lt;safeRepoSegment&gt;</c>), matches by
    /// repo + expected appdata-mods path; for build-local layouts, matches by repo + build directory (incl. v1 <c>mods/</c>).
    /// </summary>
    internal static bool MatchesTargetBuild(WorkshopInstalledRecord record, ModTargetBuild build)
    {
        if (!string.Equals(record.Kind, "mod", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(record.TargetRepo, build.Repo, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(record.InstallLayout, LauncherWorkshopCatalogParser.LayoutAppDataMods, StringComparison.OrdinalIgnoreCase))
        {
            string expectedAppData = ResolveAppDataModsDir(build.Repo, record.Id);
            return LauncherWorkshopRegistry.SameNormalizedPath(record.InstalledPath, expectedAppData);
        }

        return LauncherWorkshopRegistry.MatchesBuildPath(record.InstalledPath, build.Directory);
    }

    internal static WorkshopModInstallSummary InspectModInstalls(
        WorkshopItem item,
        IReadOnlyList<WorkshopInstalledRecord> records)
    {
        var active = new List<WorkshopInstalledRecord>();
        int outdated = 0;
        int enabled = 0;
        foreach (var r in records)
        {
            if (!string.Equals(r.Kind, "mod", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(r.Id, item.Id, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!IsRecordPresentOnDisk(r))
                continue;
            active.Add(r);
            if (r.Enabled)
                enabled++;
            if (!string.IsNullOrWhiteSpace(item.Version) &&
                !string.Equals(r.Version, item.Version, StringComparison.OrdinalIgnoreCase))
                outdated++;
        }

        return new WorkshopModInstallSummary(
            ActiveRecords: active,
            InstalledRepoCount: active.Count,
            OutdatedRepoCount: outdated,
            EnabledRepoCount: enabled,
            HasUpdate: outdated > 0);
    }

    internal static bool IsRecordPresentOnDisk(WorkshopInstalledRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.InstalledPath) || !Directory.Exists(record.InstalledPath))
            return false;

        if (record.Files.Count == 0 && record.DisabledFiles.Count == 0)
            return true;

        string root = Path.GetFullPath(record.InstalledPath);
        foreach (string rel in record.Files)
        {
            if (TryResolveExistingRelative(root, rel, out _))
                return true;
            if (TryResolveExistingRelative(root, rel + DisabledSuffix, out _))
                return true;
        }
        foreach (string rel in record.DisabledFiles)
        {
            if (TryResolveExistingRelative(root, rel, out _))
                return true;
        }
        return false;
    }

    internal static WorkshopInstallState ComputeState(
        WorkshopItem item,
        IReadOnlyList<WorkshopInstalledRecord> records,
        IReadOnlySet<string> builtInPluginIds,
        IReadOnlyDictionary<string, RecordedInstall>? themeRecords,
        IReadOnlySet<string>? installedThemeIds)
    {
        if (string.Equals(item.PackageMode, "builtin", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase) && builtInPluginIds.Contains(item.Id)))
            return WorkshopInstallState.BuiltIn;

        if (string.Equals(item.Kind, "theme", StringComparison.OrdinalIgnoreCase))
        {
            if (installedThemeIds is not null && installedThemeIds.Contains(item.Id))
            {
                if (themeRecords is not null &&
                    themeRecords.TryGetValue(item.Id, out var themeRec) &&
                    !string.IsNullOrWhiteSpace(item.Version) &&
                    !string.Equals(themeRec.Version, item.Version, StringComparison.OrdinalIgnoreCase))
                    return WorkshopInstallState.UpdateAvailable;
                return WorkshopInstallState.Installed;
            }
            return WorkshopInstallState.NotInstalled;
        }

        if (string.Equals(item.Kind, "mod", StringComparison.OrdinalIgnoreCase))
        {
            var summary = InspectModInstalls(item, records);
            if (summary.InstalledRepoCount > 0)
                return summary.HasUpdate ? WorkshopInstallState.UpdateAvailable : WorkshopInstallState.Installed;
            return string.IsNullOrWhiteSpace(item.PackageUrl)
                ? WorkshopInstallState.RepoExtraOnly
                : WorkshopInstallState.NotInstalled;
        }

        var existing = records.FirstOrDefault(r =>
            string.Equals(r.Kind, item.Kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Id, item.Id, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && Directory.Exists(existing.InstalledPath))
        {
            if (!string.IsNullOrWhiteSpace(item.Version) &&
                !string.Equals(existing.Version, item.Version, StringComparison.OrdinalIgnoreCase))
                return WorkshopInstallState.UpdateAvailable;
            return WorkshopInstallState.Installed;
        }

        if (string.IsNullOrWhiteSpace(item.PackageUrl))
            return WorkshopInstallState.RepoExtraOnly;

        return WorkshopInstallState.NotInstalled;
    }

    /// <summary>
    /// Resolves the concrete deployment mode for a target repository build:
    /// native <c>mods/</c>, <c>DLL_Loader/dlls/</c> (for CNF-Larp when DLL_Loader is present),
    /// <c>proxy-root</c> (standalone <c>winmm.dll</c> beside the port EXE), or <c>appdata-mods</c>.
    /// </summary>
    internal static ResolvedModDeployMode ResolveDeployMode(string? installLayout, string? targetRepo, string? buildDir)
    {
        string layout = LauncherWorkshopCatalogParser.NormalizeInstallLayout(installLayout);
        if (string.Equals(layout, LauncherWorkshopCatalogParser.LayoutAppDataMods, StringComparison.OrdinalIgnoreCase))
            return ResolvedModDeployMode.AppDataMods;
        if (string.Equals(layout, LauncherWorkshopCatalogParser.LayoutProxyRoot, StringComparison.OrdinalIgnoreCase))
            return ResolvedModDeployMode.ProxyRoot;
        if (!string.Equals(layout, LauncherWorkshopCatalogParser.LayoutAutoLarp, StringComparison.OrdinalIgnoreCase))
            return ResolvedModDeployMode.NativeModsDir;

        bool hasDllLoader = !string.IsNullOrWhiteSpace(buildDir) && Directory.Exists(Path.Combine(buildDir, "DLL_Loader"));
        if (!string.IsNullOrWhiteSpace(targetRepo))
        {
            string trimmed = targetRepo.Trim();
            if (s_nativeModsRepos.Contains(trimmed))
                return ResolvedModDeployMode.NativeModsDir;
            if (s_proxyRequiredRepos.Contains(trimmed))
                return hasDllLoader ? ResolvedModDeployMode.DllLoaderDir : ResolvedModDeployMode.ProxyRoot;
        }

        return hasDllLoader ? ResolvedModDeployMode.DllLoaderDir : ResolvedModDeployMode.NativeModsDir;
    }

    internal static bool ShouldUseProxyLayout(string? installLayout, string? targetRepo, string? buildDir) =>
        ResolveDeployMode(installLayout, targetRepo, buildDir) == ResolvedModDeployMode.ProxyRoot;

    /// <summary>
    /// Detects whether any game/port executable is currently running inside <paramref name="repoDir"/>
    /// (or matches <c>game_scarlett_master.exe</c> / a locked executable belonging to that directory).
    /// Returns the running process filename (e.g. <c>larp.exe</c>), or <c>null</c> if clear.
    /// </summary>
    internal static string? FindRunningProcessLockingRepo(string? repoDir, string? expectedExeName = null)
    {
        if (string.IsNullOrWhiteSpace(repoDir))
            return null;

        string normalizedDir = LauncherWorkshopRegistry.NormalizePath(repoDir);
        var repoExeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(expectedExeName))
        {
            string stem = Path.GetFileNameWithoutExtension(expectedExeName.Trim());
            if (stem.Length > 0)
                repoExeNames.Add(stem);
        }

        if (Directory.Exists(normalizedDir))
        {
            try
            {
                foreach (string exe in Directory.EnumerateFiles(normalizedDir, "*.exe", SearchOption.TopDirectoryOnly))
                {
                    string stem = Path.GetFileNameWithoutExtension(exe);
                    if (stem.Length > 0)
                        repoExeNames.Add(stem);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Best-effort directory scan.
            }
        }

        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return null;
        }

        int currentPid = Environment.ProcessId;
        try
        {
            foreach (Process proc in processes)
            {
                if (proc.Id == currentPid)
                    continue;

                string procName;
                try
                {
                    procName = proc.ProcessName;
                }
                catch
                {
                    continue;
                }

                if (string.Equals(procName, "game_scarlett_master", StringComparison.OrdinalIgnoreCase))
                    return "game_scarlett_master.exe";

                string? modulePath = null;
                bool moduleReadable = false;
                try
                {
                    modulePath = proc.MainModule?.FileName;
                    moduleReadable = !string.IsNullOrWhiteSpace(modulePath);
                }
                catch
                {
                    moduleReadable = false;
                }

                if (moduleReadable && !string.IsNullOrWhiteSpace(modulePath))
                {
                    if (LauncherPaths.IsInside(normalizedDir, modulePath))
                        return Path.GetFileName(modulePath);
                    continue;
                }

                // MainModule could not be read (e.g. elevated process): match conservatively against exes in repoDir.
                if (repoExeNames.Contains(procName) && s_knownPortProcessNames.Contains(procName))
                    return procName + ".exe";
            }
        }
        finally
        {
            foreach (Process proc in processes)
            {
                try { proc.Dispose(); } catch { }
            }
        }

        return null;
    }

    /// <summary>
    /// Inspects an existing proxy DLL on disk (e.g. <c>winmm.dll</c>) to determine whether it belongs to
    /// our tracked Mod (matching <paramref name="expectedMarker"/>, <paramref name="trackedSha256"/>, or
    /// <paramref name="incomingSha256"/>). Returns <c>true</c> only when it is safe to overwrite/toggle/remove.
    /// </summary>
    internal static bool IsOwnedProxyFile(
        string filePath,
        string? expectedMarker,
        string? trackedSha256,
        string? incomingSha256 = null)
    {
        if (!File.Exists(filePath))
            return true;

        try
        {
            string actualSha = ComputeFileSha256(filePath);
            if (!string.IsNullOrWhiteSpace(trackedSha256) &&
                string.Equals(actualSha, trackedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;

            if (!string.IsNullOrWhiteSpace(incomingSha256) &&
                string.Equals(actualSha, incomingSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;

            if (!string.IsNullOrWhiteSpace(expectedMarker) &&
                FileContainsMarker(filePath, expectedMarker.Trim()))
                return true;

            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool FileContainsMarker(string filePath, string marker)
    {
        if (string.IsNullOrWhiteSpace(marker) || !File.Exists(filePath))
            return false;

        var info = new FileInfo(filePath);
        if (info.Length <= 0 || info.Length > MaxPackageBytes)
            return false;

        byte[] utf8Needle = Encoding.UTF8.GetBytes(marker.ToLowerInvariant());
        byte[] utf16Needle = Encoding.Unicode.GetBytes(marker.ToLowerInvariant());
        if (utf8Needle.Length == 0)
            return false;

        byte[] data = File.ReadAllBytes(filePath);
        return ContainsAsciiCaseInsensitive(data, utf8Needle) || ContainsUtf16LeCaseInsensitive(data, utf16Needle);
    }

    private static bool ContainsAsciiCaseInsensitive(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> lowerNeedle)
    {
        if (lowerNeedle.Length == 0 || haystack.Length < lowerNeedle.Length)
            return false;

        int limit = haystack.Length - lowerNeedle.Length;
        byte first = lowerNeedle[0];
        for (int i = 0; i <= limit; i++)
        {
            byte b = ToAsciiLower(haystack[i]);
            if (b != first)
                continue;
            bool match = true;
            for (int j = 1; j < lowerNeedle.Length; j++)
            {
                if (ToAsciiLower(haystack[i + j]) != lowerNeedle[j])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return true;
        }
        return false;
    }

    private static bool ContainsUtf16LeCaseInsensitive(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> lowerNeedle)
    {
        if (lowerNeedle.Length < 2 || haystack.Length < lowerNeedle.Length)
            return false;

        int limit = haystack.Length - lowerNeedle.Length;
        for (int i = 0; i <= limit; i++)
        {
            bool match = true;
            for (int j = 0; j < lowerNeedle.Length; j += 2)
            {
                byte lo = haystack[i + j];
                byte hi = haystack[i + j + 1];
                if (hi != lowerNeedle[j + 1])
                {
                    match = false;
                    break;
                }
                if (hi == 0 && ToAsciiLower(lo) != lowerNeedle[j])
                {
                    match = false;
                    break;
                }
                if (hi != 0 && lo != lowerNeedle[j])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return true;
        }
        return false;
    }

    private static byte ToAsciiLower(byte b) => (b >= (byte)'A' && b <= (byte)'Z') ? (byte)(b + 32) : b;

    /// <summary>
    /// Downloads and verifies a Mod package ONCE, deploys to all selected target repos,
    /// and cleanly uninstalls any unselected existing repos — preserving proxy protection
    /// and process-lock checks on every target.
    /// </summary>
    internal static async Task<ModBatchOperationResult> SyncModAcrossReposAsync(
        WorkshopItem item,
        IReadOnlyList<ModTargetBuild> installTargets,
        IReadOnlyList<WorkshopInstalledRecord> removeRecords,
        IProgress<double>? progress,
        CancellationToken cancellation,
        LauncherWorkshopRegistry? registry = null,
        HttpClient? httpClientOverride = null,
        Func<string, string?>? runningProcessChecker = null,
        string language = "zh-CN")
    {
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        bool wasPreviouslyInstalled = reg.FindAll("mod", item.Id).Any(IsRecordPresentOnDisk);
        var details = new List<ModRepoOperationDetail>();
        int installedCount = 0;
        int uninstalledCount = 0;
        int failedCount = 0;

        string? downloadedFile = null;
        string actualHash = string.Empty;
        string fileName = LauncherPaths.SafeSegment(item.Id) + ".zip";

        try
        {
            if (installTargets.Count > 0)
            {
                if (!LauncherWorkshopCatalogParser.IsAllowedPackageUrl(item.PackageUrl, out var uri))
                {
                    string msg = Loc(language,
                        "该 Mod 没有可信下载地址。",
                        "該 Mod 沒有可信下載位址。",
                        "This mod has no trusted download URL.",
                        "この Mod には信頼できるダウンロード URL がありません。");
                    return new ModBatchOperationResult(false, msg, 0, 0, installTargets.Count, []);
                }

                // Pre-check process locks across install targets before downloading if ALL are locked.
                var unlockedTargets = new List<ModTargetBuild>(installTargets.Count);
                foreach (var target in installTargets)
                {
                    string? running = CheckRunningProcess(target.Directory, target.FileName, runningProcessChecker);
                    if (!string.IsNullOrEmpty(running))
                    {
                        failedCount++;
                        string msg = FormatProcessLocked(language, target.Repo, running);
                        details.Add(new ModRepoOperationDetail(target.Repo, target.Directory, false, "install", msg, ProcessLocked: true));
                    }
                    else
                    {
                        unlockedTargets.Add(target);
                    }
                }

                if (unlockedTargets.Count > 0)
                {
                    string stagingDir = LauncherPaths.EnsureDir(Path.Combine(LauncherPaths.CacheDir, "workshop-staging"));
                    string rawFileName = Path.GetFileName(uri!.AbsolutePath);
                    if (!string.IsNullOrWhiteSpace(rawFileName) && rawFileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                        fileName = rawFileName;

                    downloadedFile = Path.Combine(stagingDir, $"{Guid.NewGuid():N}-{fileName}");
                    var (dlOk, dlErr, sha) = await DownloadAndVerifyAsync(
                        uri!, downloadedFile, item.PackageSha256, progress, cancellation, httpClientOverride, language).ConfigureAwait(false);
                    if (!dlOk)
                    {
                        foreach (var t in unlockedTargets)
                        {
                            failedCount++;
                            details.Add(new ModRepoOperationDetail(t.Repo, t.Directory, false, "install", dlErr));
                        }
                        return new ModBatchOperationResult(false, dlErr, 0, 0, failedCount, details);
                    }
                    actualHash = sha;

                    string displayName = item.LocalizedTitle(language);
                    foreach (var target in unlockedTargets)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var res = DeployModPackageToTarget(
                            packagePath: downloadedFile,
                            packageFileName: fileName,
                            packageSha256: actualHash,
                            id: item.Id,
                            displayName: displayName,
                            version: item.Version,
                            sourceType: "workshop",
                            installLayout: item.InstallLayout,
                            proxyFiles: item.EffectiveProxyFiles,
                            proxyMarker: item.ProxyMarker,
                            configPath: item.ConfigPath,
                            target: target,
                            registry: reg,
                            runningProcessChecker: runningProcessChecker,
                            language: language);
                        if (res.Ok)
                            installedCount++;
                        else
                            failedCount++;
                        details.Add(new ModRepoOperationDetail(
                            target.Repo, target.Directory, res.Ok, "install", res.Message,
                            ProxyConflict: res.ProxyConflict, ProcessLocked: res.ProcessLocked));
                    }
                }
            }

            foreach (var rec in removeRecords)
            {
                cancellation.ThrowIfCancellationRequested();
                var res = UninstallModRecord(rec, reg, runningProcessChecker, language);
                if (res.Ok)
                    uninstalledCount++;
                else
                    failedCount++;
                details.Add(new ModRepoOperationDetail(
                    rec.TargetRepo, rec.InstalledPath, res.Ok, "uninstall", res.Message,
                    ProxyConflict: res.ProxyConflict, ProcessLocked: res.ProcessLocked));
            }

            progress?.Report(1.0);
            bool overallOk = failedCount == 0 && (installedCount > 0 || uninstalledCount > 0 || details.Count == 0);
            string summary = BuildBatchSummary(language, item.LocalizedTitle(language), installedCount, uninstalledCount, failedCount, details);
            bool showBackupNotice = item.BackupNotice && !wasPreviouslyInstalled && installedCount > 0;
            return new ModBatchOperationResult(overallOk, summary, installedCount, uninstalledCount, failedCount, details, showBackupNotice);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            LauncherLog.Write("workshop", $"SyncModAcrossReposAsync failed for {item.Id}: {error.Message}");
            string msg = Loc(language,
                $"操作失败：{error.Message}",
                $"操作失敗：{error.Message}",
                $"Operation failed: {error.Message}",
                $"操作に失敗しました：{error.Message}");
            return new ModBatchOperationResult(false, msg, installedCount, uninstalledCount, failedCount + 1, details);
        }
        finally
        {
            if (!string.IsNullOrEmpty(downloadedFile))
            {
                try { if (File.Exists(downloadedFile)) File.Delete(downloadedFile); } catch { }
            }
        }
    }

    /// <summary>
    /// Imports a local <c>.zip</c> or <c>.dll</c> Mod file into one or more deployed repositories,
    /// recording each installation in v2 <c>workshop-installed.json</c> with <c>sourceType = "local"</c>
    /// so it supports per-repo enable/disable, clean uninstall, and repo-upgrade auto-migration.
    /// </summary>
    internal static ModBatchOperationResult ImportLocalModToRepos(
        string sourceFilePath,
        IReadOnlyList<ModTargetBuild> targetBuilds,
        string? displayNameOverride = null,
        LauncherWorkshopRegistry? registry = null,
        Func<string, string?>? runningProcessChecker = null,
        string language = "zh-CN")
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            string msg = Loc(language,
                "找不到要导入的本地 Mod 文件。",
                "找不到要匯入的本機 Mod 檔案。",
                "Local mod file not found.",
                "インポートするローカル Mod ファイルが見つかりません。");
            return new ModBatchOperationResult(false, msg, 0, 0, 1, []);
        }

        string ext = Path.GetExtension(sourceFilePath);
        if (!string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".dll", StringComparison.OrdinalIgnoreCase))
        {
            string msg = Loc(language,
                "仅支持导入 .zip 压缩包或 .dll 文件。",
                "僅支援匯入 .zip 壓縮檔或 .dll 檔案。",
                "Only .zip archives or .dll files can be imported.",
                ".zip アーカイブまたは .dll ファイルのみインポートできます。");
            return new ModBatchOperationResult(false, msg, 0, 0, 1, []);
        }

        var fileInfo = new FileInfo(sourceFilePath);
        if (fileInfo.Length <= 0 || fileInfo.Length > MaxPackageBytes)
        {
            string msg = Loc(language,
                "本地 Mod 文件为空或超过 128 MB 安全上限。",
                "本機 Mod 檔案為空或超過 128 MB 安全上限。",
                "Local mod file is empty or exceeds the 128 MB safety limit.",
                "ローカル Mod ファイルが空か、128 MB の安全上限を超えています。");
            return new ModBatchOperationResult(false, msg, 0, 0, 1, []);
        }

        if (targetBuilds.Count == 0)
        {
            string msg = Loc(language,
                "请至少选择一个已部署仓库。",
                "請至少選擇一個已部署倉庫。",
                "Select at least one deployed repository.",
                "デプロイ済みリポジトリを少なくとも 1 つ選択してください。");
            return new ModBatchOperationResult(false, msg, 0, 0, 1, []);
        }

        string sha = ComputeFileSha256(sourceFilePath);
        string stem = Path.GetFileNameWithoutExtension(sourceFilePath);
        string slug = LauncherPaths.Slugify(stem);
        string id = $"local.{slug}-{sha[..8]}";
        string displayName = string.IsNullOrWhiteSpace(displayNameOverride) ? stem : displayNameOverride.Trim();
        string fileName = Path.GetFileName(sourceFilePath);

        // Detect if local zip carries proxy/ entries (auto-larp) or standard mods-dir.
        string layout = LauncherWorkshopCatalogParser.LayoutModsDir;
        List<string> detectedProxyFiles = [];
        if (string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var archive = ZipFile.OpenRead(sourceFilePath);
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                        continue;
                    string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                    if (norm.StartsWith("proxy/", StringComparison.OrdinalIgnoreCase))
                    {
                        layout = LauncherWorkshopCatalogParser.LayoutAutoLarp;
                        string proxyName = Path.GetFileName(norm);
                        if (!string.IsNullOrWhiteSpace(proxyName) &&
                            !detectedProxyFiles.Contains(proxyName, StringComparer.OrdinalIgnoreCase))
                            detectedProxyFiles.Add(proxyName);
                    }
                }
            }
            catch (InvalidDataException)
            {
                string msg = Loc(language,
                    "压缩包已损坏或不是有效的 ZIP 文件。",
                    "壓縮檔已損壞或不是有效的 ZIP 檔案。",
                    "The archive is corrupted or not a valid ZIP file.",
                    "アーカイブが破損しているか、有効な ZIP ファイルではありません。");
                return new ModBatchOperationResult(false, msg, 0, 0, 1, []);
            }
        }

        var reg = registry ?? LauncherWorkshopRegistry.Default();
        var details = new List<ModRepoOperationDetail>(targetBuilds.Count);
        int installedCount = 0;
        int failedCount = 0;

        foreach (var target in targetBuilds)
        {
            var res = DeployModPackageToTarget(
                packagePath: sourceFilePath,
                packageFileName: fileName,
                packageSha256: sha,
                id: id,
                displayName: displayName,
                version: "local",
                sourceType: "local",
                installLayout: layout,
                proxyFiles: detectedProxyFiles,
                proxyMarker: string.Empty,
                configPath: string.Empty,
                target: target,
                registry: reg,
                runningProcessChecker: runningProcessChecker,
                language: language);
            if (res.Ok)
                installedCount++;
            else
                failedCount++;
            details.Add(new ModRepoOperationDetail(
                target.Repo, target.Directory, res.Ok, "import", res.Message,
                ProxyConflict: res.ProxyConflict, ProcessLocked: res.ProcessLocked));
        }

        string summary = BuildBatchSummary(language, displayName, installedCount, 0, failedCount, details);
        return new ModBatchOperationResult(failedCount == 0 && installedCount > 0, summary, installedCount, 0, failedCount, details);
    }

    internal static async Task<WorkshopOperationResult> InstallOrUpdateExtensionAsync(
        WorkshopItem item,
        string? requestedRepo,
        IProgress<double>? progress,
        CancellationToken cancellation,
        LauncherWorkshopRegistry? registry = null,
        string? userPluginsRootOverride = null,
        Func<string?, string>? modDestinationResolver = null,
        HttpClient? httpClientOverride = null,
        Func<string, string?>? runningProcessChecker = null,
        string language = "zh-CN")
    {
        if (!LauncherWorkshopCatalogParser.IsAllowedPackageUrl(item.PackageUrl, out var uri))
            return new WorkshopOperationResult(false, Loc(language,
                "该扩展没有可信下载地址。",
                "該擴充功能沒有可信下載位址。",
                "This extension has no trusted download URL.",
                "この拡張機能には信頼できるダウンロード URL がありません。"));

        var reg = registry ?? LauncherWorkshopRegistry.Default();
        string stagingDir = LauncherPaths.EnsureDir(Path.Combine(LauncherPaths.CacheDir, "workshop-staging"));
        string fileName = Path.GetFileName(uri!.AbsolutePath);
        if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            fileName = LauncherPaths.SafeSegment(item.Id) + ".zip";
        string tempFile = Path.Combine(stagingDir, $"{Guid.NewGuid():N}-{fileName}");

        try
        {
            var (dlOk, dlErr, actualHash) = await DownloadAndVerifyAsync(
                uri!, tempFile, item.PackageSha256, progress, cancellation, httpClientOverride, language).ConfigureAwait(false);
            if (!dlOk)
                return new WorkshopOperationResult(false, dlErr);

            string title = item.LocalizedTitle(language);
            if (string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase))
            {
                string pluginsRoot = LauncherPaths.EnsureDir(userPluginsRootOverride ?? LauncherPluginHost.UserPluginRoot());
                string targetDir = Path.Combine(pluginsRoot, LauncherPaths.SafeSegment(item.Id));
                if (!LauncherPaths.TryResolveInside(pluginsRoot, targetDir, out string resolvedTarget))
                    return new WorkshopOperationResult(false, "插件目标路径校验失败。");

                string extractTemp = Path.Combine(stagingDir, $"extract-{Guid.NewGuid():N}");
                Directory.CreateDirectory(extractTemp);
                List<string> trackedFiles;
                try
                {
                    trackedFiles = ExtractZipSafely(tempFile, extractTemp);
                    LauncherPaths.ReplaceDirectory(extractTemp, resolvedTarget);
                }
                finally
                {
                    LauncherPaths.DeleteTree(extractTemp);
                }

                var record = new WorkshopInstalledRecord
                {
                    Id = item.Id,
                    Kind = "plugin",
                    SourceType = "workshop",
                    DisplayName = title,
                    Version = item.Version,
                    Sha256 = actualHash,
                    TargetRepo = string.Empty,
                    InstalledPath = resolvedTarget,
                    Files = trackedFiles,
                    Enabled = true,
                    InstalledAt = DateTimeOffset.UtcNow.ToString("O"),
                };
                reg.Upsert(record);
                progress?.Report(1.0);
                LauncherLog.Write("workshop", $"Installed plugin {item.Id} ({item.Version}) -> {resolvedTarget}");
                return new WorkshopOperationResult(true, Loc(language,
                    $"插件「{title}」已安装到用户插件目录。",
                    $"外掛「{title}」已安裝至使用者外掛目錄。",
                    $"Plugin \"{title}\" installed to user plugins folder.",
                    $"プラグイン「{title}」をユーザープラグインフォルダにインストールしました。"), resolvedTarget, record);
            }

            // Single-target mod install compatibility path
            string targetRepo = requestedRepo ?? item.TargetRepos.FirstOrDefault() ?? string.Empty;
            ModTargetBuild? targetBuild = null;
            if (modDestinationResolver is not null)
            {
                string dest = modDestinationResolver(targetRepo);
                targetBuild = new ModTargetBuild(targetRepo, string.Empty, string.Empty, dest);
            }
            else if (!string.IsNullOrWhiteSpace(targetRepo))
            {
                targetBuild = LoadDeployedBuilds()
                    .FirstOrDefault(b => string.Equals(b.Repo, targetRepo, StringComparison.OrdinalIgnoreCase));
            }

            if (targetBuild is null)
            {
                string fallbackDest = ResolveModDestination(targetRepo, item.Id);
                targetBuild = new ModTargetBuild(targetRepo, string.Empty, string.Empty, fallbackDest);
            }

            var res = DeployModPackageToTarget(
                packagePath: tempFile,
                packageFileName: fileName,
                packageSha256: actualHash,
                id: item.Id,
                displayName: title,
                version: item.Version,
                sourceType: "workshop",
                installLayout: item.InstallLayout,
                proxyFiles: item.EffectiveProxyFiles,
                proxyMarker: item.ProxyMarker,
                configPath: item.ConfigPath,
                target: targetBuild,
                registry: reg,
                runningProcessChecker: runningProcessChecker,
                language: language);
            if (res.Ok)
                progress?.Report(1.0);
            return res;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            LauncherLog.Write("workshop", $"Install failed for {item.Id}: {error.Message}");
            return new WorkshopOperationResult(false, $"安装失败：{error.Message}");
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    internal static WorkshopOperationResult SetModEnabled(
        WorkshopInstalledRecord record,
        bool enable,
        LauncherWorkshopRegistry? registry = null,
        Func<string, string?>? runningProcessChecker = null,
        string language = "zh-CN")
    {
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        if (!string.Equals(record.Kind, "mod", StringComparison.OrdinalIgnoreCase))
            return new WorkshopOperationResult(false, "仅 Mod 支持分仓库启用/禁用切换。");

        string? running = CheckRunningProcess(record.InstalledPath, null, runningProcessChecker);
        if (!string.IsNullOrEmpty(running))
        {
            return new WorkshopOperationResult(
                false,
                FormatProcessLocked(language, record.TargetRepo, running),
                record.InstalledPath,
                record,
                ProcessLocked: true);
        }

        if (string.IsNullOrWhiteSpace(record.InstalledPath) || !Directory.Exists(record.InstalledPath))
            return new WorkshopOperationResult(false, Loc(language,
                "Mod 安装目录不存在，无法切换状态。",
                "Mod 安裝目錄不存在，無法切換狀態。",
                "Mod install directory does not exist.",
                "Mod のインストール先フォルダが存在しません。"));

        string rootFull = Path.GetFullPath(record.InstalledPath);
        var moved = new List<(string From, string To)>();

        try
        {
            if (!enable)
            {
                var disabledList = new List<string>();
                foreach (string rel in record.Files)
                {
                    if (!IsToggleableDll(rel))
                        continue;
                    if (!LauncherPaths.TryResolveInside(rootFull, rel.Replace('/', Path.DirectorySeparatorChar), out string src) ||
                        LauncherPaths.HasReparsePoint(rootFull, src))
                        continue;

                    string disabledRel = rel + DisabledSuffix;
                    if (!LauncherPaths.TryResolveInside(rootFull, disabledRel.Replace('/', Path.DirectorySeparatorChar), out string dst) ||
                        LauncherPaths.HasReparsePoint(rootFull, Path.GetDirectoryName(dst) ?? rootFull))
                        continue;

                    if (File.Exists(src))
                    {
                        if (IsProxyRelativePath(rel, record.ProxyFiles))
                        {
                            record.FileHashes.TryGetValue(rel, out string? trackedSha);
                            if (!IsOwnedProxyFile(src, record.ProxyMarker, trackedSha))
                            {
                                RollbackMoves(moved);
                                string conflict = FormatProxyConflict(language, Path.GetFileName(rel), record.TargetRepo);
                                return new WorkshopOperationResult(false, conflict, record.InstalledPath, record, ProxyConflict: true);
                            }
                        }

                        File.Move(src, dst, overwrite: true);
                        moved.Add((src, dst));
                        disabledList.Add(disabledRel);
                    }
                    else if (File.Exists(dst))
                    {
                        disabledList.Add(disabledRel);
                    }
                }

                record.Enabled = false;
                record.DisabledFiles = disabledList;
                reg.Upsert(record);
                LauncherLog.Write("workshop", $"Disabled mod {record.Id} in {record.TargetRepo} ({disabledList.Count} dlls)");
                return new WorkshopOperationResult(true, Loc(language,
                    $"已禁用「{record.EffectiveDisplayName}」（保留配置与文件）。",
                    $"已停用「{record.EffectiveDisplayName}」（保留設定與檔案）。",
                    $"Disabled \"{record.EffectiveDisplayName}\" (configs preserved).",
                    $"「{record.EffectiveDisplayName}」を無効化しました（設定は保持）。"), record.InstalledPath, record);
            }
            else
            {
                var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string d in record.DisabledFiles)
                {
                    if (d.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase))
                        candidates.Add(d);
                }
                foreach (string rel in record.Files)
                {
                    if (IsToggleableDll(rel))
                        candidates.Add(rel + DisabledSuffix);
                }

                foreach (string disabledRel in candidates)
                {
                    string enabledRel = disabledRel[..^DisabledSuffix.Length];
                    if (!LauncherPaths.TryResolveInside(rootFull, disabledRel.Replace('/', Path.DirectorySeparatorChar), out string src) ||
                        LauncherPaths.HasReparsePoint(rootFull, src))
                        continue;
                    if (!LauncherPaths.TryResolveInside(rootFull, enabledRel.Replace('/', Path.DirectorySeparatorChar), out string dst) ||
                        LauncherPaths.HasReparsePoint(rootFull, Path.GetDirectoryName(dst) ?? rootFull))
                        continue;

                    if (!File.Exists(src))
                        continue;

                    if (File.Exists(dst) && IsProxyRelativePath(enabledRel, record.ProxyFiles))
                    {
                        record.FileHashes.TryGetValue(enabledRel, out string? trackedSha);
                        if (!IsOwnedProxyFile(dst, record.ProxyMarker, trackedSha))
                        {
                            RollbackMoves(moved);
                            string conflict = FormatProxyConflict(language, Path.GetFileName(enabledRel), record.TargetRepo);
                            return new WorkshopOperationResult(false, conflict, record.InstalledPath, record, ProxyConflict: true);
                        }
                    }

                    File.Move(src, dst, overwrite: true);
                    moved.Add((src, dst));
                }

                record.Enabled = true;
                record.DisabledFiles = [];
                reg.Upsert(record);
                LauncherLog.Write("workshop", $"Enabled mod {record.Id} in {record.TargetRepo}");
                return new WorkshopOperationResult(true, Loc(language,
                    $"已启用「{record.EffectiveDisplayName}」。",
                    $"已啟用「{record.EffectiveDisplayName}」。",
                    $"Enabled \"{record.EffectiveDisplayName}\".",
                    $"「{record.EffectiveDisplayName}」を有効化しました。"), record.InstalledPath, record);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RollbackMoves(moved);
            LauncherLog.Write("workshop", $"Toggle mod {record.Id} failed: {error.Message}");
            string msg = Loc(language,
                $"文件被占用，请先关闭游戏后重试：{error.Message}",
                $"檔案被佔用，請先關閉遊戲後重試：{error.Message}",
                $"File is in use. Close the game and retry: {error.Message}",
                $"ファイルが使用中です。ゲームを終了してから再試行してください：{error.Message}");
            return new WorkshopOperationResult(false, msg, record.InstalledPath, record, ProcessLocked: true);
        }
    }

    internal static WorkshopOperationResult UninstallModRecord(
        WorkshopInstalledRecord record,
        LauncherWorkshopRegistry? registry = null,
        Func<string, string?>? runningProcessChecker = null,
        string language = "zh-CN")
    {
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        string? running = CheckRunningProcess(record.InstalledPath, null, runningProcessChecker);
        if (!string.IsNullOrEmpty(running))
        {
            return new WorkshopOperationResult(
                false,
                FormatProcessLocked(language, record.TargetRepo, running),
                record.InstalledPath,
                record,
                ProcessLocked: true);
        }

        try
        {
            CleanupTrackedModFiles(record);
            reg.RemoveRecord(record);
            LauncherLog.Write("workshop", $"Uninstalled mod {record.Id} from {record.TargetRepo} ({record.InstalledPath})");
            return new WorkshopOperationResult(true, Loc(language,
                $"已从 {record.TargetRepo} 卸载「{record.EffectiveDisplayName}」。",
                $"已從 {record.TargetRepo} 解除安裝「{record.EffectiveDisplayName}」。",
                $"Uninstalled \"{record.EffectiveDisplayName}\" from {record.TargetRepo}.",
                $"{record.TargetRepo} から「{record.EffectiveDisplayName}」をアンインストールしました。"), record.InstalledPath, record);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            string msg = Loc(language,
                $"卸载失败（文件可能被占用，请先关闭游戏）：{error.Message}",
                $"解除安裝失敗（檔案可能被佔用，請先關閉遊戲）：{error.Message}",
                $"Uninstall failed (files may be in use; close the game first): {error.Message}",
                $"アンインストールに失敗しました（ゲームを終了してから再試行してください）：{error.Message}");
            return new WorkshopOperationResult(false, msg, record.InstalledPath, record, ProcessLocked: true);
        }
    }

    internal static WorkshopOperationResult UninstallExtension(
        string kind,
        string id,
        LauncherWorkshopRegistry? registry = null,
        string? userPluginsRootOverride = null,
        Func<string, string?>? runningProcessChecker = null,
        string language = "zh-CN")
    {
        var reg = registry ?? LauncherWorkshopRegistry.Default();

        if (string.Equals(kind, "plugin", StringComparison.OrdinalIgnoreCase))
        {
            string pluginsRoot = userPluginsRootOverride ?? LauncherPluginHost.UserPluginRoot();
            string candidate = Path.Combine(pluginsRoot, LauncherPaths.SafeSegment(id));
            if (LauncherPaths.TryResolveInside(pluginsRoot, candidate, out string resolved) && Directory.Exists(resolved))
            {
                LauncherPaths.DeleteTree(resolved);
            }
            reg.Remove("plugin", id);
            LauncherLog.Write("workshop", $"Uninstalled plugin {id}");
            return new WorkshopOperationResult(true, Loc(language,
                $"已卸载插件「{id}」。",
                $"已解除安裝外掛「{id}」。",
                $"Uninstalled plugin \"{id}\".",
                $"プラグイン「{id}」をアンインストールしました。"));
        }

        var records = reg.FindAll("mod", id);
        if (records.Count == 0)
            return new WorkshopOperationResult(false, Loc(language,
                "未找到该 Mod 的安装记录。",
                "找不到該 Mod 的安裝記錄。",
                "No installation record found for this mod.",
                "この Mod のインストール記録が見つかりません。"));

        int removed = 0;
        foreach (var rec in records)
        {
            var res = UninstallModRecord(rec, reg, runningProcessChecker, language);
            if (!res.Ok)
                return res;
            removed++;
        }

        LauncherLog.Write("workshop", $"Uninstalled mod {id} across {removed} repo(s)");
        return new WorkshopOperationResult(true, Loc(language,
            $"已卸载 Mod「{id}」。",
            $"已解除安裝 Mod「{id}」。",
            $"Uninstalled mod \"{id}\".",
            $"Mod「{id}」をアンインストールしました。"));
    }

    /// <summary>
    /// Automatically migrates tracked Workshop &amp; local Mods from older builds of the SAME repository
    /// when a new version/build is deployed, preserving enabled/disabled state and proxy DLL conflict protection.
    /// Never throws into repository installation if an individual file is locked or missing.
    /// </summary>
    internal static ModMigrationSummary MigrateModsOnRepoUpgrade(
        InstalledBuild newBuild,
        LauncherWorkshopRegistry? registry = null,
        Func<string, string?>? runningProcessChecker = null)
    {
        if (string.IsNullOrWhiteSpace(newBuild.Repo) ||
            string.IsNullOrWhiteSpace(newBuild.Directory) ||
            !Directory.Exists(newBuild.Directory))
        {
            return new ModMigrationSummary(0, 0, [], []);
        }

        var reg = registry ?? LauncherWorkshopRegistry.Default();
        var repoMods = reg.FindByRepo(newBuild.Repo);
        if (repoMods.Count == 0)
            return new ModMigrationSummary(0, 0, [], []);

        string newDirFull = LauncherWorkshopRegistry.NormalizePath(newBuild.Directory);
        var migratedNames = new List<string>();
        var warnings = new List<string>();
        int migrated = 0;
        int skipped = 0;

        string? lockedProc = CheckRunningProcess(newDirFull, newBuild.FileName, runningProcessChecker);
        if (!string.IsNullOrEmpty(lockedProc))
        {
            string warn = $"跳过迁移 {newBuild.Repo} 的 Mod：检测到进程 {lockedProc} 正在运行。";
            LauncherLog.Write("workshop", warn);
            warnings.Add(warn);
            return new ModMigrationSummary(0, repoMods.Count, migratedNames, warnings);
        }

        // Group by (Id, SourceType) so we migrate the latest record for each distinct mod.
        var groups = repoMods.GroupBy(r => $"{r.Id}|{r.SourceType}", StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            // Already recorded for this exact new build directory? Nothing to migrate.
            if (group.Any(r => LauncherWorkshopRegistry.MatchesBuildPath(r.InstalledPath, newDirFull)))
                continue;

            var sourceRec = group
                .OrderByDescending(r => r.InstalledAt, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(IsRecordPresentOnDisk);
            if (sourceRec is null)
                continue;

            // appdata-mods lives outside version directories; just update version metadata.
            if (string.Equals(sourceRec.InstallLayout, LauncherWorkshopCatalogParser.LayoutAppDataMods, StringComparison.OrdinalIgnoreCase))
            {
                var updated = CloneRecord(sourceRec);
                updated.TargetVersion = newBuild.Version;
                updated.TargetBuildId = newBuild.BuildId;
                reg.ReplaceRecord(sourceRec, updated);
                continue;
            }

            try
            {
                var (ok, warnMsg, newRecord) = MigrateSingleModRecord(sourceRec, newBuild, newDirFull);
                if (ok && newRecord is not null)
                {
                    reg.ReplaceRecord(sourceRec, newRecord);
                    migrated++;
                    migratedNames.Add(newRecord.EffectiveDisplayName);
                    LauncherLog.Write("workshop",
                        $"Migrated mod {newRecord.Id} ({(newRecord.Enabled ? "enabled" : "disabled")}) -> {newBuild.Repo} ({newBuild.Version})");
                }
                else
                {
                    skipped++;
                    if (!string.IsNullOrWhiteSpace(warnMsg))
                    {
                        warnings.Add(warnMsg);
                        LauncherLog.Write("workshop", warnMsg);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                skipped++;
                string warn = $"迁移 Mod {sourceRec.Id} 到 {newBuild.Repo} ({newBuild.Version}) 失败：{error.Message}";
                warnings.Add(warn);
                LauncherLog.Write("workshop", warn);
            }
        }

        return new ModMigrationSummary(migrated, skipped, migratedNames, warnings);
    }

    private static (bool Ok, string Warning, WorkshopInstalledRecord? Record) MigrateSingleModRecord(
        WorkshopInstalledRecord sourceRec,
        InstalledBuild newBuild,
        string newDirFull)
    {
        string oldRoot = Path.GetFullPath(sourceRec.InstalledPath);
        bool oldRootIsModsSubdir = string.Equals(
            Path.GetFileName(oldRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            "mods",
            StringComparison.OrdinalIgnoreCase);

        bool targetUsesProxy = ShouldUseProxyLayout(sourceRec.InstallLayout, newBuild.Repo, newDirFull);

        // Build copy plan first so proxy conflicts abort cleanly before copying anything.
        var copyPlan = new List<(string SrcFull, string DstFull, string CanonicalRel, string ActualRel, bool IsDisabled, string? Sha256)>();
        var disabledSet = new HashSet<string>(sourceRec.DisabledFiles, StringComparer.OrdinalIgnoreCase);

        foreach (string rawRel in sourceRec.Files)
        {
            if (string.IsNullOrWhiteSpace(rawRel))
                continue;
            string rel = rawRel.Replace('\\', '/').TrimStart('/');
            bool isProxy = IsProxyRelativePath(rel, sourceRec.ProxyFiles);
            if (isProxy && !targetUsesProxy)
                continue;

            bool isDisabled = !sourceRec.Enabled &&
                (disabledSet.Contains(rel + DisabledSuffix) ||
                 (!File.Exists(Path.Combine(oldRoot, rel.Replace('/', Path.DirectorySeparatorChar))) &&
                  File.Exists(Path.Combine(oldRoot, (rel + DisabledSuffix).Replace('/', Path.DirectorySeparatorChar)))));

            string srcRel = isDisabled ? rel + DisabledSuffix : rel;
            if (!LauncherPaths.TryResolveFileInside(oldRoot, srcRel.Replace('/', Path.DirectorySeparatorChar), out string srcFull))
                continue;

            string canonicalDestRel = oldRootIsModsSubdir && !rel.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) && !isProxy
                ? "mods/" + rel
                : rel;
            string actualDestRel = isDisabled ? canonicalDestRel + DisabledSuffix : canonicalDestRel;

            if (!LauncherPaths.TryResolveInside(newDirFull, actualDestRel.Replace('/', Path.DirectorySeparatorChar), out string dstFull) ||
                LauncherPaths.HasReparsePoint(newDirFull, Path.GetDirectoryName(dstFull) ?? newDirFull))
                continue;

            string fileSha = ComputeFileSha256(srcFull);

            // Proxy conflict check on the new build directory!
            if (isProxy)
            {
                string activeProxyFull = Path.Combine(newDirFull, canonicalDestRel.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(activeProxyFull))
                {
                    sourceRec.FileHashes.TryGetValue(rel, out string? trackedSha);
                    if (!IsOwnedProxyFile(activeProxyFull, sourceRec.ProxyMarker, trackedSha, fileSha))
                    {
                        return (false,
                            $"迁移 Mod {sourceRec.Id} 到 {newBuild.Repo} ({newBuild.Version}) 时跳过：检测到第三方代理文件 {Path.GetFileName(canonicalDestRel)}。",
                            null);
                    }
                }
            }

            copyPlan.Add((srcFull, dstFull, canonicalDestRel, actualDestRel, isDisabled, fileSha));
        }

        if (copyPlan.Count == 0)
            return (false, $"迁移 Mod {sourceRec.Id} 时未找到可复制的已追踪文件。", null);

        var newFiles = new List<string>(copyPlan.Count);
        var newDisabled = new List<string>();
        var newHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in copyPlan)
        {
            string? parent = Path.GetDirectoryName(entry.DstFull);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.Copy(entry.SrcFull, entry.DstFull, overwrite: true);
            newFiles.Add(entry.CanonicalRel);
            if (entry.IsDisabled)
                newDisabled.Add(entry.ActualRel);
            if (!string.IsNullOrEmpty(entry.Sha256))
                newHashes[entry.CanonicalRel] = entry.Sha256;
        }

        var migratedRec = CloneRecord(sourceRec);
        migratedRec.TargetVersion = newBuild.Version;
        migratedRec.TargetBuildId = newBuild.BuildId;
        migratedRec.InstalledPath = newDirFull;
        migratedRec.Files = newFiles;
        migratedRec.DisabledFiles = newDisabled;
        migratedRec.FileHashes = newHashes;
        migratedRec.InstalledAt = DateTimeOffset.UtcNow.ToString("O");
        return (true, string.Empty, migratedRec);
    }

    private static WorkshopInstalledRecord CloneRecord(WorkshopInstalledRecord src) => new()
    {
        Id = src.Id,
        Kind = src.Kind,
        SourceType = src.SourceType,
        DisplayName = src.DisplayName,
        Version = src.Version,
        Sha256 = src.Sha256,
        TargetRepo = src.TargetRepo,
        TargetVersion = src.TargetVersion,
        TargetBuildId = src.TargetBuildId,
        InstalledPath = src.InstalledPath,
        Files = [.. src.Files],
        FileHashes = new Dictionary<string, string>(src.FileHashes, StringComparer.OrdinalIgnoreCase),
        Enabled = src.Enabled,
        DisabledFiles = [.. src.DisabledFiles],
        InstallLayout = src.InstallLayout,
        ProxyFiles = [.. src.ProxyFiles],
        ProxyMarker = src.ProxyMarker,
        ConfigPath = src.ConfigPath,
        InstalledAt = src.InstalledAt,
    };

    private static WorkshopOperationResult DeployModPackageToTarget(
        string packagePath,
        string packageFileName,
        string packageSha256,
        string id,
        string displayName,
        string version,
        string sourceType,
        string installLayout,
        IReadOnlyList<string> proxyFiles,
        string proxyMarker,
        string configPath,
        ModTargetBuild target,
        LauncherWorkshopRegistry registry,
        Func<string, string?>? runningProcessChecker,
        string language)
    {
        string layout = LauncherWorkshopCatalogParser.NormalizeInstallLayout(installLayout);
        bool isAppDataMods = string.Equals(layout, LauncherWorkshopCatalogParser.LayoutAppDataMods, StringComparison.OrdinalIgnoreCase);

        string baseDir = isAppDataMods
            ? ResolveAppDataModsDir(target.Repo, id)
            : target.Directory;

        string? running = CheckRunningProcess(target.Directory, target.FileName, runningProcessChecker);
        if (!string.IsNullOrEmpty(running))
        {
            return new WorkshopOperationResult(
                false,
                FormatProcessLocked(language, target.Repo, running),
                baseDir,
                ProcessLocked: true);
        }

        LauncherPaths.EnsureDir(baseDir);
        string baseFull = Path.GetFullPath(baseDir);
        var deployMode = ResolveDeployMode(layout, target.Repo, baseFull);
        bool useProxy = deployMode == ResolvedModDeployMode.ProxyRoot;
        var previous = registry.FindForTarget("mod", id, target.Repo, baseFull);
        var proxySet = new HashSet<string>(proxyFiles, StringComparer.OrdinalIgnoreCase);

        // Stage extraction plan into a temporary folder first so we can verify hashes & proxy conflicts BEFORE touching target!
        string stagingDir = LauncherPaths.EnsureDir(Path.Combine(LauncherPaths.CacheDir, "workshop-staging"));
        string tempStage = Path.Combine(stagingDir, $"stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStage);

        try
        {
            var plannedFiles = new List<(string StagedPath, string TargetRel, bool IsProxy, string Sha256)>();

            if (packageFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                BuildZipDeployPlan(
                    packagePath,
                    tempStage,
                    deployMode,
                    proxySet,
                    plannedFiles);
            }
            else
            {
                string safeFile = Path.GetFileName(packageFileName);
                if (string.IsNullOrWhiteSpace(safeFile) || safeFile.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    return new WorkshopOperationResult(false, "Mod 文件名不安全。");

                bool isProxyFile = useProxy && proxySet.Contains(safeFile);
                string rel = deployMode switch
                {
                    ResolvedModDeployMode.AppDataMods => safeFile,
                    ResolvedModDeployMode.ProxyRoot => safeFile,
                    ResolvedModDeployMode.DllLoaderDir => "DLL_Loader/dlls/" + safeFile,
                    _ => "mods/" + safeFile,
                };
                string staged = Path.Combine(tempStage, safeFile);
                File.Copy(packagePath, staged, overwrite: true);
                plannedFiles.Add((staged, rel, isProxyFile, ComputeFileSha256(staged)));
            }

            if (plannedFiles.Count == 0)
            {
                return new WorkshopOperationResult(false, Loc(language,
                    "压缩包中没有适用于该仓库布局的 Mod 文件。",
                    "壓縮檔中沒有適用於該倉庫佈局的 Mod 檔案。",
                    "Archive contains no mod files matching this repository layout.",
                    "このリポジトリ配置に適用できる Mod ファイルがアーカイブ内にありません。"));
            }

            // Preflight: validate paths & proxy conflict BEFORE modifying anything on disk!
            foreach (var pf in plannedFiles)
            {
                if (!LauncherPaths.TryResolveInside(baseFull, pf.TargetRel.Replace('/', Path.DirectorySeparatorChar), out string resolvedDest))
                    return new WorkshopOperationResult(false, $"Mod 目标路径校验失败：{pf.TargetRel}");
                if (LauncherPaths.HasReparsePoint(baseFull, Path.GetDirectoryName(resolvedDest) ?? baseFull))
                    return new WorkshopOperationResult(false, $"目标目录包含不安全的符号链接：{pf.TargetRel}");

                if (pf.IsProxy && File.Exists(resolvedDest))
                {
                    string? trackedSha = null;
                    previous?.FileHashes.TryGetValue(pf.TargetRel, out trackedSha);
                    if (!IsOwnedProxyFile(resolvedDest, proxyMarker, trackedSha, pf.Sha256))
                    {
                        string conflict = FormatProxyConflict(language, Path.GetFileName(pf.TargetRel), target.Repo);
                        LauncherLog.Write("workshop", $"Proxy conflict blocked for {id} in {target.Repo}: {resolvedDest}");
                        return new WorkshopOperationResult(false, conflict, baseFull, ProxyConflict: true);
                    }
                }
            }

            // Clean up previously tracked files for this exact target build (safe proxy check inside CleanupTrackedModFiles).
            bool preserveDisabledState = previous is not null && !previous.Enabled;
            if (previous is not null)
                CleanupTrackedModFiles(previous);

            // Commit staged files atomically per file.
            var trackedRelFiles = new List<string>(plannedFiles.Count);
            var disabledRelFiles = new List<string>();
            var fileHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var deployedProxyNames = new List<string>();

            foreach (var pf in plannedFiles)
            {
                bool writeDisabled = preserveDisabledState && IsToggleableDll(pf.TargetRel);
                string actualRel = writeDisabled ? pf.TargetRel + DisabledSuffix : pf.TargetRel;
                string destFull = Path.Combine(baseFull, actualRel.Replace('/', Path.DirectorySeparatorChar));
                string? destParent = Path.GetDirectoryName(destFull);
                if (!string.IsNullOrEmpty(destParent))
                    Directory.CreateDirectory(destParent);
                File.Copy(pf.StagedPath, destFull, overwrite: true);

                trackedRelFiles.Add(pf.TargetRel);
                if (writeDisabled)
                    disabledRelFiles.Add(actualRel);
                fileHashes[pf.TargetRel] = pf.Sha256;
                if (pf.IsProxy)
                {
                    string pName = Path.GetFileName(pf.TargetRel);
                    if (!deployedProxyNames.Contains(pName, StringComparer.OrdinalIgnoreCase))
                        deployedProxyNames.Add(pName);
                }
            }

            var modRecord = new WorkshopInstalledRecord
            {
                Id = id,
                Kind = "mod",
                SourceType = sourceType,
                DisplayName = displayName,
                Version = version,
                Sha256 = packageSha256,
                TargetRepo = target.Repo,
                TargetVersion = target.Version,
                TargetBuildId = target.BuildId,
                InstalledPath = baseFull,
                Files = trackedRelFiles,
                FileHashes = fileHashes,
                Enabled = !preserveDisabledState,
                DisabledFiles = disabledRelFiles,
                InstallLayout = layout,
                ProxyFiles = deployedProxyNames.Count > 0 ? deployedProxyNames : [.. proxyFiles],
                ProxyMarker = proxyMarker,
                ConfigPath = LauncherWorkshopCatalogParser.NormalizeSafeConfigPathToken(configPath),
                InstalledAt = DateTimeOffset.UtcNow.ToString("O"),
            };

            if (previous is not null)
                registry.ReplaceRecord(previous, modRecord);
            else
                registry.Upsert(modRecord);

            LauncherLog.Write("workshop",
                $"Deployed mod {id} ({version}, layout={layout}, proxy={useProxy}, {trackedRelFiles.Count} files) -> {target.Repo} ({baseFull})");

            return new WorkshopOperationResult(true, Loc(language,
                $"Mod「{displayName}」已安装至 {target.Repo}。",
                $"Mod「{displayName}」已安裝至 {target.Repo}。",
                $"Mod \"{displayName}\" installed to {target.Repo}.",
                $"Mod「{displayName}」を {target.Repo} にインストールしました。"), baseFull, modRecord);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            LauncherLog.Write("workshop", $"Deploy mod {id} to {target.Repo} failed: {error.Message}");
            return new WorkshopOperationResult(false, Loc(language,
                $"部署到 {target.Repo} 失败：{error.Message}",
                $"部署到 {target.Repo} 失敗：{error.Message}",
                $"Deploy to {target.Repo} failed: {error.Message}",
                $"{target.Repo} への配置に失敗しました：{error.Message}"), baseFull);
        }
        finally
        {
            LauncherPaths.DeleteTree(tempStage);
        }
    }

    private static void BuildZipDeployPlan(
        string zipPath,
        string tempStage,
        ResolvedModDeployMode deployMode,
        HashSet<string> proxySet,
        List<(string StagedPath, string TargetRel, bool IsProxy, string Sha256)> plannedFiles)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var validEntries = new List<(ZipArchiveEntry Entry, string NormName)>();
        long totalUncompressed = 0;

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;
            string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (norm.Length == 0 || norm.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
                continue;
            totalUncompressed += entry.Length;
            if (totalUncompressed > MaxPackageBytes * 2)
                throw new InvalidDataException("压缩包解压后体积超出安全上限。");
            validEntries.Add((entry, norm));
        }

        bool hasModsFolder = validEntries.Any(e => e.NormName.StartsWith("mods/", StringComparison.OrdinalIgnoreCase));
        bool hasProxyFolder = validEntries.Any(e => e.NormName.StartsWith("proxy/", StringComparison.OrdinalIgnoreCase));

        var seenRel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int stageIdx = 0;

        foreach (var (entry, norm) in validEntries)
        {
            string? targetRel = null;
            bool isProxy = false;

            switch (deployMode)
            {
                case ResolvedModDeployMode.AppDataMods:
                {
                    if (norm.StartsWith("proxy/", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (hasModsFolder && !norm.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string stripped = norm.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)
                        ? norm["mods/".Length..]
                        : norm;
                    if (string.IsNullOrWhiteSpace(stripped) || proxySet.Contains(Path.GetFileName(stripped)))
                        continue;
                    targetRel = stripped;
                    break;
                }
                case ResolvedModDeployMode.NativeModsDir:
                {
                    if (norm.StartsWith("proxy/", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (hasModsFolder)
                    {
                        if (!norm.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                            continue;
                        targetRel = norm;
                    }
                    else
                    {
                        string fileName = Path.GetFileName(norm);
                        if (proxySet.Contains(fileName) && !norm.Contains('/'))
                            continue;
                        targetRel = "mods/" + norm;
                    }
                    break;
                }
                case ResolvedModDeployMode.DllLoaderDir:
                {
                    if (norm.StartsWith("proxy/", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (hasModsFolder)
                    {
                        if (!norm.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                            continue;
                        string stripped = norm["mods/".Length..];
                        if (string.IsNullOrWhiteSpace(stripped))
                            continue;
                        targetRel = "DLL_Loader/dlls/" + stripped;
                    }
                    else
                    {
                        string fileName = Path.GetFileName(norm);
                        if (proxySet.Contains(fileName) && !norm.Contains('/'))
                            continue;
                        targetRel = "DLL_Loader/dlls/" + norm;
                    }
                    break;
                }
                case ResolvedModDeployMode.ProxyRoot:
                {
                    if (hasProxyFolder)
                    {
                        // Unified archive with dedicated standalone proxy/ folder (e.g. proxy/winmm.dll):
                        // deploy ONLY proxy/* directly to repo root, skipping mods/* and root metadata files.
                        if (!norm.StartsWith("proxy/", StringComparison.OrdinalIgnoreCase))
                            continue;
                        string stripped = norm["proxy/".Length..];
                        if (string.IsNullOrWhiteSpace(stripped))
                            continue;
                        targetRel = stripped;
                        isProxy = proxySet.Count == 0
                            ? stripped.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !stripped.Contains('/')
                            : proxySet.Contains(Path.GetFileName(stripped)) && !stripped.Contains('/');
                    }
                    else if (hasModsFolder)
                    {
                        // Archive has mods/* + root proxy DLL (no proxy/ folder).
                        string fileName = Path.GetFileName(norm);
                        if (!norm.Contains('/') && proxySet.Contains(fileName))
                        {
                            targetRel = norm;
                            isProxy = true;
                        }
                        else if (norm.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                        {
                            targetRel = norm;
                        }
                    }
                    else
                    {
                        // Flat proxy-root archive.
                        string fileName = Path.GetFileName(norm);
                        bool matchesProxy = !norm.Contains('/') && proxySet.Contains(fileName);
                        targetRel = norm;
                        isProxy = matchesProxy;
                    }
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(targetRel))
                continue;

            string cleanRel = targetRel.Replace('\\', '/').TrimStart('/');
            if (cleanRel.Length == 0 || !seenRel.Add(cleanRel))
                continue;

            string stagedFile = Path.Combine(tempStage, $"{stageIdx++}-{Path.GetFileName(cleanRel)}");
            if (!LauncherPaths.TryResolveInside(tempStage, stagedFile, out string resolvedStage))
                throw new InvalidDataException($"压缩包包含非法路径：{entry.FullName}");

            entry.ExtractToFile(resolvedStage, overwrite: true);
            plannedFiles.Add((resolvedStage, cleanRel, isProxy, ComputeFileSha256(resolvedStage)));
        }
    }

    private static async Task<(bool Ok, string Error, string Sha256)> DownloadAndVerifyAsync(
        Uri uri,
        string tempFile,
        string? expectedSha256,
        IProgress<double>? progress,
        CancellationToken cancellation,
        HttpClient? httpClientOverride,
        string language)
    {
        var client = httpClientOverride ?? LauncherHttpAccess.Client;
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long? contentLength = response.Content.Headers.ContentLength;
        if (contentLength is > MaxPackageBytes)
        {
            return (false, Loc(language,
                "安装包体积超过安全上限（128 MB）。",
                "安裝包體積超過安全上限（128 MB）。",
                "Package exceeds the 128 MB safety limit.",
                "パッケージサイズが 128 MB の安全上限を超えています。"), string.Empty);
        }

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        await using (var remote = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false))
        await using (var local = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            byte[] buffer = new byte[81920];
            int read;
            while ((read = await remote.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > MaxPackageBytes)
                {
                    return (false, Loc(language,
                        "安装包体积超过安全上限（128 MB）。",
                        "安裝包體積超過安全上限（128 MB）。",
                        "Package exceeds the 128 MB safety limit.",
                        "パッケージサイズが 128 MB の安全上限を超えています。"), string.Empty);
                }
                sha.AppendData(buffer, 0, read);
                await local.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                if (contentLength is > 0)
                    progress?.Report(Math.Clamp((double)total / contentLength.Value, 0.0, 0.90));
            }
        }

        string actualHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        if (!string.IsNullOrEmpty(expectedSha256) &&
            !string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return (false, Loc(language,
                "安装包 SHA-256 校验失败，已中止导入。",
                "安裝包 SHA-256 校驗失敗，已中止匯入。",
                "Package SHA-256 verification failed; installation aborted.",
                "パッケージの SHA-256 検証に失敗したため中止しました。"), string.Empty);
        }

        return (true, string.Empty, actualHash);
    }

    internal static string ResolveModDestination(string? repoId, string itemId)
    {
        if (!string.IsNullOrWhiteSpace(repoId))
        {
            var installed = LauncherInstalledBuilds.Load()
                .FirstOrDefault(b => string.Equals(b.Repo, repoId, StringComparison.OrdinalIgnoreCase) && Directory.Exists(b.Directory));
            if (installed is not null)
                return installed.Directory;
        }
        return Path.Combine(LauncherPaths.DownloadDir, "workshop-mods", LauncherPaths.SafeSegment(itemId));
    }

    internal static List<string> ExtractZipSafely(string zipPath, string destinationRoot)
    {
        var tracked = new List<string>();
        using var archive = ZipFile.OpenRead(zipPath);
        long totalUncompressed = 0;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;
            totalUncompressed += entry.Length;
            if (totalUncompressed > MaxPackageBytes * 2)
                throw new InvalidDataException("压缩包解压后体积超出安全上限。");
            string candidate = Path.Combine(destinationRoot, entry.FullName);
            if (!LauncherPaths.TryResolveInside(destinationRoot, candidate, out string resolved))
                throw new InvalidDataException($"压缩包包含非法路径：{entry.FullName}");
            string? dir = Path.GetDirectoryName(resolved);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            entry.ExtractToFile(resolved, overwrite: true);
            string relative = Path.GetRelativePath(destinationRoot, resolved).Replace('\\', '/');
            tracked.Add(relative);
        }
        return tracked;
    }

    private static void CleanupTrackedModFiles(WorkshopInstalledRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.InstalledPath) || !Directory.Exists(record.InstalledPath))
            return;

        string rootFull = Path.GetFullPath(record.InstalledPath);
        var toRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rel in record.Files)
        {
            if (string.IsNullOrWhiteSpace(rel))
                continue;
            string norm = rel.Replace('\\', '/');
            toRemove.Add(norm);
            if (IsToggleableDll(norm))
                toRemove.Add(norm + DisabledSuffix);
        }
        foreach (string rel in record.DisabledFiles)
        {
            if (!string.IsNullOrWhiteSpace(rel))
                toRemove.Add(rel.Replace('\\', '/'));
        }

        foreach (string rel in toRemove)
        {
            string candidate = Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!LauncherPaths.TryResolveInside(rootFull, candidate, out string resolved))
                continue;
            if (!File.Exists(resolved) || LauncherPaths.HasReparsePoint(rootFull, resolved))
                continue;

            string canonicalRel = rel.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase)
                ? rel[..^DisabledSuffix.Length]
                : rel;

            // Never delete a third-party proxy DLL (e.g. if user replaced winmm.dll with MFG Unlocker).
            if (IsProxyRelativePath(canonicalRel, record.ProxyFiles))
            {
                record.FileHashes.TryGetValue(canonicalRel, out string? trackedSha);
                if (!IsOwnedProxyFile(resolved, record.ProxyMarker, trackedSha))
                {
                    LauncherLog.Write("workshop", $"Skipped deleting third-party proxy file during cleanup: {resolved}");
                    continue;
                }
            }

            File.Delete(resolved);
            PruneEmptyParents(Path.GetDirectoryName(resolved), rootFull);
        }
    }

    private static void PruneEmptyParents(string? dir, string stopAtRoot)
    {
        while (!string.IsNullOrWhiteSpace(dir))
        {
            string full = Path.GetFullPath(dir);
            if (string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), stopAtRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                break;
            if (!Directory.Exists(full) || Directory.EnumerateFileSystemEntries(full).Any())
                break;
            try { Directory.Delete(full); } catch { break; }
            dir = Path.GetDirectoryName(full);
        }
    }

    private static bool TryResolveExistingRelative(string rootFull, string rel, out string resolved)
    {
        resolved = string.Empty;
        if (string.IsNullOrWhiteSpace(rel))
            return false;
        string candidate = Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar));
        return LauncherPaths.TryResolveInside(rootFull, candidate, out resolved) && File.Exists(resolved);
    }

    private static bool IsToggleableDll(string relativePath) =>
        !string.IsNullOrWhiteSpace(relativePath) &&
        relativePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    private static bool IsProxyRelativePath(string relativePath, IReadOnlyList<string> proxyFiles)
    {
        if (proxyFiles.Count == 0 || string.IsNullOrWhiteSpace(relativePath))
            return false;
        string norm = relativePath.Replace('\\', '/').TrimStart('/');
        // Proxy files live at the root of the repo build directory (not under mods/).
        if (norm.Contains('/'))
            return false;
        return proxyFiles.Any(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase));
    }

    private static string? CheckRunningProcess(string? repoDir, string? expectedExeName, Func<string, string?>? customChecker)
    {
        if (string.IsNullOrWhiteSpace(repoDir))
            return null;
        return customChecker is not null
            ? customChecker(repoDir)
            : FindRunningProcessLockingRepo(repoDir, expectedExeName);
    }

    private static void RollbackMoves(List<(string From, string To)> moved)
    {
        for (int i = moved.Count - 1; i >= 0; i--)
        {
            try
            {
                if (File.Exists(moved[i].To) && !File.Exists(moved[i].From))
                    File.Move(moved[i].To, moved[i].From, overwrite: false);
            }
            catch
            {
                // Best-effort rollback.
            }
        }
    }

    internal static string ComputeFileSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string FormatProcessLocked(string language, string repo, string procName) => Loc(language,
        $"检测到 {procName} 正在运行（{repo}），请先关闭游戏再操作 Mod。",
        $"偵測到 {procName} 正在執行（{repo}），請先關閉遊戲再操作 Mod。",
        $"{procName} is currently running ({repo}). Close the game before modifying mods.",
        $"{procName} が実行中です（{repo}）。Mod を変更する前にゲームを終了してください。");

    private static string FormatProxyConflict(string language, string proxyFile, string repo) => Loc(language,
        $"在 {repo} 中检测到第三方代理文件「{proxyFile}」（可能来自其他解锁器或工具），为避免破坏现有组件已取消覆盖。",
        $"在 {repo} 中偵測到第三方代理檔案「{proxyFile}」（可能來自其他解鎖器或工具），為避免破壞現有元件已取消覆蓋。",
        $"Detected a third-party proxy \"{proxyFile}\" in {repo}. Overwrite aborted to protect existing tools.",
        $"{repo} にサードパーティ製プロキシ「{proxyFile}」が見つかったため、上書きを中止しました。");

    private static string BuildBatchSummary(
        string language,
        string displayName,
        int installed,
        int uninstalled,
        int failed,
        IReadOnlyList<ModRepoOperationDetail> details)
    {
        if (failed > 0 && installed == 0 && uninstalled == 0)
        {
            var firstErr = details.FirstOrDefault(d => !d.Ok)?.Message;
            return !string.IsNullOrWhiteSpace(firstErr)
                ? firstErr
                : Loc(language, $"「{displayName}」操作失败。", $"「{displayName}」操作失敗。", $"Operation failed for \"{displayName}\".", $"「{displayName}」の操作に失敗しました。");
        }

        var parts = new List<string>();
        if (installed > 0)
            parts.Add(Loc(language, $"已安装/更新 {installed} 个仓库", $"已安裝/更新 {installed} 個倉庫", $"Installed/updated {installed} repo(s)", $"{installed} 件のリポジトリに導入/更新"));
        if (uninstalled > 0)
            parts.Add(Loc(language, $"已卸载 {uninstalled} 个仓库", $"已解除安裝 {uninstalled} 個倉庫", $"Uninstalled {uninstalled} repo(s)", $"{uninstalled} 件のリポジトリから削除"));
        if (failed > 0)
        {
            string? firstErr = details.FirstOrDefault(d => !d.Ok)?.Message;
            parts.Add(Loc(language,
                $"失败 {failed} 项（{firstErr}）",
                $"失敗 {failed} 項（{firstErr}）",
                $"{failed} failed ({firstErr})",
                $"{failed} 件失敗（{firstErr}）"));
        }
        return $"「{displayName}」" + string.Join(" · ", parts);
    }

    private static string Loc(string language, string zhCn, string zhTw, string en, string ja) =>
        language.ToLowerInvariant() switch
        {
            "zh-hant" or "zh-tw" => zhTw,
            "en" => en,
            "ja" => ja,
            _ => zhCn,
        };
}
