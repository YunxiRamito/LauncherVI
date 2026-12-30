using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private const string UrsaActivatorName = "Ursa_卡密激活器.exe";
    internal static bool IsUrsaInstallation(WorkshopInstalledRecord record) =>
        record is { Kind: "mod", Id: "community.ursa", SourceType: "workshop", PackLayout: "ursa-v1",
            InstalledPath.Length: > 0, PackTargetPrefix: null or "" or "bin", PackComponents.Count: > 0 } &&
        Path.IsPathFullyQualified(record.InstalledPath);

    // The installed prefix is part of the ledger. Never reinterpret an existing
    // installation using a path from a newer catalog.
    private static string InstalledUrsaDirectory(WorkshopInstalledRecord record) =>
        record.PackTargetPrefix == "bin" ? Path.Combine(record.InstalledPath, "bin") : record.InstalledPath;

    private static string? UrsaLicensePath(string directory, bool forActivation = false)
    {
        string current = Path.Combine(directory, "ursa_data", "4s", "ursa_seat.lic");
        string legacy = Path.Combine(directory, "mods", "ursa_4s", "ursa_seat.lic");
        if (LauncherPaths.HasReparsePoint(Path.GetPathRoot(directory)!, directory) || !SafeLocation(current))
            return null;
        bool hasCurrent = File.Exists(current);
        // Either installed helper may write its own location, even when the other license exists.
        if ((!hasCurrent || forActivation) && !SafeLocation(legacy)) return null;
        return hasCurrent ? current : legacy;

        bool SafeLocation(string path) =>
            !LauncherPaths.HasReparsePoint(directory, Path.GetDirectoryName(path)!) &&
            !Directory.Exists(path) && (!File.Exists(path) || LauncherPaths.TryResolveFileInside(directory, path, out _));
    }

    private static FileStream? LockInstalledActivator(WorkshopItem item, WorkshopInstalledRecord record,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var matches = LauncherWorkshopRegistry.Default().ReadInventory().Where(r =>
            LauncherWorkshopRegistry.MatchesModTarget(r, "mod", record.Id, record.TargetRepo, record.InstalledPath)).ToArray();
        if (matches is not [var installed] || !IsUrsaInstallation(installed) || !installed.Enabled ||
            !LauncherWorkshopRegistry.SameNormalizedPath(installed.InstalledPath, record.InstalledPath) ||
            LauncherWorkshopStore.ModInstallId(installed) != LauncherWorkshopStore.ModInstallId(record) ||
            installed.PackTargetPrefix != record.PackTargetPrefix || installed.InstalledAt != record.InstalledAt ||
            installed.Sha256 != record.Sha256 || installed.TargetBuildId != record.TargetBuildId ||
            installed.TargetVersion != record.TargetVersion || item.Pack is not { } pack ||
            !item.TargetRepos.Contains(installed.TargetRepo, StringComparer.OrdinalIgnoreCase)) return null;

        var target = LauncherWorkshopStore.LoadDeployedBuilds()
            .FirstOrDefault(t => LauncherWorkshopStore.MatchesPackTarget(installed, t));
        if (target is null || !LauncherWorkshopStore.SupportsUrsaPackTarget(pack, target) ||
            !LauncherWorkshopRegistry.SameNormalizedPath(LauncherWorkshopStore.UrsaInstallDirectory(pack, target),
                InstalledUrsaDirectory(installed))) return null;

        return LockUrsaActivatorFile(installed, cancellation);
    }

    internal static FileStream? LockUrsaActivatorFile(WorkshopInstalledRecord record, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!IsUrsaInstallation(record) || !record.Enabled) return null;
        string relative = record.PackTargetPrefix == "bin" ? "bin/" + UrsaActivatorName : UrsaActivatorName;
        var member = record.PackComponents![0]?.Files?.FirstOrDefault(entry =>
            string.Equals(entry, relative, StringComparison.OrdinalIgnoreCase));
        if (member is null || record.Files?.Contains(member, StringComparer.OrdinalIgnoreCase) != true ||
            record.FileHashes is null || !record.FileHashes.TryGetValue(member, out var expected) ||
            expected is not { Length: 64 }) return null;
        string directory = InstalledUrsaDirectory(record);
        if (UrsaLicensePath(directory, forActivation: true) is null ||
            File.Exists(Path.Combine(record.InstalledPath, "game_scarlett_master.exe")) ||
            !LauncherPaths.TryResolveFileInside(directory, Path.Combine(directory, UrsaActivatorName), out string executable))
            return null;
        var file = File.Open(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
            cancellation.ThrowIfCancellationRequested();
            if (string.Equals(hash, expected, StringComparison.OrdinalIgnoreCase)) return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
        file.Dispose();
        return null;
    }

    // Only the official status/activation response can create a positive result.
    // No code, token or license content is stored, and nothing is persisted.
    private sealed record LicenseCheck(string InstallId, string InstalledAt, string Digest, string LicensePath,
        long LastWritten, long Length, UrsaActivatorCli.State State);
    private static readonly Dictionary<string, LicenseCheck> LicenseChecks = new(StringComparer.OrdinalIgnoreCase);

    private static LicenseCheck? LicenseSnapshot(WorkshopInstalledRecord record, string directory, UrsaActivatorCli.State state)
    {
        try
        {
            if (UrsaLicensePath(directory) is not { } path) return null;
            var file = new FileInfo(path);
            if (file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            return new(LauncherWorkshopStore.ModInstallId(record), record.InstalledAt, record.Sha256, path,
                file.Exists ? file.LastWriteTimeUtc.Ticks : 0, file.Exists ? file.Length : -1, state);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static void CachePackLicense(WorkshopInstalledRecord record, UrsaActivatorCli.State state)
    {
        if (!IsUrsaInstallation(record)) return;
        string directory = InstalledUrsaDirectory(record);
        lock (LicenseChecks)
        {
            LicenseChecks.Remove(directory);
            if (!record.Enabled || state is not (UrsaActivatorCli.State.Activated or UrsaActivatorCli.State.NotActivated) ||
                LicenseSnapshot(record, directory, state) is not { } snapshot) return;
            if (LicenseChecks.Count >= 32) LicenseChecks.Remove(LicenseChecks.Keys.First());
            LicenseChecks[directory] = snapshot;
        }
    }

    internal static string PackLicenseLabel(WorkshopInstalledRecord record, string language)
    {
        if (!IsUrsaInstallation(record)) return "";
        string directory = InstalledUrsaDirectory(record);
        lock (LicenseChecks)
        {
            // Cold rows do no I/O. Keep one result per installation directory so
            // switching license paths cannot revive an old cached result.
            if (LicenseChecks.TryGetValue(directory, out var cached))
            {
                if (record.Enabled && cached == LicenseSnapshot(record, directory, cached.State))
                    return cached.State == UrsaActivatorCli.State.Activated
                        ? LauncherWorkshopStore.Loc(language, "已激活", "已啟用", "Activated", "認証済み")
                        : LauncherWorkshopStore.Loc(language, "待激活", "待啟用", "Activation required", "未認証");
                LicenseChecks.Remove(directory);
            }
        }
        return LauncherWorkshopStore.Loc(language, "待检查", "待檢查", "Not checked", "未確認");
    }
}
