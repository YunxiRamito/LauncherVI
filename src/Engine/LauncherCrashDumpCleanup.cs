using System.IO;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal enum CrashDumpSource
{
    Archive,
    TitleTemp,
    SystemCrashDump,
}

internal sealed record CrashDumpEntry(
    CrashDumpSource Source,
    string Title,
    string Path,
    bool IsDirectory,
    long Bytes,
    int FileCount,
    DateTime LastWriteUtc,
    bool CanClean,
    bool ProtectedFresh);

internal sealed record CrashDumpUsage(
    int Count,
    int CleanableCount,
    long Bytes,
    long CleanableBytes);

internal sealed record CrashDumpCleanupResult(
    int Deleted,
    int Failed,
    long FreedBytes,
    int RemainingCount,
    long RemainingBytes);

/// <summary>
/// 崩溃转储的扫描、自动过期清理与手动选择删除。
/// <para>
/// 覆盖三类真实堆积来源，并各自设置严格白名单边界：
/// <list type="bullet">
/// <item><c>&lt;LogDir&gt;\crashes\&lt;yyyyMMdd-HHmmss&gt;\</c> —— 启动器归档的游戏崩溃转储目录。</item>
/// <item><c>&lt;DataDir&gt;\data\&lt;titleId&gt;\temp\*.dmp / *.crash.log</c> 与
///       <c>&lt;DataDir&gt;\&lt;titleId&gt;\temp\*.dmp / *.crash.log</c> —— 端口写下的原始临时转储。</item>
/// <item><c>%LOCALAPPDATA%\CrashDumps\&lt;白名单程序&gt;.&lt;PID&gt;.dmp</c> —— Windows 错误报告生成的本产品与已知端口转储。</item>
/// </list>
/// 绝不触碰非白名单软件转储、<c>crashes.log</c>、存档或配置，也不跟随任何符号链接 / 目录联接。
/// </para>
/// </summary>
internal static class LauncherCrashDumpCleanup
{
    internal const string SystemCrashDumpsEnvVar = "LAUNCHER_VI_CRASH_DUMPS_DIR";
    internal const int DefaultRetentionDays = 14;
    internal const int MinRetentionDays = 1;
    internal const int MaxRetentionDays = 365;
    internal const int DefaultMaxTotalMb = 512;
    internal const int MinMaxTotalMb = 64;
    internal const int MaxMaxTotalMb = 10240;

    internal static readonly TimeSpan FreshShield = TimeSpan.FromHours(24);
    internal static readonly TimeSpan ActiveWriteGrace = TimeSpan.FromMinutes(5);

    internal const int MaxArchiveFolders = 5;
    internal const int MaxSystemDumps = 3;
    internal const int MaxTitleTempDumps = 2;

    private static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;
    private static readonly Regex ArchiveFolderName = new(@"\A\d{8}-\d{6}(?:-\d+)?\z", RegexOptions.Compiled);
    private static readonly Regex SystemDumpFileName = new(@"\A(?<exe>[^\\/]+\.exe)\.(?<pid>\d{1,10})\.dmp\z",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SafeExeName = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,60}\.exe\z",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] BuiltInSystemExecutables =
    [
        "LauncherVI.exe",
        "UpdateHelper.exe",
        "InfoHost.exe",
        "darner.exe",
        "larp.exe",
        "vodka.exe",
        "vodka-continued.exe",
        "tequila.exe",
        "clancy.exe",
        "beer.exe",
        "victory.exe",
        "victory-amd.exe",
        "suspect-classic.exe",
        "victory-suspect.exe",
        "leonida.exe",
        "yukibare.exe",
        "bogdy.exe",
        "nerr.exe",
        "coroq.exe",
        "coroq-engine.exe",
        "hustler.exe",
        "enginehook.exe",
    ];

    private static readonly HashSet<string> DeniedGenericExecutables = new(Same)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "explorer.exe", "conhost.exe",
        "rundll32.exe", "regsvr32.exe", "svchost.exe", "msiexec.exe", "dllhost.exe",
        "dotnet.exe", "python.exe", "python3.exe", "node.exe", "git.exe",
        "msedge.exe", "msedgewebview2.exe", "chrome.exe", "firefox.exe", "notepad.exe",
    };

    private static readonly object Gate = new();
    private static bool _busy;

    private static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException;

    private static bool IsTitleDumpFile(string name) =>
        name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".crash.log", StringComparison.OrdinalIgnoreCase);

    internal static string ArchiveRootDir(string? logDir = null) =>
        Path.Combine(string.IsNullOrWhiteSpace(logDir) ? LauncherPaths.LogDir : logDir, "crashes");

    /// <summary>
    /// 解析 Windows 本地转储目录。
    /// <list type="bullet">
    /// <item>显式设置了 <see cref="SystemCrashDumpsEnvVar"/> 时按该值解析（空串表示禁用）。</item>
    /// <item>仅设置了 <c>LAUNCHER_VI_DATA</c>（测试沙箱）时返回 null，避免测试扫描或触碰宿主机真实的 <c>CrashDumps</c>。</item>
    /// <item>正常运行时返回 <c>%LOCALAPPDATA%\CrashDumps</c>。</item>
    /// </list>
    /// </summary>
    internal static string? ResolveSystemCrashDumpsDir()
    {
        string? overridden = Environment.GetEnvironmentVariable(SystemCrashDumpsEnvVar);
        if (overridden is not null)
        {
            string trimmed = overridden.Trim();
            if (trimmed.Length == 0 || !Path.IsPathFullyQualified(trimmed))
                return null;
            try { return Path.GetFullPath(trimmed); }
            catch (Exception error) when (Unavailable(error)) { return null; }
        }

        string? dataEnv = Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA");
        if (!string.IsNullOrWhiteSpace(dataEnv))
            return null;

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local) || !Path.IsPathFullyQualified(local))
            return null;
        return Path.Combine(local, "CrashDumps");
    }

    internal static IReadOnlySet<string> BuildAllowedSystemExecutables(IEnumerable<string>? extraPortExeNames = null)
    {
        var allowed = new HashSet<string>(BuiltInSystemExecutables, Same);
        if (extraPortExeNames is null)
            return allowed;

        foreach (string raw in extraPortExeNames)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            string name = Path.GetFileName(raw.Trim());
            if (SafeExeName.IsMatch(name) && !DeniedGenericExecutables.Contains(name))
                allowed.Add(name);
        }
        return allowed;
    }

    internal static IReadOnlyList<CrashDumpEntry> Scan(
        string dataDir,
        string logDir,
        string? systemCrashDumpsDir,
        IEnumerable<string>? extraPortExeNames = null,
        DateTime? nowUtc = null,
        int? currentPid = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        DateTime now = nowUtc ?? DateTime.UtcNow;
        int pid = currentPid ?? Environment.ProcessId;
        var results = new List<CrashDumpEntry>();
        var seen = new HashSet<string>(Same);

        ScanArchives(logDir, now, seen, results, token);
        ScanTitleTemp(dataDir, now, seen, results, token);
        if (!string.IsNullOrWhiteSpace(systemCrashDumpsDir))
            ScanSystemCrashDumps(systemCrashDumpsDir, BuildAllowedSystemExecutables(extraPortExeNames), now, pid, seen, results, token);

        results.Sort((left, right) =>
        {
            int byTime = right.LastWriteUtc.CompareTo(left.LastWriteUtc);
            return byTime != 0 ? byTime : right.Bytes.CompareTo(left.Bytes);
        });
        return results;
    }

    internal static CrashDumpUsage Measure(
        string dataDir,
        string logDir,
        string? systemCrashDumpsDir,
        IEnumerable<string>? extraPortExeNames = null,
        DateTime? nowUtc = null,
        int? currentPid = null,
        CancellationToken token = default)
    {
        var items = Scan(dataDir, logDir, systemCrashDumpsDir, extraPortExeNames, nowUtc, currentPid, token);
        int cleanable = 0;
        long totalBytes = 0;
        long cleanableBytes = 0;
        foreach (var item in items)
        {
            totalBytes += item.Bytes;
            if (item.CanClean)
            {
                cleanable++;
                cleanableBytes += item.Bytes;
            }
        }
        return new CrashDumpUsage(items.Count, cleanable, totalBytes, cleanableBytes);
    }

    /// <summary>
    /// 按保守策略自动清理过期或超量的旧崩溃转储：
    /// <list type="number">
    /// <item>正在写入（&lt; 5 分钟）、当前进程 PID 对应的转储与最近 24 小时内的所有转储始终保留。</item>
    /// <item>超过 <paramref name="retentionDays"/> 天的旧转储直接淘汰。</item>
    /// <item>同一来源保留最新份数（归档 5 份 / 系统 CrashDumps 3 份 / 临时目录 2 份），超出部分从最旧起淘汰。</item>
    /// <item>总体积超过 <paramref name="maxTotalMb"/> MB 时从最旧起淘汰，但至少保留 1 份最新未过期转储。</item>
    /// </list>
    /// </summary>
    internal static CrashDumpCleanupResult PruneAuto(
        string dataDir,
        string logDir,
        string? systemCrashDumpsDir,
        IEnumerable<string>? extraPortExeNames = null,
        int retentionDays = DefaultRetentionDays,
        int maxTotalMb = DefaultMaxTotalMb,
        bool skipTitleTemp = false,
        Func<bool>? shouldStop = null,
        DateTime? nowUtc = null,
        int? currentPid = null,
        CancellationToken token = default)
    {
        if (!TryEnterMaintenance())
            return new CrashDumpCleanupResult(0, 0, 0, 0, 0);

        try
        {
            token.ThrowIfCancellationRequested();
            DateTime now = nowUtc ?? DateTime.UtcNow;
            int clampedDays = Math.Clamp(retentionDays <= 0 ? DefaultRetentionDays : retentionDays, MinRetentionDays, MaxRetentionDays);
            int clampedMb = Math.Clamp(maxTotalMb <= 0 ? DefaultMaxTotalMb : maxTotalMb, MinMaxTotalMb, MaxMaxTotalMb);
            long maxTotalBytes = clampedMb * 1024L * 1024L;
            DateTime ageCutoff = now - TimeSpan.FromDays(clampedDays);

            var all = Scan(dataDir, logDir, systemCrashDumpsDir, extraPortExeNames, now, currentPid, token);
            if (all.Count == 0)
                return new CrashDumpCleanupResult(0, 0, 0, 0, 0);

            bool Eligible(CrashDumpEntry entry) =>
                entry.CanClean && !entry.ProtectedFresh && !(skipTitleTemp && entry.Source == CrashDumpSource.TitleTemp);

            var toDelete = new HashSet<string>(Same);

            // 1. 超过保留天数的旧转储。
            foreach (var item in all)
            {
                if (Eligible(item) && item.LastWriteUtc < ageCutoff)
                    toDelete.Add(item.Path);
            }

            // 2. 各来源的份数上限（all 已按 LastWriteUtc 降序排列，前面的更新）。
            foreach (var source in Enum.GetValues<CrashDumpSource>())
            {
                int limit = source switch
                {
                    CrashDumpSource.Archive => MaxArchiveFolders,
                    CrashDumpSource.SystemCrashDump => MaxSystemDumps,
                    _ => MaxTitleTempDumps,
                };
                int keptInSource = 0;
                foreach (var item in all)
                {
                    if (item.Source != source || toDelete.Contains(item.Path))
                        continue;
                    if (keptInSource < limit)
                        keptInSource++;
                    else if (Eligible(item))
                        toDelete.Add(item.Path);
                }
            }

            // 3. 总体积上限：按最旧优先淘汰，但至少保留 1 份最新的未过期转储。
            var surviving = all.Where(item => !toDelete.Contains(item.Path)).ToList();
            long survivingBytes = surviving.Sum(item => item.Bytes);
            if (survivingBytes > maxTotalBytes && surviving.Count > 1)
            {
                string newestSurvivorPath = surviving[0].Path;
                for (int index = surviving.Count - 1; index >= 0 && survivingBytes > maxTotalBytes; index--)
                {
                    var candidate = surviving[index];
                    if (Same.Equals(candidate.Path, newestSurvivorPath) || !Eligible(candidate))
                        continue;
                    toDelete.Add(candidate.Path);
                    survivingBytes -= candidate.Bytes;
                }
            }

            if (toDelete.Count == 0)
                return new CrashDumpCleanupResult(0, 0, 0, all.Count, all.Sum(item => item.Bytes));

            var orderedTargets = all
                .Where(item => toDelete.Contains(item.Path))
                .OrderBy(item => item.LastWriteUtc)
                .ToArray();

            return ExecuteDeletes(orderedTargets, all, skipTitleTemp, shouldStop, token);
        }
        finally
        {
            ExitMaintenance();
        }
    }

    internal static CrashDumpCleanupResult CleanAll(
        string dataDir,
        string logDir,
        string? systemCrashDumpsDir,
        IEnumerable<string>? extraPortExeNames = null,
        bool skipTitleTemp = false,
        Func<bool>? shouldStop = null,
        DateTime? nowUtc = null,
        int? currentPid = null,
        CancellationToken token = default)
    {
        if (!TryEnterMaintenance())
            return new CrashDumpCleanupResult(0, 0, 0, 0, 0);

        try
        {
            token.ThrowIfCancellationRequested();
            var all = Scan(dataDir, logDir, systemCrashDumpsDir, extraPortExeNames, nowUtc, currentPid, token);
            var targets = all
                .Where(item => item.CanClean && !(skipTitleTemp && item.Source == CrashDumpSource.TitleTemp))
                .OrderBy(item => item.LastWriteUtc)
                .ToArray();
            if (targets.Length == 0)
                return new CrashDumpCleanupResult(0, 0, 0, all.Count, all.Sum(item => item.Bytes));
            return ExecuteDeletes(targets, all, skipTitleTemp, shouldStop, token);
        }
        finally
        {
            ExitMaintenance();
        }
    }

    internal static (int Count, long Bytes) DeleteSelected(
        IReadOnlyDictionary<string, (long Bytes, DateTime LastWriteUtc, bool IsDirectory)> selected,
        string dataDir,
        string logDir,
        string? systemCrashDumpsDir,
        IEnumerable<string>? extraPortExeNames = null,
        DateTime? nowUtc = null,
        int? currentPid = null,
        CancellationToken token = default)
    {
        if (selected.Count == 0 || !TryEnterMaintenance())
            return default;

        try
        {
            token.ThrowIfCancellationRequested();
            var live = Scan(dataDir, logDir, systemCrashDumpsDir, extraPortExeNames, nowUtc, currentPid, token);
            int deleted = 0;
            long freed = 0;
            foreach (var item in live)
            {
                token.ThrowIfCancellationRequested();
                if (!item.CanClean || !selected.TryGetValue(item.Path, out var expected))
                    continue;
                if (item.IsDirectory != expected.IsDirectory || item.Bytes != expected.Bytes ||
                    item.LastWriteUtc != expected.LastWriteUtc)
                    continue;
                if (TryDeleteEntry(item))
                {
                    deleted++;
                    freed += item.Bytes;
                }
            }
            return (deleted, freed);
        }
        finally
        {
            ExitMaintenance();
        }
    }

    private static CrashDumpCleanupResult ExecuteDeletes(
        CrashDumpEntry[] targets,
        IReadOnlyList<CrashDumpEntry> snapshot,
        bool skipTitleTemp,
        Func<bool>? shouldStop,
        CancellationToken token)
    {
        int deleted = 0;
        int failed = 0;
        long freed = 0;
        var removed = new HashSet<string>(Same);

        foreach (var item in targets)
        {
            if (token.IsCancellationRequested || shouldStop?.Invoke() == true)
                break;
            if (skipTitleTemp && item.Source == CrashDumpSource.TitleTemp)
                continue;
            if (TryDeleteEntry(item))
            {
                deleted++;
                freed += item.Bytes;
                removed.Add(item.Path);
            }
            else
            {
                failed++;
            }
        }

        int remainingCount = 0;
        long remainingBytes = 0;
        foreach (var item in snapshot)
        {
            if (removed.Contains(item.Path))
                continue;
            remainingCount++;
            remainingBytes += item.Bytes;
        }
        return new CrashDumpCleanupResult(deleted, failed, freed, remainingCount, remainingBytes);
    }

    private static bool TryDeleteEntry(CrashDumpEntry item)
    {
        try
        {
            if (item.IsDirectory)
            {
                if (!Directory.Exists(item.Path))
                    return false;
                var dirInfo = new DirectoryInfo(item.Path);
                if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return false;
                string? parent = Path.GetDirectoryName(item.Path);
                if (string.IsNullOrEmpty(parent) || LauncherPaths.HasReparsePoint(parent, item.Path))
                    return false;
                Directory.Delete(item.Path, recursive: true);
                return true;
            }
            else
            {
                if (!File.Exists(item.Path))
                    return false;
                var fileInfo = new FileInfo(item.Path);
                if (fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return false;
                string? parent = Path.GetDirectoryName(item.Path);
                if (string.IsNullOrEmpty(parent) || !LauncherPaths.TryResolveFileInside(parent, fileInfo.Name, out _))
                    return false;
                File.Delete(item.Path);
                return true;
            }
        }
        catch (Exception error) when (Unavailable(error))
        {
            return false;
        }
    }

    private static void ScanArchives(
        string logDir,
        DateTime nowUtc,
        HashSet<string> seen,
        List<CrashDumpEntry> results,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(logDir))
            return;
        string crashesRoot = ArchiveRootDir(logDir);
        try
        {
            if (!Directory.Exists(crashesRoot) || LauncherPaths.HasReparsePoint(logDir, crashesRoot))
                return;

            foreach (string folderPath in Directory.EnumerateDirectories(crashesRoot))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(folderPath);
                if (!ArchiveFolderName.IsMatch(name))
                    continue;
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
                if (!seen.Add(full))
                    continue;
                if (LauncherPaths.HasReparsePoint(crashesRoot, full))
                    continue;

                var dirInfo = new DirectoryInfo(full);
                if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;

                long bytes = 0;
                int files = 0;
                DateTime newestUtc = dirInfo.LastWriteTimeUtc;
                bool safeContents = true;

                foreach (var entry in dirInfo.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
                {
                    token.ThrowIfCancellationRequested();
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        safeContents = false;
                        break;
                    }
                    if (entry is DirectoryInfo)
                    {
                        safeContents = false;
                        break;
                    }
                    if (entry is FileInfo file)
                    {
                        if (!IsTitleDumpFile(file.Name))
                        {
                            safeContents = false;
                            break;
                        }
                        bytes += file.Length;
                        files++;
                        if (file.LastWriteTimeUtc > newestUtc)
                            newestUtc = file.LastWriteTimeUtc;
                    }
                }

                if (!safeContents)
                    continue;

                bool recentWrite = nowUtc - newestUtc < ActiveWriteGrace;
                bool fresh = nowUtc - newestUtc < FreshShield;
                results.Add(new CrashDumpEntry(
                    CrashDumpSource.Archive,
                    name,
                    full,
                    IsDirectory: true,
                    bytes,
                    files,
                    newestUtc,
                    CanClean: !recentWrite,
                    ProtectedFresh: fresh));
            }
        }
        catch (Exception error) when (Unavailable(error))
        {
        }
    }

    private static void ScanTitleTemp(
        string dataDir,
        DateTime nowUtc,
        HashSet<string> seen,
        List<CrashDumpEntry> results,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(dataDir) || !Directory.Exists(dataDir))
            return;

        string[] roots = [Path.Combine(dataDir, "data"), dataDir];
        foreach (string root in roots)
        {
            try
            {
                if (!Directory.Exists(root) || LauncherPaths.HasReparsePoint(dataDir, root))
                    continue;

                foreach (string titleDir in Directory.EnumerateDirectories(root))
                {
                    token.ThrowIfCancellationRequested();
                    string titleId = Path.GetFileName(titleDir);
                    if (titleId.Length != 8 || !titleId.All(Uri.IsHexDigit))
                        continue;

                    string tempDir = Path.Combine(titleDir, "temp");
                    if (!Directory.Exists(tempDir) || LauncherPaths.HasReparsePoint(root, tempDir))
                        continue;

                    foreach (string filePath in Directory.EnumerateFiles(tempDir, "*", SearchOption.TopDirectoryOnly))
                    {
                        token.ThrowIfCancellationRequested();
                        string fileName = Path.GetFileName(filePath);
                        if (!IsTitleDumpFile(fileName))
                            continue;
                        if (!LauncherPaths.TryResolveFileInside(tempDir, fileName, out string full))
                            continue;
                        if (!seen.Add(full))
                            continue;

                        var info = new FileInfo(full);
                        DateTime lastWriteUtc = info.LastWriteTimeUtc;
                        bool recentWrite = nowUtc - lastWriteUtc < ActiveWriteGrace;
                        bool fresh = nowUtc - lastWriteUtc < FreshShield;
                        results.Add(new CrashDumpEntry(
                            CrashDumpSource.TitleTemp,
                            $"{titleId} · {fileName}",
                            full,
                            IsDirectory: false,
                            info.Length,
                            FileCount: 1,
                            lastWriteUtc,
                            CanClean: !recentWrite,
                            ProtectedFresh: fresh));
                    }
                }
            }
            catch (Exception error) when (Unavailable(error))
            {
            }
        }
    }

    private static void ScanSystemCrashDumps(
        string crashDumpsDir,
        IReadOnlySet<string> allowedExecutables,
        DateTime nowUtc,
        int currentPid,
        HashSet<string> seen,
        List<CrashDumpEntry> results,
        CancellationToken token)
    {
        try
        {
            if (!Directory.Exists(crashDumpsDir))
                return;
            string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(crashDumpsDir));
            string? pathRoot = Path.GetPathRoot(fullRoot);
            if (string.IsNullOrEmpty(pathRoot) || LauncherPaths.HasReparsePoint(pathRoot, fullRoot))
                return;

            foreach (string filePath in Directory.EnumerateFiles(fullRoot, "*.dmp", SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();
                string fileName = Path.GetFileName(filePath);
                var match = SystemDumpFileName.Match(fileName);
                if (!match.Success)
                    continue;
                string exe = match.Groups["exe"].Value;
                if (!allowedExecutables.Contains(exe))
                    continue;
                if (!LauncherPaths.TryResolveFileInside(fullRoot, fileName, out string full))
                    continue;
                if (!seen.Add(full))
                    continue;

                bool isCurrentProcess = int.TryParse(match.Groups["pid"].Value, out int dumpPid) && dumpPid == currentPid;
                var info = new FileInfo(full);
                DateTime lastWriteUtc = info.LastWriteTimeUtc;
                bool recentWrite = nowUtc - lastWriteUtc < ActiveWriteGrace;
                bool fresh = nowUtc - lastWriteUtc < FreshShield;
                results.Add(new CrashDumpEntry(
                    CrashDumpSource.SystemCrashDump,
                    fileName,
                    full,
                    IsDirectory: false,
                    info.Length,
                    FileCount: 1,
                    lastWriteUtc,
                    CanClean: !isCurrentProcess && !recentWrite,
                    ProtectedFresh: fresh));
            }
        }
        catch (Exception error) when (Unavailable(error))
        {
        }
    }

    private static bool TryEnterMaintenance()
    {
        lock (Gate)
        {
            if (_busy)
                return false;
            _busy = true;
            return true;
        }
    }

    private static void ExitMaintenance()
    {
        lock (Gate)
        {
            _busy = false;
        }
    }
}
