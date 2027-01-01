using System.IO;

namespace LauncherVI.Engine;

internal static partial class LauncherSaves
{
    internal sealed record BackupHistoryEntry(string File, long Bytes, DateTime WrittenUtc, BackupInfo Info);

    // This directory can be user-configured and shared with unrelated ZIPs. Only
    // inspect the launcher's own naming scheme and never descend into other profiles.
    internal static (List<BackupHistoryEntry> Rows, bool More) ReadBackupHistory(
        LauncherSettings snapshot, int limit, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!TryLocalSavePath(BackupDirOf(snapshot), out var root, allowMissing: true))
            throw new IOException();
        List<BackupHistoryEntry> rows = [];
        if (!Directory.Exists(root)) return (rows, false);
        var archives = ListBackups(root);
        // ListBackups intentionally tolerates access failures in the backup writer.
        // The history view needs to distinguish those failures from an empty folder.
        if (archives.Count == 0)
            _ = Directory.EnumerateFiles(root, "*.zip").Any();
        foreach (var archive in archives)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!BackupNamePattern.IsMatch(archive.Name)) continue;
            if (rows.Count >= limit) return (rows, true);
            if (LauncherPaths.TryResolveFileInside(root, archive.Name, out string file))
                rows.Add(new(file, archive.Bytes, archive.At, InspectBackup(file)));
        }
        return (rows, false);
    }

    internal static bool MatchesBackupHistory(BackupHistoryEntry entry, BackupInfo info, LauncherSettings settings)
    {
        if (entry.Info.Status != (IsCnf(settings.Ui.SelectedRepo) ? "cnf" : "ok") || entry.Info != info ||
            !TryLocalSavePath(BackupDirOf(settings), out var root) ||
            !LauncherPaths.TryResolveFileInside(root, Path.GetFileName(entry.File), out var path) ||
            !SavePathComparer.Equals(path, entry.File)) return false;
        try
        {
            var archive = new FileInfo(path);
            return archive.Exists && entry.Bytes == archive.Length && entry.WrittenUtc == archive.LastWriteTimeUtc;
        }
        catch (Exception error) when (SaveIoError(error)) { return false; }
    }
}
