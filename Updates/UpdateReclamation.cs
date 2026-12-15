using System.Globalization;
using System.Text.RegularExpressions;

namespace LauncherVI.Updates;

// The parent and runtime root can be shared by multiple installations. Never glob
// sibling directories for deletion. Keep a durable, installation-specific claim even
// when antivirus or another process prevents immediate reclamation.
internal static class UpdateReclamation
{
    private const string Prefix = ".launchervi-rollback-";
    private const string StagePrefix = ".launchervi-update-";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly Regex LogLine = new(
        @"\A(?<time>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} [+-]\d\d:\d\d) \[pid=(?<pid>\d+)\] (?<message>.*)\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static bool IsOwnName(string name) =>
        Regex.IsMatch(name, @"\A\.launchervi-(?:rollback|update)-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);

    private static bool Recoverable(Exception error) => error is IOException or UnauthorizedAccessException
        or System.Security.SecurityException or ArgumentException or InvalidOperationException or InvalidDataException
        or NotSupportedException or RegexMatchTimeoutException;

    internal static bool PendingExists(string install)
    {
        string file = UpdateWatchdog.GetPendingUpdatePath(install);
        UpdateInstallTransaction.EnsureNoReparsePoints(file);
        try { _ = File.GetAttributes(file); return true; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static string ClaimRoot(string install) =>
        Path.Combine(UpdateHelperStaging.GetRuntimeRoot(install), "reclaim");

    // Callers hold the exclusive parent installation lock. A prepared claim is inert
    // until the pending record has been successfully retired.
    internal static void Register(string install, string directory)
    {
        string name = Path.GetFileName(directory);
        if (!IsOwnName(name) || Paths.Equals(directory, install)
            || !Paths.Equals(Path.GetDirectoryName(directory), Path.GetDirectoryName(install)))
            throw new InvalidDataException("Invalid update cleanup target.");
        string root = ClaimRoot(install);
        string file = Path.Combine(root, name + ".owner");
        UpdateInstallTransaction.EnsureNoReparsePoints(file);
        Directory.CreateDirectory(root);
        if (File.Exists(file))
        {
            if (!Owned(file, install)) throw new InvalidDataException("Conflicting update cleanup owner.");
            return;
        }
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(System.Text.Encoding.UTF8.GetBytes(install));
        stream.Flush(flushToDisk: true);
    }

    private static bool Owned(string file, string install)
    {
        UpdateInstallTransaction.EnsureNoReparsePoints(file);
        return new FileInfo(file).Length is > 0 and <= 131072 && Paths.Equals(File.ReadAllText(file), install);
    }

    internal static void RegisterBackup(string install, string backup)
    {
        if (Path.GetFileName(backup).StartsWith(Prefix, StringComparison.Ordinal) && IsOwnName(Path.GetFileName(backup)))
            Register(install, backup);
    }

    internal static void Release(string install, string directory, Action<string>? log = null)
    {
        string name = Path.GetFileName(directory);
        if (!IsOwnName(name) || Paths.Equals(directory, install)
            || !Paths.Equals(Path.GetDirectoryName(directory), Path.GetDirectoryName(install))) return;
        try
        {
            string claim = Path.Combine(ClaimRoot(install), name + ".owner");
            if (!File.Exists(claim) || !Owned(claim, install)) return;
            if (!name.StartsWith(StagePrefix, StringComparison.Ordinal) && PendingExists(install)) return;
            UpdateInstallTransaction.EnsureNoReparsePoints(directory);
            try
            {
                UpdateHelperStaging.EnsureNoReparseTree(directory);
                Directory.Delete(directory, recursive: true);
            }
            catch (DirectoryNotFoundException) when (!Directory.Exists(directory)) { }
            File.Delete(claim);
        }
        catch (Exception error) when (Recoverable(error))
        {
            log?.Invoke($"Deferred update cleanup ({name}, {error.GetType().Name}).");
        }
    }

    internal static void Retry(string installDirectory, Action<string>? log = null)
    {
        try
        {
            string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
            string root = ClaimRoot(install);
            string parent = Path.GetDirectoryName(install)!;
            string lockPath = Path.Combine(parent, UpdateInstallTransaction.LockFileName);
            UpdateInstallTransaction.EnsureNoReparsePoints(root);
            UpdateInstallTransaction.EnsureNoReparsePoints(install);
            UpdateInstallTransaction.EnsureNoReparsePoints(lockPath);
            if (!Directory.Exists(UpdateHelperStaging.GetRuntimeRoot(install))) return;
            using var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (PendingExists(install)) return;
            if (Directory.Exists(root))
            {
                foreach (string file in Directory.EnumerateFiles(root, "*.owner", SearchOption.TopDirectoryOnly))
                    Release(install, Path.Combine(parent, Path.GetFileNameWithoutExtension(file)), log);
            }
            ImportCompletedRuns(install, parent, log);
        }
        catch (Exception error) when (Recoverable(error))
        {
            log?.Invoke($"Update cleanup deferred ({error.GetType().Name}).");
        }
    }

    // Pre-ledger releases recorded the exact installation and sibling path. A GUID
    // alone is not ownership evidence. Match a terminal event from the same helper.
    private static void ImportCompletedRuns(string install, string parent, Action<string>? log)
    {
        string current = UpdateWatchdog.GetUpdateHelperLogPath(install);
        string start = $"Applying overlay from staging to '{install}' (backup='";
        var active = new Dictionary<string, string>();
        foreach (string file in new[] { current + ".old", current })
        {
            UpdateInstallTransaction.EnsureNoReparsePoints(file);
            if (!File.Exists(file) || new FileInfo(file).Length > 2 * 1024 * 1024) continue;
            foreach (string line in File.ReadLines(file))
            {
                var match = LogLine.Match(line);
                if (!match.Success) continue;
                string pid = match.Groups["pid"].Value;
                string message = match.Groups["message"].Value;
                if (message.StartsWith("=== UpdateHelper started", StringComparison.Ordinal))
                    active.Remove(pid);
                if (message.StartsWith("Applying overlay from staging to ", StringComparison.Ordinal))
                {
                    active.Remove(pid);
                    if (message.StartsWith(start, StringComparison.OrdinalIgnoreCase)
                        && message.EndsWith("').", StringComparison.Ordinal))
                        active[pid] = message[start.Length..^3];
                    continue;
                }
                if (message is not ("New version confirmed; update transaction committed." or "Rollback completed cleanly.")
                    || !active.Remove(pid, out string? backup)) continue;
                string name = Path.GetFileName(backup);
                if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !IsOwnName(name)
                    || !Paths.Equals(Path.Combine(parent, name), backup) || Paths.Equals(backup, install)
                    || !Directory.Exists(backup)) continue;
                if (!DateTimeOffset.TryParseExact(match.Groups["time"].Value, "yyyy-MM-dd HH:mm:ss.fff zzz",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var completed)
                    || Directory.GetCreationTimeUtc(backup) > completed.UtcDateTime.AddSeconds(2)) continue;
                UpdateInstallTransaction.EnsureNoReparsePoints(backup);
                RegisterBackup(install, backup);
                Release(install, backup, log);
            }
        }
    }
}
