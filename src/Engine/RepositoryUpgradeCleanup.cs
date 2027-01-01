using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using static LauncherVI.Engine.LauncherRepositoryInstall;

namespace LauncherVI.Engine;

// 偏好中仅保存新旧构建的联合指纹。删除目标始终从当前完整登记解析，不信任偏好里的路径。
internal sealed record RepositoryUpgradeCleanup(InstalledBuild Previous, InstalledBuild Current, string DirectoryStamp)
{
    private static string Identity(InstalledBuild build) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { build.Repo, build.Version, build.BuildId, build.Directory,
            build.FileName, build.Source, build.InstalledAt, build.Sha256, build.SizeBytes })));

    private static string Stamp(RemovalDirectoryId id) => $"{id.Volume:X16}{id.Low:X16}{id.High:X16}";
    internal string Token => Identity(Previous) + Identity(Current) + DirectoryStamp;

    private static VersionRemovalPlan Plan(LauncherSettings settings, InstalledBuild previous, InstalledBuild current,
        RemovalProtection protection)
    {
        static InstalledVersionSnapshot Snapshot(InstalledBuild build, bool active) => new(build.Version, build.Version, "", build.InstalledAt,
            [build.BuildId], [build.Directory], [], active, true);
        return LauncherRepositoryRemoval.PlanVersionRemoval(previous.Repo,
            [Snapshot(previous, false), Snapshot(current, true)], previous.Version, [], [], false, true, false,
            LauncherPaths.DataDir, settings.GameDir, protection);
    }

    private static bool Managed(LauncherSettings settings, InstalledBuild build) =>
        (build.Source == "" || Same(build.Source, "repository")) && !string.IsNullOrWhiteSpace(build.InstalledAt) &&
        build.Sha256 is { Length: 64 } && RepositoryDownloader.IsSha256(build.Sha256) && build.SizeBytes > 0 &&
        Same(Path.GetFileName(build.FileName), build.FileName) && Same(Path.GetExtension(build.FileName), ".exe") &&
        Same(settings.RepoDirFor(build.Repo, build.Version, build.BuildId), build.Directory);

    private static bool Active(LauncherSettings settings, InstalledBuild build) =>
        settings.FindInstalled(build.Repo) is { } port && Same(port.Source, "repository") &&
        Same(port.Version, build.Version) && Same(port.PortDir, build.Directory) && Same(port.Exe, build.FileName);

    // 在更新写锁内、提交新启动版本之前调用。只有真实升级可以产生候选，且不能按版本批量移出其它构建。
    internal static RepositoryUpgradeCleanup? Capture(LauncherSettings settings, RepositoryCatalog catalog, InstalledBuild next)
    {
        string repo = next.Repo;
        if (!RepositoryExtras.RemoveOldEnabled(settings.LaunchProfileFor(repo)) || settings.FindInstalled(repo) is not { } port ||
            Same(port.Version, next.Version) || catalog.Find(repo) is not { } record) return null;
        var oldVersion = record.Versions.FirstOrDefault(v => Same(v.Name, port.Version));
        var newVersion = record.Versions.FirstOrDefault(v => Same(v.Name, next.Version));
        if (oldVersion == null || newVersion == null || LauncherVersionOrder.CompareNewestFirst(newVersion, oldVersion) >= 0)
            return null;
        var records = LauncherInstalledBuilds.ReadForRemoval();
        var old = records.Where(b => Same(b.Repo, repo) && Same(b.Version, port.Version)).ToArray();
        if (old.Length != 1 || !Active(settings, old[0]) || !Managed(settings, old[0]) || !Managed(settings, next) ||
            Same(old[0].Directory, next.Directory) || !oldVersion.Builds.Any(b => LauncherRepositoryContractCache.MatchesBuild(old[0], b)) ||
            !newVersion.Builds.Any(b => LauncherRepositoryContractCache.MatchesBuild(next, b))) return null;
        var plan = Plan(settings, old[0], next, new RemovalProtection(settings.EffectivePortsDir, [next.Directory]));
        return plan.DiskPlan.Identities?.GetValueOrDefault(old[0].Directory) is { } id ? new(old[0], next, Stamp(id)) : null;
    }

    internal bool IsCurrent(LauncherSettings settings) => Active(settings, Current) &&
        RepositoryExtras.RemoveOldEnabled(settings.LaunchProfileFor(Current.Repo));

    internal static RepositoryUpgradeCleanup? Resolve(LauncherSettings settings, string repo, IReadOnlyList<InstalledBuild> records)
    {
        var profile = settings.LaunchProfileFor(repo);
        if (!RepositoryExtras.RemoveOldEnabled(profile) || !profile.TryGetValue(RepositoryExtras.PreviousBuildKey, out var token) ||
            token is not { Length: 176 }) return null;
        var builds = records.Where(b => Same(b.Repo, repo)).ToArray();
        var current = builds.FirstOrDefault(b => Active(settings, b) && Identity(b) == token[64..128]);
        var previous = builds.FirstOrDefault(b => Identity(b) == token[..64]);
        if (previous == null || current == null || Same(previous.Version, current.Version) || Same(previous.Directory, current.Directory) ||
            builds.Count(b => Same(b.Version, previous.Version)) != 1 || !Managed(settings, previous) || !Managed(settings, current))
            return null;
        return new(previous, current, token[128..]);
    }

    internal bool MatchesPlan(VersionRemovalPlan plan) => plan.Scope == RepositoryRemovalScope.SingleVersionKeepCurrent &&
        Same(plan.Repo, Previous.Repo) && Same(plan.TargetVersion ?? "", Previous.Version) && !plan.RemovesShaderCache &&
        plan.PlannedShaderFolders.Count == 0 && plan.DiskPlan.Refused.Count == 0 && plan.DiskPlan.BlockedReason == null &&
        plan.DiskPlan.Folders.Count == 1 && Same(plan.DiskPlan.Folders[0], Previous.Directory) &&
        plan.DiskPlan.Protection != null && plan.DiskPlan.Identities?.GetValueOrDefault(Previous.Directory) is { } id &&
        Stamp(id) == DirectoryStamp;

    // 附加组件清单不包含逐文件摘要，无法证明配置、存档、Mod 是否由用户修改过。
    internal bool CanRemove(LauncherSettings settings)
    {
        bool Present(InstalledBuild build) => !LauncherInstalledBuilds.HasPendingInstall(build.Directory) &&
            LauncherPaths.TryResolveFileInside(settings.EffectivePortsDir, Path.Combine(build.Directory, build.FileName), out var path) &&
            new FileInfo(path).Length == build.SizeBytes;
        return Resolve(settings, Current.Repo, LauncherInstalledBuilds.ReadForRemoval())?.Token == Token &&
            Present(Current) && Present(Previous) && Directory.EnumerateFileSystemEntries(Previous.Directory).Take(2).Count() == 1;
    }

    internal async Task<RepositoryRemovalOutcome> ExecuteAsync(LauncherSettings settings, VersionRemovalPlan plan)
    {
        using var cache = DownloadPackageCache.BeginBatch();
        if (!OperatingSystem.IsWindows() || !MatchesPlan(plan) || !CanRemove(settings) || DownloadPackageCache.Overlaps(Previous.Directory))
            throw new IOException("旧版本或当前版本无法核实，已保留旧版。");

        // 哈希校验和删除必须使用同一份句柄。先锁定两份文件和父目录，避免校验期间替换任一版本。
        using var currentDirectory = OpenLocked(Current.Directory, directory: true, remove: false);
        using var previousDirectory = OpenLocked(Previous.Directory, directory: true, remove: true);
        const int fileIdInfo = 18;
        if (!GetFileInformationByHandleEx(previousDirectory, fileIdInfo, out var id, 24) || Stamp(id) != DirectoryStamp)
            throw new IOException("确认后安装目录已变化，已保留旧版。");

        using var current = OpenLocked(Path.Combine(Current.Directory, Current.FileName), directory: false, remove: false);
        using var currentFile = new FileStream(current, FileAccess.Read);
        using (var previous = OpenLocked(Path.Combine(Previous.Directory, Previous.FileName), directory: false, remove: true))
        using (var previousFile = new FileStream(previous, FileAccess.Read))
        {
            if (!await MatchesAsync(currentFile, Current).ConfigureAwait(false) ||
                !await MatchesAsync(previousFile, Previous).ConfigureAwait(false))
                throw new IOException("旧版本或当前版本无法核实，已保留旧版。");

            var fresh = Plan(settings, Previous, Current, plan.DiskPlan.Protection!);
            if (!MatchesPlan(fresh) || !CanRemove(settings)) throw new IOException("确认后安装目录已变化，已保留旧版。");
            MarkForDeletion(previous);
        }
        // 只标记已确认的原目录。若新增文件，系统拒绝移除非空目录，不按路径回退或递归。
        MarkForDeletion(previousDirectory);
        return new(true, "", [Previous.Directory], []);
    }

    private static async Task<bool> MatchesAsync(FileStream file, InstalledBuild build) =>
        file.Length == build.SizeBytes &&
        Same(Convert.ToHexString(await SHA256.HashDataAsync(file).ConfigureAwait(false)), build.Sha256);

    private static SafeFileHandle OpenLocked(string path, bool directory, bool remove)
    {
        const uint readAttributes = 0x80, read = 0x80000000, delete = 0x10000, openExisting = 3;
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000, sequential = 0x08000000;
        var handle = CreateFileW(path, (directory ? readAttributes : read) | (remove ? delete : 0),
            directory ? FileShare.Read : FileShare.None, IntPtr.Zero, openExisting,
            openReparsePoint | (directory ? backupSemantics : sequential), IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || (File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) !=
                (directory ? FileAttributes.Directory : 0))
                throw new IOException("无法锁定原始安装目录和文件，已保留旧版。");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void MarkForDeletion(SafeFileHandle handle)
    {
        const int fileDispositionInfo = 4;
        byte delete = 1;
        if (!SetFileInformationByHandle(handle, fileDispositionInfo, ref delete, sizeof(byte)))
            throw new IOException("无法删除已确认的旧版本文件或空目录。");
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out RemovalDirectoryId id, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref byte delete, uint size);
}
