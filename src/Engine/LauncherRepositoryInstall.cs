using System.Globalization;

namespace LauncherVI.Engine;

/// <summary>安装失败的原因分类：调用方据此选文案，而不是去猜异常类型。</summary>
internal enum RepositoryInstallFailure
{
    None,
    NoRepository,
    NoVersion,
    NoBuild,
    Quota,
    Authorization,
    Network,
}

/// <summary>一次仓库安装的结果：成功时带登记好的记录，失败时带分类与人话原因。</summary>
internal sealed record RepositoryInstallResult(
    RepositoryInstallFailure Failure,
    string Message,
    InstalledBuild? Build = null,
    int RetryAfterSeconds = 0)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal Exception? Cause { get; init; }
    internal bool Ok => Failure == RepositoryInstallFailure.None && Build is not null;
}

/// <summary>
/// 从本站仓库目录安装一个版本：选版本 → 选构建（按本机显卡）→ 下载（Range / 额度 / SHA-256）→ 登记。
/// 设置页与首页启动按钮共用这一份，避免两处各写一套下载逻辑。
/// </summary>
internal static class LauncherRepositoryInstall
{
    internal static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>指定了版本名就用它，否则优先从适配本机显卡的版本中取最新的那个。</summary>
    internal static RepositoryVersion? PickVersion(RepositoryRecord repository, string? versionName)
    {
        if (versionName is { Length: > 0 })
        {
            var exact = repository.Versions.FirstOrDefault(version => Same(version.Name, versionName));
            if (exact is not null)
                return exact;
        }
        IReadOnlyList<RepositoryVersion> compatible = RepositoryBuildMatcher.FilterCompatibleVersions(
            repository.Versions.Where(version => !version.Retired).ToList(), LauncherGpuInventory.Detect());
        IReadOnlyList<RepositoryVersion> candidates = compatible.Count > 0
            ? compatible
            : repository.Versions.Where(version => !version.Retired).ToList();
        return candidates
            .OrderByDescending(version => LauncherVersionNames.TryParse(version.Name, out var stamp)
                ? (stamp.Date, stamp.Ordinal)
                : (LauncherVersionNames.ParseTime(version.BuiltAt), 0))
            .FirstOrDefault();
    }

    /// <summary>单构建直接用；多构建（NVIDIA / AMD 分开的 EXE）按本机显卡匹配，匹配不上回退第一个可用的。</summary>
    internal static (RepositoryBuild? Build, string Reason) PickBuild(RepositoryVersion version)
    {
        var usable = version.Builds.Where(build => build.Asset.IsUsable).ToList();
        if (usable.Count == 0)
            return (null, "该版本没有可下载的产物");
        if (usable.Count == 1)
            return (usable[0], string.Empty);

        var match = RepositoryBuildMatcher.Select(usable, LauncherGpuInventory.Detect());
        if (match is null)
            return (usable[0], "没有匹配本机显卡的构建，已回退到第一个可用构建");
        return (match.Build, $"已自动匹配构建：{match.Build.Id}");
    }

    /// <summary>
    /// 下载并登记。进度按字节回调，<paramref name="progress"/> 拿到的是原始 Received / Total，
    /// 百分比由界面按自己的分段换算（部署段只占按钮进度的前 20%）。
    /// </summary>
    internal static async Task<RepositoryInstallResult> InstallAsync(
        RepositoryCatalog catalog,
        LauncherSettings settings,
        RepositoryDownloader downloader,
        string repo,
        string? versionName,
        string? accessToken,
        IProgress<(long Received, long Total)>? progress,
        CancellationToken cancellation)
    {
        if (repo.Length == 0 || catalog.Repositories.Count == 0)
            return new RepositoryInstallResult(RepositoryInstallFailure.NoRepository,
                "仓库目录里没有这个仓库");

        var repository = catalog.Repositories.FirstOrDefault(item => Same(item.Repo, repo));
        if (repository is null)
            return new RepositoryInstallResult(RepositoryInstallFailure.NoRepository,
                $"仓库目录里没有 {repo}");

        var version = PickVersion(repository, versionName);
        if (version is null)
            return new RepositoryInstallResult(RepositoryInstallFailure.NoVersion, "这个仓库还没有可用版本");

        var (build, reason) = PickBuild(version);
        if (build is null)
            return new RepositoryInstallResult(RepositoryInstallFailure.NoBuild, reason);

        string directory = settings.RepoDirFor(repository.Repo, version.Name, build.Id);
        try
        {
            var outcome = await downloader.DownloadAsync(build.Asset, directory, accessToken, progress, cancellation,
                    deployRoot: settings.EffectivePortsDir)
                .ConfigureAwait(false);
            var record = LauncherInstalledBuilds.Record(new InstalledBuild
            {
                Repo = repository.Repo,
                Version = version.Name,
                BuildId = build.Id,
                Directory = directory,
                FileName = build.Asset.FileName,
                SizeBytes = build.Asset.SizeBytes,
                Sha256 = build.Asset.Sha256,
                InstalledAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            });
            try
            {
                var migrated = LauncherWorkshopStore.MigrateModsOnRepoUpgrade(record);
                if (migrated.MigratedCount > 0)
                    LauncherLog.Write("repository", $"仓库 {repository.Repo} ({version.Name}) 已自动迁移 {migrated.MigratedCount} 个已安装 Mod。");
            }
            catch (Exception migrateError)
            {
                LauncherLog.Write("repository", $"自动迁移 Mod 时发生异常（不影响仓库部署）：{migrateError.Message}");
            }
            _ = LauncherTelemetryClient.ReportRepoDeployAsync(repository.Repo, CancellationToken.None);
            return new RepositoryInstallResult(RepositoryInstallFailure.None, reason, record);
        }
        catch (RepositoryQuotaException error)
        {
            return new RepositoryInstallResult(RepositoryInstallFailure.Quota, error.Message,
                RetryAfterSeconds: error.RetryAfterSeconds) { Cause = error };
        }
        catch (RepositoryAuthorizationException error)
        {
            return new RepositoryInstallResult(RepositoryInstallFailure.Authorization, "启动器授权已失效") { Cause = error };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException
                                          or UnauthorizedAccessException)
        {
            return new RepositoryInstallResult(RepositoryInstallFailure.Network, error.Message) { Cause = error };
        }
    }
}
