using System.Globalization;
using System.IO;

namespace LauncherVI.Engine;

internal enum RepositoryInstallStage
{
    Selection, Download, WaitingForLock, Publication, Registration, RolledBack, RecoveryRequired,
    BuildRegistered, SettingsRegistered
}

/// <summary>One selected build. The caller holds the port operation lease throughout installation.</summary>
internal sealed class RepositoryDeployment : IDisposable
{
    private readonly RepositoryVersion _version;
    private readonly RepositoryBuild _build;
    private readonly string _root;
    private readonly string _directory;
    private readonly string _destination;
    private readonly string _stage;
    private readonly string _candidate;
    private readonly string _backup;
    private readonly string _repo;
    private readonly InstalledBuild? _original;

    internal RepositoryInstallStage Stage { get; private set; } = RepositoryInstallStage.Download;

    internal RepositoryDeployment(LauncherSettings settings, RepositoryRecord repository,
        RepositoryVersion version, RepositoryBuild build)
    {
        _version = version;
        _build = build;
        _repo = repository.Repo;
        _root = settings.EffectivePortsDir;
        _directory = settings.RepoDirFor(_repo, version.Name, build.Id);
        if (!Path.IsPathFullyQualified(_root) || !Path.IsPathFullyQualified(_directory))
            throw new InvalidDataException("仓库位置还没定：请先在设置里选择游戏目录");
        if (string.IsNullOrWhiteSpace(_repo) || version.Retired || !version.IsLauncherCompatible || !repository.Versions.Contains(version)
            || !version.Builds.Contains(build) || !build.Asset.IsUsable
            || !RepositoryDownloader.IsSha256(build.Asset.Sha256)
            || Same(build.Asset.FileName, LauncherInstalledBuilds.PendingInstall)
            || Path.GetFileName(build.Asset.FileName) != build.Asset.FileName
            || build.Asset.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || build.Asset.FileName.TrimEnd(' ', '.') != build.Asset.FileName)
            throw new InvalidDataException("所选构建不可用或缺少有效的 SHA-256");
        _destination = Path.Combine(_directory, build.Asset.FileName);
        _stage = Path.Combine(_root, $".launchervi-stage-{Guid.NewGuid():N}");
        _candidate = Path.Combine(_stage, build.Asset.FileName);
        _backup = Path.Combine(_stage, $"{Guid.NewGuid():N}.bak");
        ValidateTarget(settings);
        _original = Owner();
    }

    private static bool Same(string a, string b) => LauncherRepositoryInstall.Same(a, b);

    private void ValidateTarget(LauncherSettings settings)
    {
        if (!Same(settings.EffectivePortsDir, _root)
            || !Same(settings.RepoDirFor(_repo, _version.Name, _build.Id), _directory)
            || !LauncherPaths.TryResolveInside(_root, _directory, out var full) || Same(full, _root)
            || LauncherPaths.HasReparsePoint(_root, _directory) || LauncherPaths.HasReparsePoint(_root, _stage))
            throw new InvalidDataException("仓库位置已变化、越界或存在链接，请重新选择");
        if (Path.Exists(_destination) && !LauncherPaths.TryResolveFileInside(_root, _destination, out _))
            throw new InvalidDataException("目标文件不能是链接或目录");
    }

    private InstalledBuild? Owner()
    {
        InstalledBuild? owner = null;
        foreach (var item in LauncherInstalledBuilds.ReadForRemoval())
        {
            bool sameKey = Same(item.Repo, _repo) && Same(item.Version, _version.Name) && Same(item.BuildId, _build.Id);
            bool sameDirectory = Same(Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.Directory)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(_directory)));
            if (!sameDirectory && !sameKey) continue;
            if (!sameKey || !sameDirectory || owner != null || Same(item.Source, "adopt")
                || !Same(item.FileName, _build.Asset.FileName))
                throw new InvalidDataException("仓库目录或构建已有其他登记，已保留原文件");
            owner = item;
        }
        return owner;
    }

    private async Task<bool> MatchesAsync(string path, CancellationToken cancellation) =>
        LauncherPaths.TryResolveFileInside(_root, path, out var file)
        && new FileInfo(file).Length == _build.Asset.SizeBytes
        && await RepositoryDownloader.MatchesAsync(file, _build.Asset.Sha256, cancellation).ConfigureAwait(false);

    internal async Task PrepareAsync(RepositoryDownloader downloader, string? accessToken,
        IProgress<(long Received, long Total)>? progress, CancellationToken cancellation, RepositoryDownloadTrace? trace)
    {
        cancellation.ThrowIfCancellationRequested();
        if (trace != null) trace.AssetId = _build.Asset.AssetId;
        if (!await MatchesAsync(_destination, cancellation).ConfigureAwait(false))
        {
            await downloader.DownloadAsync(_build.Asset, _stage, accessToken, progress, cancellation,
                deployRoot: _root, trace: trace, reusePackage: true, resumeByDigest: true).ConfigureAwait(false);
        }
        cancellation.ThrowIfCancellationRequested();
        Stage = RepositoryInstallStage.WaitingForLock;
    }

    // Called only under the repository write lease. Local reuse, cache hits and network transfers
    // all have to prove the same target and content again after waiting.
    internal async Task<InstalledBuild> PublishAsync(LauncherSettings settings, CancellationToken cancellation)
    {
        Stage = RepositoryInstallStage.Publication;
        cancellation.ThrowIfCancellationRequested();
        ValidateTarget(settings);
        var owner = Owner();
        bool pending = LauncherInstalledBuilds.HasPendingInstall(_directory);
        if (pending) Stage = RepositoryInstallStage.RecoveryRequired;
        bool reuse = await MatchesAsync(_destination, cancellation).ConfigureAwait(false);
        bool replace = !reuse && File.Exists(_destination);
        if ((!reuse || owner == null) &&
            (owner?.InstalledAt != _original?.InstalledAt || owner?.Sha256 != _original?.Sha256))
            throw new InvalidDataException("下载期间安装登记已变化，请重试");
        if (!reuse)
        {
            if (replace && (owner == null || !RepositoryDownloader.IsSha256(owner.Sha256)
                || new FileInfo(_destination).Length != owner.SizeBytes
                || !await RepositoryDownloader.MatchesAsync(_destination, owner.Sha256, cancellation).ConfigureAwait(false)))
                throw new InvalidDataException("目标文件未登记或已被修改，已保留原文件");
            if (!await MatchesAsync(_candidate, cancellation).ConfigureAwait(false))
                throw new InvalidDataException("待发布文件已变化，请重新下载");
        }

        bool registered = reuse && owner != null && LauncherRepositoryContractCache.MatchesBuild(owner, _build);
        var entry = registered ? owner! : new InstalledBuild
        {
            Repo = _repo, Version = _version.Name, BuildId = _build.Id,
            Directory = _directory, FileName = _build.Asset.FileName,
            SizeBytes = _build.Asset.SizeBytes, Sha256 = _build.Asset.Sha256,
            InstalledAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            Extras = owner?.Extras,
        };
        RepositoryInstallIntent? intent = null;
        void Publish()
        {
            // Different repository keys can normalize to the same folder. Recheck inside
            // the contract gate after all asynchronous hashing, before changing any files.
            var current = Owner();
            if (current?.InstalledAt != owner?.InstalledAt || current?.Sha256 != owner?.Sha256)
                throw new InvalidDataException("安装登记已变化，请重试");
            ValidateTarget(LauncherRuntime.Settings);
            cancellation.ThrowIfCancellationRequested();
            if (!reuse) Directory.CreateDirectory(_directory);
            if (!reuse || pending)
            {
                Stage = RepositoryInstallStage.RecoveryRequired;
                intent = RepositoryInstallIntent.Begin(_root, entry, owner, replace ? _backup : null, pending);
            }
            else if (LauncherInstalledBuilds.HasPendingInstall(_directory))
                throw new IOException("另一项安装正在登记，请稍后重试。");
            if (replace) File.Replace(_candidate, _destination, _backup);
            else if (!reuse) File.Move(_candidate, _destination);
            // No cancellation or progress callbacks until the build and contract agree.
            Stage = RepositoryInstallStage.Registration;
        }
        try
        {
            LauncherRepositoryContractCache.RecordInstalled(_version, entry, registered, Publish);
            // The index and contract are already committed. A marker cleanup failure
            // must never roll back just the executable.
            Stage = RepositoryInstallStage.RecoveryRequired;
            intent?.Complete();
            Stage = RepositoryInstallStage.BuildRegistered;
            return entry;
        }
        catch (Exception registration) when (Stage == RepositoryInstallStage.Registration)
        {
            Stage = RepositoryInstallStage.RecoveryRequired;
            if (!reuse)
            {
                try
                {
                    if (!await MatchesAsync(_destination, CancellationToken.None).ConfigureAwait(false))
                        throw new IOException("刚发布的文件已变化，已停止回滚");
                    if (replace) File.Replace(_backup, _destination, null);
                    else File.Delete(_destination);
                }
                catch (Exception restore)
                {
                    string detail = replace ? $"，原文件保留在 {_backup}" : string.Empty;
                    throw new IOException($"登记失败且文件回滚未完成{detail}：{restore.Message}",
                        new AggregateException(registration, restore));
                }
            }
            if (registration is not AggregateException && !pending)
            {
                intent?.Complete();
                Stage = reuse ? RepositoryInstallStage.Registration : RepositoryInstallStage.RolledBack;
            }
            throw;
        }
        finally { intent?.Dispose(); }
    }

    public void Dispose()
    {
        // Never recursively remove unexpected files, or a backup needed for manual recovery.
        if (!Directory.Exists(_stage) || LauncherPaths.HasReparsePoint(_root, _stage)) return;
        try
        {
            File.Delete(_candidate);
            if (Stage == RepositoryInstallStage.BuildRegistered) File.Delete(_backup);
            if (!File.Exists(_backup)) Directory.Delete(_stage);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("repository", $"仓库暂存清理未完成：{error.Message}");
        }
    }
}
