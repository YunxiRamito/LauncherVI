using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LauncherVI.Updates;

public sealed record PendingUpdateRecord(
    int Schema,
    string NewVersion,
    string PreviousVersion,
    string BackupDirectory,
    IReadOnlyList<string> CreatedFiles,
    IReadOnlyList<string> PrunedDirectories,
    string AppliedAtUtc,
    int BootAttempts,
    int MaxCrashBoots,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? InstallDirectory = null)
{
    // Absent on pre-journal updates, which are already in the observation period.
    public bool RecoveryRequired { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BootSessionId { get; init; }
    public IReadOnlyDictionary<string, string>? CreatedFileHashes { get; init; }
    public IReadOnlyDictionary<string, string>? BackupHashes { get; init; }
}

public sealed record RollbackStateRecord(
    string BlockedVersion,
    string RolledBackToVersion,
    string RolledBackAtUtc,
    string Reason);

internal sealed record PendingRollbackResult(
    string InstallDirectory,
    string FromVersion,
    string ToVersion,
    string RollbackStatePath,
    string? CrashReceiptPath);

/// <summary>
/// Post-update crash auto-rollback watchdog state store and rollback executor.
/// Manages <c>pending-update.json</c>, <c>rollback-state.json</c>, and sanitized
/// rollback crash receipts under <c>.launchervi-update-runtime</c>.
/// </summary>
public static class UpdateWatchdog
{
    /// <summary>
    /// 启动尝试次数的合理上限。默认 <c>MaxCrashBoots = 2</c>，1000 已经远超任何真实场景；
    /// 超过就说明 pending 记录被手改或写坏了，按无效处理，而不是让计数溢出。
    /// </summary>
    internal const int MaxReasonableBootAttempts = 1000;

    public const string PendingUpdateFileName = "pending-update.json";
    public const string RollbackStateFileName = "rollback-state.json";
    public const string CrashQueueDirectoryName = "crash-queue";
    public const string UpdateHelperLogFileName = "update-helper.log";

    public static bool WaitForInstallLockRelease(string installDirectory, TimeSpan timeout) =>
        WaitForInstallLockRelease(installDirectory, timeout, out _);

    public static bool WaitForInstallLockRelease(string installDirectory, TimeSpan timeout, out bool waited) =>
        UpdateInstallTransaction.WaitForInstallLockRelease(installDirectory, timeout, out waited);

    public static void CleanupReplacedArtifacts(string installDirectory) =>
        UpdateInstallTransaction.CleanupReplacedArtifacts(installDirectory);
    public const string PromotionDelayEnvVar = "LAUNCHER_VI_PROMOTE_MS";
    public const int DefaultMaxCrashBoots = 2;
    public const int DefaultPromotionDelayMs = 15_000;
    private const int MaxStateFileBytes = 512 * 1024;
    private const int MaxPendingFileBytes = 16 * 1024 * 1024;
    private const int MaxCrashPayloadBytes = 32 * 1024;
    private const int MaxQueuedCrashFiles = 10;
    private static readonly TimeSpan CrashQueueRetention = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly Regex RollbackDirNamePattern = new(
        @"\A\.launchervi-rollback-[a-z0-9][a-z0-9._-]{0,63}\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WinUserPathWithSep = new(
        @"([A-Za-z]:[\\/]+Users[\\/]+)([^\\/\r\n""'<>|*?:]+)(?=[\\/])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WinUserPathEnd = new(
        @"([A-Za-z]:[\\/]+Users[\\/]+)([^\\/\s""'<>|*?:,;)[\]]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WinDocsPathWithSep = new(
        @"([A-Za-z]:[\\/]+Documents and Settings[\\/]+)([^\\/\r\n""'<>|*?:]+)(?=[\\/])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WinDocsPathEnd = new(
        @"([A-Za-z]:[\\/]+Documents and Settings[\\/]+)([^\\/\s""'<>|*?:,;)[\]]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnixHomePath = new(
        @"(/home/|/Users/)([^\\/\s""'<>|*?:,;()[\]]+)",
        RegexOptions.Compiled);

    private static readonly Regex UrlCredentials = new(
        @"(\bhttps?://)([^/\s@:]+:[^/\s@]+)@",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BearerToken = new(
        @"(\bBearer\s+)[A-Za-z0-9._~+/=-]{6,}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BasicToken = new(
        @"(\bBasic\s+)[A-Za-z0-9+/=]{6,}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AuthHeader = new(
        @"(\bAuthorization\s*[:=]\s*)(?!Bearer\s+<redacted>|Basic\s+<redacted>)[^\r\n,;]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JwtToken = new(
        @"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b",
        RegexOptions.Compiled);

    private static readonly Regex CookieHeader = new(
        @"(\b(?:Set-)?Cookie\s*[:=]\s*)[^\r\n]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KnownSecretPrefix = new(
        @"\b(?:cfat_[A-Za-z0-9_-]{10,}|gh[pousr]_[A-Za-z0-9_]{16,}|github_pat_[A-Za-z0-9_]{16,}|sk-[A-Za-z0-9_-]{16,})\b",
        RegexOptions.Compiled);

    private static readonly Regex SecretAssignment = new(
        @"(\b(?:access_?token|refresh_?token|id_?token|auth_?token|api_?key|apikey|secret_?key|client_?secret|private_?key|session_?id|password|passwd|pwd|secret|token)\b[""']?\s*[:=]\s*[""']?)([^\s""'&,;}\r\n<>]{4,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EmailPattern = new(
        @"\b[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9.-]{1,253}\.[A-Za-z]{2,24}\b",
        RegexOptions.Compiled);

    public static string GetPendingUpdatePath(string installDirectory) =>
        Path.Combine(UpdateHelperStaging.GetRuntimeRoot(installDirectory), PendingUpdateFileName);

    public static string GetRollbackStatePath(string installDirectory) =>
        Path.Combine(UpdateHelperStaging.GetRuntimeRoot(installDirectory), RollbackStateFileName);

    public static string GetCrashQueueDirectory(string installDirectory) =>
        Path.Combine(UpdateHelperStaging.GetRuntimeRoot(installDirectory), CrashQueueDirectoryName);

    public static string GetUpdateHelperLogPath(string installDirectory) =>
        Path.Combine(UpdateHelperStaging.GetRuntimeRoot(installDirectory), UpdateHelperLogFileName);

    public static string? TryGetCurrentInstallDirectory()
    {
        try
        {
            string executable = Environment.ProcessPath ?? string.Empty;
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(executable), "LauncherVI.exe"))
                return null;
            executable = Path.GetFullPath(executable);
            string install = Path.GetDirectoryName(executable) ?? string.Empty;
            if (install.Length == 0 || !File.Exists(executable))
                return null;
            UpdateInstallTransaction.EnsureNoReparsePoints(executable);
            return Path.TrimEndingDirectorySeparator(install);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public static TimeSpan GetPromotionDelay()
    {
        string? raw = Environment.GetEnvironmentVariable(PromotionDelayEnvVar);
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms)
            && ms >= 100)
        {
            return TimeSpan.FromMilliseconds(Math.Min(ms, 300_000));
        }
        return TimeSpan.FromMilliseconds(DefaultPromotionDelayMs);
    }

    public static void WritePendingUpdate(string installDirectory, PendingUpdateRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Schema != 1)
            throw new InvalidDataException("Pending update schema must be 1.");
        if (!UpdateVersion.IsValid(record.NewVersion) || !UpdateVersion.IsValid(record.PreviousVersion))
            throw new InvalidDataException("Pending update versions must be valid four-part versions.");
        if (string.IsNullOrWhiteSpace(record.BackupDirectory) || record.MaxCrashBoots < 1 || record.BootAttempts < 0)
            throw new InvalidDataException("Pending update record contains invalid fields.");

        string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        string runtimeRoot = UpdateHelperStaging.GetRuntimeRoot(install);
        string parent = Directory.GetParent(install)?.FullName
            ?? throw new InvalidOperationException("The installation directory cannot be a volume root.");
        ValidateBackupDirectory(record.BackupDirectory, parent);
        Directory.CreateDirectory(runtimeRoot);
        UpdateInstallTransaction.EnsureNoReparsePoints(runtimeRoot);

        string path = Path.Combine(runtimeRoot, PendingUpdateFileName);
        UpdateInstallTransaction.EnsureNoReparsePoints(path);
        WriteJsonAtomic(path, record, JsonOptions);
    }

    public static PendingUpdateRecord? TryReadPendingUpdate(string installDirectory)
    {
        try
        {
            string path = GetPendingUpdatePath(installDirectory);
            if (!File.Exists(path))
                return null;
            // Sibling installations share a runtime root. Match the rollback destination
            // before treating a crash or startup as evidence about this installation.
            PendingUpdateRecord record = ReadPendingUpdateFile(path);
            string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
            string runtimeRoot = UpdateHelperStaging.GetRuntimeRoot(install);
            string owner = ResolveInstallDirectoryForPending(record, runtimeRoot, Path.GetDirectoryName(runtimeRoot)!);
            return StringComparer.OrdinalIgnoreCase.Equals(install, owner) ? record : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or InvalidOperationException or JsonException)
        {
            return null;
        }
    }

    public static PendingUpdateRecord? TryReadPendingUpdateForVersion(string installDirectory, string currentVersion)
    {
        if (string.IsNullOrWhiteSpace(currentVersion))
            return null;
        string comparable;
        try { comparable = UpdateVersion.Comparable(currentVersion); }
        catch (ArgumentException) { return null; }

        PendingUpdateRecord? record = TryReadPendingUpdate(installDirectory);
        if (record is null || record.RecoveryRequired)
            return null;
        return StringComparer.Ordinal.Equals(UpdateVersion.Comparable(record.NewVersion), comparable)
            ? record
            : null;
    }

    /// <summary>
    /// Increments <c>bootAttempts</c> atomically when a pending update matches <paramref name="currentVersion"/>.
    /// Returns <see langword="true"/> when an active matching pending record was found; <paramref name="exceededLimit"/>
    /// becomes <see langword="true"/> once <c>bootAttempts &gt; maxCrashBoots</c>.
    /// </summary>
    public static bool TryRecordStartupAttempt(string installDirectory, string currentVersion,
        out PendingUpdateRecord? updatedRecord, out bool exceededLimit)
    {
        updatedRecord = null;
        exceededLimit = false;
        // Serialize this read-modify-write with promotion so a stale boot count cannot
        // recreate pending-update.json after its backup has been discarded.
        using FileStream? installLock = TryLockPendingUpdate(installDirectory);
        if (installLock is null)
            return false;
        PendingUpdateRecord? pending = TryReadPendingUpdateForVersion(installDirectory, currentVersion);
        if (pending is null)
            return false;

        // 饱和而不是 checked：这个文件可能被手改或写坏，溢出异常会逃出调用方的过滤器，
        // 结果是「每次启动都崩、而且因为文件还在永远自愈不了」。
        var incremented = pending with
        {
            BootAttempts = pending.BootAttempts >= int.MaxValue ? int.MaxValue : pending.BootAttempts + 1,
            BootSessionId = Guid.NewGuid(),
        };
        try
        {
            WritePendingUpdate(installDirectory, incremented);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            // Even if disk update fails, honor the incremented in-memory count so crash loops still trigger rollback.
        }

        updatedRecord = incremented;
        exceededLimit = incremented.BootAttempts > incremented.MaxCrashBoots;
        return true;
    }

    /// <summary>Undo only this boot's charge on a normal early exit, without promoting the new version.</summary>
    public static bool TryRecordCleanExit(string installDirectory, PendingUpdateRecord attempt)
    {
        if (attempt.BootSessionId is null || attempt.BootAttempts > attempt.MaxCrashBoots)
            return false;
        using FileStream? installLock = TryLockPendingUpdate(installDirectory);
        if (installLock is null) return false;
        var pending = TryReadPendingUpdateForVersion(installDirectory, attempt.NewVersion);
        if (pending is null || pending.BootSessionId != attempt.BootSessionId || pending.BootAttempts <= 0)
            return false;
        try
        {
            WritePendingUpdate(installDirectory, pending with
            {
                BootAttempts = pending.BootAttempts - 1,
                BootSessionId = null,
            });
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or ArgumentException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static FileStream? TryLockPendingUpdate(string installDirectory)
    {
        try
        {
            string pending = GetPendingUpdatePath(installDirectory);
            if (!File.Exists(pending))
                return null;
            ValidatePendingFileLocation(pending, out _, out string parent);
            string path = Path.Combine(parent, UpdateInstallTransaction.LockFileName);
            UpdateInstallTransaction.EnsureNoReparsePoints(path);
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// Commits the healthy installation before reclaiming its rollback backup.
    /// </summary>
    public static bool TryPromotePendingUpdate(string installDirectory, string currentVersion) =>
        TryPromotePendingUpdate(installDirectory, currentVersion, null);

    public static bool TryPromotePendingUpdate(string installDirectory, string currentVersion, Action<string>? log)
    {
        using FileStream? installLock = TryLockPendingUpdate(installDirectory);
        if (installLock is null)
            return false;
        string backup;
        try
        {
            PendingUpdateRecord? pending = TryReadPendingUpdateForVersion(installDirectory, currentVersion);
            if (pending is null || pending.BootAttempts > pending.MaxCrashBoots)
                return false;
            string path = GetPendingUpdatePath(installDirectory);
            ValidatePendingFileLocation(path, out _, out string parent);
            string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
            backup = ValidateBackupDirectory(pending.BackupDirectory, parent);
            if (StringComparer.OrdinalIgnoreCase.Equals(install, backup))
                return false;
            UpdateReclamation.RegisterBackup(install, backup);
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            return false;
        }

        // Retired files remain in place through the entire rollback window, including
        // upgrades installed by older helpers that know nothing about this catalog.
        UpdateObsolete.AfterPromotion(installDirectory, currentVersion, log);
        UpdateReclamation.Release(Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory)), backup, log);
        return true;
    }

    public static void WriteRollbackState(string installDirectory, RollbackStateRecord state)
    {
        ArgumentNullException.ThrowIfNull(state);
        string runtimeRoot = UpdateHelperStaging.GetRuntimeRoot(installDirectory);
        Directory.CreateDirectory(runtimeRoot);
        UpdateInstallTransaction.EnsureNoReparsePoints(runtimeRoot);
        string path = Path.Combine(runtimeRoot, RollbackStateFileName);
        UpdateInstallTransaction.EnsureNoReparsePoints(path);
        WriteJsonAtomic(path, state, JsonOptions);
    }

    public static RollbackStateRecord? TryReadRollbackState(string installDirectory)
    {
        try
        {
            string path = GetRollbackStatePath(installDirectory);
            if (!File.Exists(path))
                return null;
            UpdateInstallTransaction.EnsureNoReparsePoints(path);
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > MaxStateFileBytes)
                return null;
            string json = File.ReadAllText(path, Encoding.UTF8);
            var state = JsonSerializer.Deserialize<RollbackStateRecord>(json, JsonOptions);
            if (state is null || string.IsNullOrWhiteSpace(state.BlockedVersion))
                return null;
            return state;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException)
        {
            return null;
        }
    }

    public static bool TryClearRollbackState(string installDirectory)
    {
        try
        {
            string path = GetRollbackStatePath(installDirectory);
            UpdateInstallTransaction.EnsureNoReparsePoints(path);
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Evaluates whether an automatic update prompt/install for <paramref name="candidateVersion"/>
    /// should be suppressed because it matches the previously rolled-back <c>blockedVersion</c>.
    /// Sets <paramref name="shouldClearState"/> when a strictly newer version appears.
    /// </summary>
    public static bool ShouldSuppressAutoUpdate(RollbackStateRecord? state, string candidateVersion, out bool shouldClearState)
    {
        shouldClearState = false;
        if (state is null || string.IsNullOrWhiteSpace(state.BlockedVersion) || string.IsNullOrWhiteSpace(candidateVersion))
            return false;

        string blockedComparable;
        string candidateComparable;
        try
        {
            blockedComparable = UpdateVersion.Comparable(state.BlockedVersion);
            candidateComparable = UpdateVersion.Comparable(candidateVersion);
        }
        catch (ArgumentException)
        {
            return false;
        }

        int cmp = UpdateVersion.Compare(candidateComparable, blockedComparable);
        if (cmp == 0)
            return true;
        if (cmp > 0)
            shouldClearState = true;
        return false;
    }

    internal static void ValidatePendingFileLocation(string pendingFilePath, out string runtimeRoot, out string parentDirectory)
    {
        if (string.IsNullOrWhiteSpace(pendingFilePath))
            throw new InvalidDataException("Pending update file path is empty.");
        string fullPath = Path.GetFullPath(pendingFilePath);
        if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(fullPath), PendingUpdateFileName))
            throw new InvalidDataException("Pending update file must be named 'pending-update.json'.");
        runtimeRoot = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidDataException("Pending update file has no runtime root.");
        if (!StringComparer.Ordinal.Equals(Path.GetFileName(runtimeRoot), ".launchervi-update-runtime"))
            throw new InvalidDataException("Pending update file must live directly under '.launchervi-update-runtime'.");
        parentDirectory = Path.GetDirectoryName(runtimeRoot)
            ?? throw new InvalidDataException("Runtime root has no parent directory.");

        UpdateInstallTransaction.EnsureNoReparsePoints(parentDirectory);
        UpdateInstallTransaction.EnsureNoReparsePoints(runtimeRoot);
        UpdateInstallTransaction.EnsureNoReparsePoints(fullPath);
    }

    internal static string ValidateBackupDirectory(string backupDirectory, string expectedParentDirectory)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory))
            throw new InvalidDataException("Backup directory path is empty.");
        string backup = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupDirectory));
        string expectedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedParentDirectory));
        string? actualParent = Path.GetDirectoryName(backup);
        if (actualParent is null
            || !StringComparer.OrdinalIgnoreCase.Equals(Path.TrimEndingDirectorySeparator(actualParent), expectedParent))
            throw new InvalidDataException("Backup directory must be a direct sibling of '.launchervi-update-runtime'.");
        string name = Path.GetFileName(backup);
        if (!RollbackDirNamePattern.IsMatch(name))
            throw new InvalidDataException($"Backup directory name '{name}' is not an approved rollback directory.");
        UpdateInstallTransaction.EnsureNoReparsePoints(backup);
        return backup;
    }

    internal static PendingUpdateRecord ReadPendingUpdateFile(string pendingFilePath)
    {
        ValidatePendingFileLocation(pendingFilePath, out _, out string parentDirectory);
        var info = new FileInfo(pendingFilePath);
        if (!info.Exists)
            throw new FileNotFoundException("Pending update record was not found.", pendingFilePath);
        if (info.Length is <= 0 or > MaxPendingFileBytes)
            throw new InvalidDataException("Pending update file size is invalid.");

        string json = File.ReadAllText(pendingFilePath, Encoding.UTF8);
        var record = JsonSerializer.Deserialize<PendingUpdateRecord>(json, JsonOptions)
            ?? throw new InvalidDataException("Pending update JSON could not be parsed.");
        if (record.Schema != 1)
            throw new InvalidDataException($"Unsupported pending update schema '{record.Schema}'.");
        if (!UpdateVersion.IsValid(record.NewVersion) || !UpdateVersion.IsValid(record.PreviousVersion))
            throw new InvalidDataException("Pending update versions are invalid.");
        if (record.BootAttempts < 0 || record.MaxCrashBoots < 1
            || record.BootAttempts > MaxReasonableBootAttempts
            || record.MaxCrashBoots > MaxReasonableBootAttempts)
            throw new InvalidDataException("Pending update boot attempt thresholds are invalid.");
        ValidateBackupDirectory(record.BackupDirectory, parentDirectory);

        return record with
        {
            CreatedFiles = record.CreatedFiles ?? [],
            PrunedDirectories = record.PrunedDirectories ?? [],
        };
    }

    internal static string ResolveInstallDirectoryForPending(PendingUpdateRecord record, string runtimeRoot, string parentDirectory)
    {
        if (!string.IsNullOrWhiteSpace(record.InstallDirectory))
        {
            string candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(record.InstallDirectory));
            string candidateRuntime = Path.TrimEndingDirectorySeparator(Path.GetFullPath(UpdateHelperStaging.GetRuntimeRoot(candidate)));
            if (!StringComparer.OrdinalIgnoreCase.Equals(candidateRuntime, Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtimeRoot))))
                throw new InvalidDataException("Pending update installDirectory does not match the runtime root.");
            UpdateInstallTransaction.EnsureNoReparsePoints(candidate);
            if (!Directory.Exists(candidate))
                throw new DirectoryNotFoundException($"Pending update installation directory was not found: '{candidate}'.");
            return candidate;
        }

        string defaultApp = Path.Combine(parentDirectory, "app");
        if (Directory.Exists(defaultApp) && File.Exists(Path.Combine(defaultApp, "LauncherVI.exe")))
        {
            UpdateInstallTransaction.EnsureNoReparsePoints(defaultApp);
            return defaultApp;
        }

        var matches = new List<string>();
        foreach (string dir in Directory.EnumerateDirectories(parentDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(dir);
            if (name.StartsWith('.'))
                continue;
            if (File.Exists(Path.Combine(dir, "LauncherVI.exe")))
                matches.Add(dir);
        }
        if (matches.Count == 1)
        {
            string resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(matches[0]));
            UpdateInstallTransaction.EnsureNoReparsePoints(resolved);
            return resolved;
        }
        throw new DirectoryNotFoundException("Could not uniquely resolve the Launcher VI installation directory for pending rollback.");
    }

    // Reserve recovery under the installation lock before waiting for shutdown.
    // A timeout or competing launcher must not promote the failing build on its next boot.
    internal static (PendingUpdateRecord Record, string Install, string Backup, string RuntimeRoot)
        ReservePendingRollback(string pendingFilePath, FileStream installLock)
    {
        ValidatePendingFileLocation(pendingFilePath, out string runtimeRoot, out string parentDirectory);
        // UpdateHelper owns this exclusive lock from the initial pending check through relaunch.
        string lockPath = Path.Combine(parentDirectory, UpdateInstallTransaction.LockFileName);
        UpdateInstallTransaction.EnsureNoReparsePoints(lockPath);
        if (!installLock.CanWrite || !StringComparer.OrdinalIgnoreCase.Equals(installLock.Name, lockPath))
            throw new InvalidOperationException("Pending rollback requires the active installation lock.");
        PendingUpdateRecord record = ReadPendingUpdateFile(pendingFilePath);
        string backup = ValidateBackupDirectory(record.BackupDirectory, parentDirectory);
        if (!Directory.Exists(backup))
            throw new DirectoryNotFoundException($"Pending rollback backup directory does not exist: '{backup}'.");

        string install = ResolveInstallDirectoryForPending(record, runtimeRoot, parentDirectory);
        if (StringComparer.OrdinalIgnoreCase.Equals(install, backup))
            throw new InvalidDataException("Backup cannot refer to the active installation.");
        if (!record.RecoveryRequired)
        {
            record = record with { RecoveryRequired = true, InstallDirectory = install };
            WritePendingUpdate(install, record);
        }
        return (record, install, backup, runtimeRoot);
    }

    /// <summary>
    /// Executes a validated pending rollback: restores all backed-up files, removes newly created files,
    /// restores pruned directories if present, removes <c>pending-update.json</c>, writes <c>rollback-state.json</c>,
    /// and writes a sanitized rollback crash receipt into <c>&lt;runtimeRoot&gt;/crash-queue/</c>.
    /// </summary>
    internal static PendingRollbackResult ExecutePendingRollback(
        string pendingFilePath,
        FileStream installLock,
        string? reason,
        Action<string>? log = null,
        int[]? pass1RetryDelaysMs = null,
        int[]? pass2RetryDelaysMs = null)
    {
        var (record, install, backup, runtimeRoot) = ReservePendingRollback(pendingFilePath, installLock);
        log?.Invoke($"Executing pending rollback {record.NewVersion} -> {record.PreviousVersion} into '{install}' from '{backup}'.");
        ValidateRecoveryFiles(install, backup, record);
        UpdateInstallTransaction.OverlayJournal.RestoreFromBackup(
            install,
            backup,
            record.CreatedFiles,
            record.PrunedDirectories,
            pass1RetryDelaysMs,
            pass2RetryDelaysMs,
            log, overwrittenFiles: record.BackupHashes?.Keys.ToArray(), createdFileHashes: record.CreatedFileHashes);

        string cleanReason = RedactSensitiveText(string.IsNullOrWhiteSpace(reason) ? "post-update-crash-watchdog" : reason);
        if (cleanReason.Length > 512)
            cleanReason = cleanReason[..512];

        var rollbackState = new RollbackStateRecord(
            BlockedVersion: record.NewVersion,
            RolledBackToVersion: record.PreviousVersion,
            RolledBackAtUtc: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Reason: cleanReason);
        string rollbackStatePath = Path.Combine(runtimeRoot, RollbackStateFileName);
        WriteJsonAtomic(rollbackStatePath, rollbackState, JsonOptions);
        UpdateReclamation.RegisterBackup(install, backup);
        TryDeleteFileWithRetry(pendingFilePath, log);
        UpdateReclamation.Release(install, backup, log);
        log?.Invoke($"Wrote rollback-state.json (blockedVersion={rollbackState.BlockedVersion}, rolledBackToVersion={rollbackState.RolledBackToVersion}).");

        string? receiptPath = TryWriteRollbackCrashReceipt(runtimeRoot, record, cleanReason, log);
        if (receiptPath is not null)
            log?.Invoke($"Wrote rollback crash receipt '{Path.GetFileName(receiptPath)}'.");

        return new PendingRollbackResult(install, record.NewVersion, record.PreviousVersion, rollbackStatePath, receiptPath);
    }

    internal static string RecoveryHash(string directory, string relative)
    {
        string path = Path.Combine(directory, UpdateInstallTransaction.OverlayJournal.ValidateSafeRelativePath(relative));
        UpdateInstallTransaction.EnsureNoReparsePoints(path);
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private static void ValidateRecoveryFiles(string install, string backup, PendingUpdateRecord record)
    {
        if (record.BackupHashes is null && record.CreatedFileHashes is null) return; // legacy
        if (record.BackupHashes is null || record.CreatedFileHashes is null
            || record.CreatedFileHashes.Count != record.CreatedFiles.Count)
            throw new InvalidDataException("Incomplete update recovery manifest.");
        foreach (var (relative, expected) in record.BackupHashes)
            if (RecoveryHash(backup, relative) != expected)
                throw new InvalidDataException("The saved rollback file failed verification.");
        foreach (string relative in record.CreatedFiles)
        {
            if (!record.CreatedFileHashes.TryGetValue(relative, out var expected))
                throw new InvalidDataException("Missing created file identity.");
            try
            {
                if (RecoveryHash(install, relative) != expected)
                    throw new InvalidDataException("An update-created file has changed since installation.");
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }

    internal static string? TryWriteRollbackCrashReceipt(
        string runtimeRoot,
        PendingUpdateRecord record,
        string reason,
        Action<string>? log = null)
    {
        try
        {
            string queueDir = Path.Combine(runtimeRoot, CrashQueueDirectoryName);
            Directory.CreateDirectory(queueDir);
            UpdateInstallTransaction.EnsureNoReparsePoints(queueDir);
            PruneCrashQueue(queueDir);

            string helperLogPath = Path.Combine(runtimeRoot, UpdateHelperLogFileName);
            string helperLogTail = ReadRedactedLogTail(helperLogPath, maxLines: 60, maxBytes: 6144);
            string sanitizedReason = RedactSensitiveText(reason);
            if (sanitizedReason.Length > 1500)
                sanitizedReason = sanitizedReason[..1500];

            string timestamp = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            string osVersion = RedactSensitiveText(Environment.OSVersion.VersionString);
            string locale = CultureInfo.CurrentUICulture.Name;
            string stackTrace = $"at UpdateWatchdog.ExecutePendingRollback({record.NewVersion} -> {record.PreviousVersion})\nreason: {sanitizedReason}";

            byte[] payloadBytes = BuildBoundedRollbackReceiptBytes(
                appVersion: record.NewVersion,
                osVersion: osVersion,
                locale: locale,
                message: sanitizedReason,
                stackTrace: stackTrace,
                updateHelperLog: helperLogTail,
                rollbackFromVersion: record.NewVersion,
                rollbackToVersion: record.PreviousVersion,
                timestamp: timestamp);

            string fileName = $"pending-crash-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}.json";
            string path = Path.Combine(queueDir, fileName);
            string temp = path + ".tmp";
            File.WriteAllBytes(temp, payloadBytes);
            try
            {
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (IOException) { }
            }
            PruneCrashQueue(queueDir);
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log?.Invoke($"Failed to write rollback crash receipt: {error.GetType().Name}: {error.Message}");
            return null;
        }
    }

    private static byte[] BuildBoundedRollbackReceiptBytes(
        string appVersion,
        string osVersion,
        string locale,
        string message,
        string stackTrace,
        string updateHelperLog,
        string rollbackFromVersion,
        string rollbackToVersion,
        string timestamp)
    {
        int helperBudget = 6144;
        int stackBudget = 4096;
        int messageBudget = 1536;
        string eventId = Guid.NewGuid().ToString("N");

        for (int attempt = 0; attempt < 5; attempt++)
        {
            var payload = new
            {
                eventId,
                appVersion = TruncateUtf8Head(appVersion, 64),
                osVersion = TruncateUtf8Head(osVersion, 160),
                locale = TruncateUtf8Head(locale, 32),
                selectedRepo = string.Empty,
                source = "update-rollback",
                exceptionType = "PostUpdateAutoRollback",
                message = TruncateUtf8Head(message, messageBudget),
                stackTrace = TruncateUtf8Head(stackTrace, stackBudget),
                logTail = string.Empty,
                updateHelperLog = TruncateUtf8Tail(updateHelperLog, helperBudget),
                wasRollback = true,
                rollbackFromVersion = TruncateUtf8Head(rollbackFromVersion, 64),
                rollbackToVersion = TruncateUtf8Head(rollbackToVersion, 64),
                timestamp,
            };
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, CompactJsonOptions);
            if (bytes.Length <= MaxCrashPayloadBytes)
                return bytes;
            helperBudget = Math.Max(256, helperBudget / 2);
            stackBudget = Math.Max(256, stackBudget / 2);
            messageBudget = Math.Max(256, messageBudget / 2);
        }

        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            eventId,
            appVersion = TruncateUtf8Head(appVersion, 64),
            osVersion = TruncateUtf8Head(osVersion, 160),
            locale = TruncateUtf8Head(locale, 32),
            selectedRepo = string.Empty,
            source = "update-rollback",
            exceptionType = "PostUpdateAutoRollback",
            message = TruncateUtf8Head(message, 256),
            stackTrace = string.Empty,
            logTail = string.Empty,
            updateHelperLog = string.Empty,
            wasRollback = true,
            rollbackFromVersion = TruncateUtf8Head(rollbackFromVersion, 64),
            rollbackToVersion = TruncateUtf8Head(rollbackToVersion, 64),
            timestamp,
        }, CompactJsonOptions);
    }

    internal static string RedactSensitiveText(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;
        string text = input.Replace("\0", string.Empty, StringComparison.Ordinal);
        text = WinUserPathWithSep.Replace(text, "$1<redacted>");
        text = WinUserPathEnd.Replace(text, "$1<redacted>");
        text = WinDocsPathWithSep.Replace(text, "$1<redacted>");
        text = WinDocsPathEnd.Replace(text, "$1<redacted>");
        text = UnixHomePath.Replace(text, "$1<redacted>");
        text = UrlCredentials.Replace(text, "$1<redacted>@");
        text = BearerToken.Replace(text, "$1<redacted>");
        text = BasicToken.Replace(text, "$1<redacted>");
        text = AuthHeader.Replace(text, "$1<redacted>");
        text = JwtToken.Replace(text, "<redacted>");
        text = CookieHeader.Replace(text, "$1<redacted>");
        text = KnownSecretPrefix.Replace(text, "<redacted>");
        text = SecretAssignment.Replace(text, "$1<redacted>");
        text = EmailPattern.Replace(text, "<redacted>");
        return text;
    }

    private static string ReadRedactedLogTail(string path, int maxLines, int maxBytes)
    {
        try
        {
            if (!File.Exists(path))
                return string.Empty;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long len = stream.Length;
            if (len == 0)
                return string.Empty;
            int take = (int)Math.Min(len, Math.Max(maxBytes * 2, 16_384));
            stream.Seek(len - take, SeekOrigin.Begin);
            byte[] buf = new byte[take];
            int total = 0;
            while (total < take)
            {
                int n = stream.Read(buf, total, take - total);
                if (n <= 0) break;
                total += n;
            }
            string raw = Encoding.UTF8.GetString(buf, 0, total);
            if (take < len)
            {
                int nl = raw.IndexOf('\n');
                if (nl >= 0) raw = raw[(nl + 1)..];
            }
            string[] lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length > maxLines)
                lines = lines[^maxLines..];
            return TruncateUtf8Tail(RedactSensitiveText(string.Join('\n', lines)), maxBytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return string.Empty;
        }
    }

    private static void PruneCrashQueue(string queueDir)
    {
        try
        {
            if (!Directory.Exists(queueDir))
                return;
            DateTime cutoff = DateTime.UtcNow - CrashQueueRetention;
            var kept = new List<FileInfo>();
            foreach (string file in Directory.EnumerateFiles(queueDir, "pending-crash-*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.LastWriteTimeUtc < cutoff)
                        info.Delete();
                    else
                        kept.Add(info);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            if (kept.Count > MaxQueuedCrashFiles)
            {
                kept.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                int toRemove = kept.Count - MaxQueuedCrashFiles;
                for (int i = 0; i < toRemove; i++)
                {
                    try { kept[i].Delete(); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteFileWithRetry(string path, Action<string>? log)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt == 4)
                {
                    log?.Invoke($"Warning: could not remove '{Path.GetFileName(path)}': {error.Message}");
                    throw;
                }
                Thread.Sleep(100 * (attempt + 1));
            }
        }
    }

    private static void WriteJsonAtomic<T>(string path, T value, JsonSerializerOptions options)
    {
        string directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Target JSON path has no parent directory.");
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        string json = JsonSerializer.Serialize(value, options) + "\n";
        byte[] bytes = Utf8NoBom.GetBytes(json);
        if (value is PendingUpdateRecord && bytes.Length > MaxPendingFileBytes)
            throw new InvalidDataException("Update recovery manifest is too large.");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (IOException) { }
        }
    }

    private static string TruncateUtf8Head(string value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value) || maxBytes <= 0)
            return string.Empty;
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length <= maxBytes)
            return value;
        const string suffix = "\n[truncated]";
        int suffixLen = maxBytes >= 64 ? Encoding.UTF8.GetByteCount(suffix) : 0;
        int end = Math.Max(0, maxBytes - suffixLen);
        while (end > 0 && (bytes[end] & 0xC0) == 0x80) end--;
        string head = Encoding.UTF8.GetString(bytes, 0, end);
        if (head.EndsWith('\uFFFD'))
            head = head[..^1];
        return suffixLen > 0 ? head + suffix : head;
    }

    private static string TruncateUtf8Tail(string value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value) || maxBytes <= 0)
            return string.Empty;
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length <= maxBytes)
            return value;
        const string prefix = "[truncated]\n";
        int prefixLen = maxBytes >= 64 ? Encoding.UTF8.GetByteCount(prefix) : 0;
        int start = Math.Max(0, bytes.Length - (maxBytes - prefixLen));
        while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80) start++;
        string tail = Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        return prefixLen > 0 ? prefix + tail : tail;
    }
}
