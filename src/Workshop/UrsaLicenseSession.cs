using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

// The workshop owns the check in flight. Other panes receive only a label reader.
internal sealed class UrsaLicenseSession(CancellationToken lifetime = default)
{
    internal CancellationToken Lifetime { get; } = lifetime;
    internal const string UrsaActivatorName = "Ursa_卡密激活器.exe";
    internal static bool IsUrsaInstallation(WorkshopInstalledRecord record) =>
        record is { Kind: "mod", Id: "community.ursa", SourceType: "workshop", PackLayout: "ursa-v1" or "ursa-v2",
            InstalledPath.Length: > 0, PackTargetPrefix: null or "" or "bin", PackComponents: [var core, ..] } &&
        core is { Version.Length: > 0 } && core.Required != false &&
        (record.PackLayout != "ursa-v2" || core.Required == true) &&
        Path.IsPathFullyQualified(record.InstalledPath);

    // The installed prefix is part of the ledger. Never reinterpret an existing
    // installation using a path from a newer catalog.
    internal static string InstalledUrsaDirectory(WorkshopInstalledRecord record) =>
        record.PackTargetPrefix == "bin" ? Path.Combine(record.InstalledPath, "bin") : record.InstalledPath;

    private static string? ActivatorDigest(WorkshopInstalledRecord record)
    {
        string relative = record.PackTargetPrefix == "bin" ? "bin/" + UrsaActivatorName : UrsaActivatorName;
        var member = record.PackComponents![0]?.Files?.FirstOrDefault(entry =>
            string.Equals(entry, relative, StringComparison.OrdinalIgnoreCase));
        if (member is null || record.Files?.Contains(member, StringComparer.OrdinalIgnoreCase) != true ||
            record.FileHashes is null || !record.FileHashes.TryGetValue(member, out var digest) ||
            !HostedDownloads.Digest(digest)) return null;
        return digest;
    }

    private static string? UrsaLicensePath(string directory, string? layout)
    {
        string current = Path.Combine(directory, "ursa_data", "4s", "ursa_seat.lic");
        string legacy = Path.Combine(directory, "mods", "ursa_4s", "ursa_seat.lic");
        if (LauncherPaths.HasReparsePoint(Path.GetPathRoot(directory)!, directory) || !SafeLocation(current))
            return null;
        bool hasCurrent = File.Exists(current);
        // Either installed helper may write its own location, even when the other license exists.
        if (!SafeLocation(legacy)) return null;
        return hasCurrent || layout == "ursa-v2" ? current : legacy;

        bool SafeLocation(string path)
        {
            // A file occupying a directory segment or a dangling link is not a missing license.
            for (var folder = Path.GetDirectoryName(path); folder is not null &&
                 !LauncherWorkshopRegistry.SameNormalizedPath(directory, folder); folder = Path.GetDirectoryName(folder))
            {
                if (File.Exists(folder) || new DirectoryInfo(folder).LinkTarget is not null) return false;
            }
            return !LauncherPaths.HasReparsePoint(directory, Path.GetDirectoryName(path)!) &&
                !Directory.Exists(path) && new FileInfo(path).LinkTarget is null &&
                (!File.Exists(path) || LauncherPaths.TryResolveFileInside(directory, path, out _));
        }
    }

    internal static FileStream? LockInstalledActivator(WorkshopItem item, WorkshopInstalledRecord record,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!IsUrsaInstallation(record) || !record.Enabled ||
            item is not { Kind: "mod", Id: "community.ursa", Pack: { ActivationProvider: "ursa" } pack } ||
            pack.Layout != record.PackLayout) return null;
        var matches = LauncherWorkshopRegistry.Default().ReadInventory().Where(r =>
            LauncherWorkshopRegistry.MatchesModTarget(r, "mod", record.Id, record.TargetRepo, record.InstalledPath)).ToArray();
        if (matches is not [var installed] || !IsUrsaInstallation(installed) || !installed.Enabled ||
            installed.PackLayout != pack.Layout || !LauncherWorkshopStore.ValidPackInventory(installed) ||
            ActivatorDigest(installed) != ActivatorDigest(record) ||
            !LauncherWorkshopRegistry.SameNormalizedPath(installed.InstalledPath, record.InstalledPath) ||
            LauncherWorkshopStore.ModInstallId(installed) != LauncherWorkshopStore.ModInstallId(record) ||
            installed.PackTargetPrefix != record.PackTargetPrefix || installed.InstalledAt != record.InstalledAt ||
            installed.Sha256 != record.Sha256 || installed.TargetBuildId != record.TargetBuildId ||
            installed.TargetVersion != record.TargetVersion ||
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
        if (!IsUrsaInstallation(record) || !record.Enabled || ActivatorDigest(record) is not { } expected) return null;
        string directory = InstalledUrsaDirectory(record);
        if (UrsaLicensePath(directory, record.PackLayout) is null ||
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
    internal sealed record Installation(string Directory, string InstallId, string InstalledAt, string Digest,
        string Repo, string Build, string Version, string Layout, string CoreVersion, string Activator);
    internal sealed record Probe(Installation Target, string LicensePath, long LastWritten, long Length,
        bool Activating = false);
    private readonly Dictionary<string, (Probe Snapshot, UrsaActivatorCli.State State)> _checks =
        new(StringComparer.OrdinalIgnoreCase);
    private Probe? _pending;

    private Probe? Snapshot(WorkshopInstalledRecord record)
    {
        if (Lifetime.IsCancellationRequested || !record.Enabled || !IsUrsaInstallation(record) ||
            ActivatorDigest(record) is not { } activator) return null;
        try
        {
            string directory = InstalledUrsaDirectory(record);
            if (UrsaLicensePath(directory, record.PackLayout) is not { } path) return null;
            var file = new FileInfo(path);
            if (file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            return new(new(directory, LauncherWorkshopStore.ModInstallId(record), record.InstalledAt, record.Sha256,
                record.TargetRepo, record.TargetBuildId, record.TargetVersion, record.PackLayout!,
                record.PackComponents![0].Version, activator), path,
                file.Exists ? file.LastWriteTimeUtc.Ticks : 0, file.Exists ? file.Length : -1);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal Probe? BeginCheck(WorkshopInstalledRecord record)
    {
        lock (_checks)
        {
            if (IsUrsaInstallation(record)) _checks.Remove(InstalledUrsaDirectory(record));
            return _pending = Snapshot(record);
        }
    }

    internal bool CanActivate(WorkshopInstalledRecord record, Probe probe)
    {
        lock (_checks)
            return _pending is null && _checks.TryGetValue(probe.Target.Directory, out var cached) &&
                ReferenceEquals(probe, cached.Snapshot) && cached.State == UrsaActivatorCli.State.NotActivated &&
                probe == Snapshot(record);
    }

    internal Probe? BeginActivation(WorkshopInstalledRecord record, Probe probe)
    {
        lock (_checks)
        {
            if (!CanActivate(record, probe)) return null;
            _checks.Remove(probe.Target.Directory);
            return _pending = probe with { Activating = true };
        }
    }

    // A cache sync or activation may write a new file. Verify it independently,
    // without letting an older request reclaim a superseded installation.
    internal Probe? BeginVerification(WorkshopInstalledRecord record, Probe pending)
    {
        lock (_checks)
        {
            if (!ReferenceEquals(_pending, pending) || Snapshot(record) is not { } live ||
                live.Target != pending.Target) return null;
            return _pending = live;
        }
    }

    internal bool TryComplete(WorkshopInstalledRecord record, Probe probe, UrsaActivatorCli.State state)
    {
        lock (_checks)
        {
            if (!ReferenceEquals(_pending, probe) || probe.Activating) return false;
            _pending = null;
            // Only a stable status query may publish a result, never --activate itself.
            if (state is not (UrsaActivatorCli.State.Activated or UrsaActivatorCli.State.NotActivated) ||
                Snapshot(record) != probe) return false;
            if (_checks.Count >= 32) _checks.Remove(_checks.Keys.First());
            _checks[probe.Target.Directory] = (probe, state);
            return true;
        }
    }

    internal string PackLicenseLabel(WorkshopInstalledRecord record, string language)
    {
        if (!IsUrsaInstallation(record)) return "";
        string directory = InstalledUrsaDirectory(record);
        lock (_checks)
        {
            // Cold rows do no I/O. Keep one result per installation directory so
            // switching license paths cannot revive an old cached result.
            if (_checks.TryGetValue(directory, out var cached))
            {
                if (cached.Snapshot == Snapshot(record))
                    return cached.State == UrsaActivatorCli.State.Activated
                        ? LauncherWorkshopStore.Loc(language, "已激活", "已啟用", "Activated", "認証済み")
                        : LauncherWorkshopStore.Loc(language, "待激活", "待啟用", "Activation required", "未認証");
                _checks.Remove(directory);
            }
        }
        return LauncherWorkshopStore.Loc(language, "待检查", "待檢查", "Not checked", "未確認");
    }
}
