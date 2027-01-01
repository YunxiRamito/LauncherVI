using System.IO;

namespace LauncherVI.Engine;

/// <summary>安装失败的原因分类：调用方据此选文案，而不是去猜异常类型。</summary>
internal enum RepositoryInstallFailure
{
    None,
    NoRepository,
    NoVersion,
    NoBuild,
    Registration,
    Quota,
    Authorization,
    Network,
    MirrorQuota,
    Publication,
    Settings,
}

/// <summary>一次仓库安装的结果：成功时带登记好的记录，失败时带分类与人话原因。</summary>
internal sealed record RepositoryInstallResult(
    RepositoryInstallFailure Failure,
    string Message,
    InstalledBuild? Build = null,
    int RetryAfterSeconds = 0)
{
    internal (string Repo, string Version)? PublicDownload404 { get; init; }
    internal ModMigrationSummary? Migration { get; init; }
    internal RepositoryInstallStage Stage { get; init; } = RepositoryInstallStage.Selection;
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

    /// <summary>明确指定的目标下架时中止。只有未指定目标才自动选版，快照仅用于本地启动。</summary>
    internal static RepositoryVersion? PickVersion(RepositoryRecord repository, string? versionName)
    {
        if (versionName is { Length: > 0 })
            return repository.Versions.FirstOrDefault(version => version.IsLauncherCompatible &&
                !version.Retired && Same(version.Name, versionName));
        var available = repository.Versions.Where(v => v.IsLauncherCompatible && !v.Retired).ToList();
        IReadOnlyList<RepositoryVersion> compatible = RepositoryBuildMatcher.FilterCompatibleVersions(
            available, LauncherGpuInventory.Detect());
        IReadOnlyList<RepositoryVersion> candidates = compatible.Count > 0
            ? compatible
            : available;
        return candidates
            .OrderByDescending(version => LauncherVersionNames.TryParse(version.Name, out var stamp)
                ? (stamp.Date, stamp.Ordinal)
                : (LauncherVersionNames.ParseTime(version.BuiltAt), 0))
            .FirstOrDefault();
    }

    /// <summary>单构建直接用；多构建（NVIDIA / AMD 分开的 EXE）按本机显卡匹配，匹配不上回退第一个可用的。</summary>
    internal static (RepositoryBuild? Build, string Reason) PickBuild(RepositoryVersion version)
    {
        if (!version.IsLauncherCompatible)
            return (null, version.LauncherRequirementLabel("zh-CN"));
        if (version.Retired)
            return (null, "该版本已下架，仅可启动本地已安装的构建");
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

    /// <summary>切换已装版本可以使用退役契约，但只读本机登记和文件，绝不根据快照发起下载。</summary>
    internal static async Task<InstalledBuild?> FindVerifiedLocalAsync(RepositoryCatalog? catalog,
        LauncherSettings settings, string repo, string wanted, CancellationToken cancellation, InstalledBuild? exact = null)
    {
        if (wanted.Length == 0)
            return null;

        var repository = catalog?.Find(repo);
        var version = repository?.Versions.FirstOrDefault(v => Same(v.Name, wanted));
        if (version is { IsLauncherCompatible: false }) return null;
        var installed = LauncherInstalledBuilds.Load()
            .Where(item => Same(item.Repo, repo) && Same(item.Version, wanted)
                && (exact is null || Same(item.BuildId, exact.BuildId) && Same(item.Directory, exact.Directory)
                    && Same(item.FileName, exact.FileName) && Same(item.Sha256, exact.Sha256) && Same(item.Source, exact.Source))
                && !LauncherInstalledBuilds.HasPendingInstall(item.Directory)).ToList();

        // 手工导入保留原目录。退役版本仍需匹配留存的官方构建，不能仅凭本地摘要启动。
        var adopted = installed.Where(item => Same(item.Source, "adopt")).ToList();
        foreach (var item in adopted)
        {
            cancellation.ThrowIfCancellationRequested();
            if (version is { Retired: true }
                && !version.Builds.Any(build => LauncherRepositoryContractCache.MatchesBuild(item, build)))
                continue;
            if (!RepositoryDownloader.IsSha256(item.Sha256) || !Path.IsPathFullyQualified(item.Directory)
                || Path.IsPathRooted(item.FileName) || !item.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || !LauncherPaths.TryResolveFileInside(item.Directory, item.FileName, out string executable))
                continue;
            try
            {
                if (new FileInfo(executable).Length == item.SizeBytes
                    && await RepositoryDownloader.MatchesAsync(executable, item.Sha256, cancellation).ConfigureAwait(false))
                    return item;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LauncherLog.Write("repository", $"本地纳管版本无法复用：{error.Message}");
            }
        }
        if (repository is null || version is null)
            return null;

        var candidates = version.Builds.Where(build => RepositoryDownloader.IsSha256(build.Asset.Sha256)
            && installed.Any(item => LauncherRepositoryContractCache.MatchesBuild(item, build))).ToList();
        if (candidates.Count == 0)
            return null;
        var selected = candidates.Count == 1 ? candidates[0]
            : RepositoryBuildMatcher.Select(candidates, LauncherGpuInventory.Detect())?.Build ?? candidates[0];
        var record = installed.First(item => LauncherRepositoryContractCache.MatchesBuild(item, selected));
        string expected = settings.RepoDirFor(repository.Repo, version.Name, selected.Id);
        if (!Path.IsPathFullyQualified(expected) || !Same(expected, record.Directory)
            || !LauncherPaths.TryResolveFileInside(settings.EffectivePortsDir, Path.Combine(expected, record.FileName),
                out string path))
            return null;
        try
        {
            if (new FileInfo(path).Length == selected.Asset.SizeBytes
                && await RepositoryDownloader.MatchesAsync(path, selected.Asset.Sha256, cancellation).ConfigureAwait(false))
                return record;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("repository", $"本地构建无法复用：{error.Message}");
        }
        return null;
    }

    /// <summary>
    /// 下载并登记。进度按字节回调，<paramref name="progress"/> 拿到的是原始 Received / Total，
    /// 百分比由界面按自己的分段换算（部署段只占按钮进度的前 20%）。
    /// </summary>
    internal static async Task<RepositoryInstallResult> InstallAsync(
        Func<LauncherSettings> readSettings, Func<string, CancellationToken, Task<IDisposable>> acquireRepoLock,
        RepositoryCatalog catalog,
        LauncherSettings settings,
        RepositoryDownloader downloader,
        string repo,
        string? versionName,
        string? accessToken,
        IProgress<(long Received, long Total)>? progress,
        CancellationToken cancellation, RepositoryDownloadTrace? trace = null, bool deferMods = false,
        Func<Task<IDisposable>>? acquireWriteLock = null, Action<InstalledBuild>? commitSettings = null,
        Func<InstalledBuild, string?, IReadOnlySet<string>?, IReadOnlySet<string>?, ModMigrationSummary>? migrate = null)
    {
        if (repo.Length == 0 || catalog.Repositories.Count == 0)
            return new RepositoryInstallResult(RepositoryInstallFailure.NoRepository,
                "仓库目录里没有这个仓库");

        var repository = catalog.Repositories.FirstOrDefault(item => Same(item.Repo, repo));
        if (repository is null)
            return new RepositoryInstallResult(RepositoryInstallFailure.NoRepository,
                $"仓库目录里没有 {repo}");

        var version = PickVersion(repository, versionName);
        if (version is null && repository.Versions.FirstOrDefault(v => !v.IsLauncherCompatible &&
            (string.IsNullOrEmpty(versionName) || Same(v.Name, versionName))) is { } blocked)
            return new RepositoryInstallResult(RepositoryInstallFailure.NoVersion,
                blocked.LauncherRequirementLabel(settings.Ui.Language));
        if (version is null)
            return new RepositoryInstallResult(RepositoryInstallFailure.NoVersion,
                versionName is { Length: > 0 } ? "所选版本已不可下载，请刷新目录后重新选择" : "这个仓库还没有可用版本");

        var (build, reason) = PickBuild(version);
        if (trace != null)
        {
            trace.TargetVersion = version.Name;
            trace.TargetBuild = build?.Id;
        }
        if (build is null)
            return new RepositoryInstallResult(RepositoryInstallFailure.NoBuild, reason);

        return await InstallSelectedAsync(readSettings, acquireRepoLock, repository, version, build, settings, downloader, accessToken,
            progress, cancellation, trace, deferMods, acquireWriteLock, commitSettings, reason, migrate).ConfigureAwait(false);
    }

    // The manual picker passes its exact build. Automatic paths select once in InstallAsync.
    // commitSettings runs synchronously under the same lease and must throw on failed persistence.
    internal static async Task<RepositoryInstallResult> InstallSelectedAsync(
        Func<LauncherSettings> readSettings, Func<string, CancellationToken, Task<IDisposable>> acquireRepoLock,
        RepositoryRecord repository,
        RepositoryVersion version, RepositoryBuild build, LauncherSettings settings, RepositoryDownloader downloader,
        string? accessToken, IProgress<(long Received, long Total)>? progress, CancellationToken cancellation,
        RepositoryDownloadTrace? trace, bool deferMods, Func<Task<IDisposable>>? acquireWriteLock,
        Action<InstalledBuild>? commitSettings, string reason = "",
        Func<InstalledBuild, string?, IReadOnlySet<string>?, IReadOnlySet<string>?, ModMigrationSummary>? migrate = null)
    {
        RepositoryDeployment? deployment = null;
        try
        {
            deployment = new RepositoryDeployment(settings, repository, version, build);
            await deployment.PrepareAsync(downloader, accessToken, progress, cancellation, trace).ConfigureAwait(false);
            InstalledBuild record;
            ModMigrationSummary? migration = null;
            using (var writeLease = await (acquireWriteLock?.Invoke()
                ?? acquireRepoLock(repository.Repo, cancellation))
                .ConfigureAwait(false))
            {
                settings = readSettings();
                record = await deployment.PublishAsync(settings, readSettings, cancellation).ConfigureAwait(false);
                try
                {
                    commitSettings?.Invoke(record);
                }
                catch (Exception error)
                {
                    return new RepositoryInstallResult(RepositoryInstallFailure.Settings,
                        $"构建已安装并登记，设置保存失败。请重试登记：{error.Message}", record)
                        { Cause = error, Stage = deployment.Stage };
                }
                if (!deferMods && migrate is not null)
                {
                    try
                    {
                        var profile = RepositoryExtras.ChoicesFor(settings.LaunchProfileFor(repository.Repo),
                            RepositoryExtras.ChoiceScope(record.Version, record.BuildId));
                        var excluded = RepositoryExtras.MigrationExclusions(profile);
                        var chosen = excluded == null ? null : RepositoryExtras.ParseIdList(profile.GetValueOrDefault(RepositoryExtras.ChosenKey));
                        migration = migrate(record,
                            settings.Stats.LastLaunchedDirectory(repository.Repo), excluded, chosen);
                        foreach (var warning in migration.Warnings) LauncherLog.Write("repository", warning);
                    }
                    catch (Exception migrateError)
                    {
                        LauncherLog.Write("repository", $"自动迁移 Mod 时发生异常（不影响仓库部署）：{migrateError.Message}");
                        migration = new ModMigrationSummary(0, 0, [], [migrateError.Message]);
                    }
                }
            }
            try { progress?.Report((record.SizeBytes, record.SizeBytes)); }
            catch (Exception error) { LauncherLog.Write("repository", $"部署完成通知失败：{error.Message}"); }
            _ = LauncherTelemetryClient.ReportRepoDeployAsync(repository.Repo, CancellationToken.None);
            return new RepositoryInstallResult(RepositoryInstallFailure.None, reason, record)
            {
                Migration = migration,
                Stage = commitSettings == null ? deployment.Stage : RepositoryInstallStage.SettingsRegistered,
            };
        }
        catch (RepositoryMirrorQuotaException error)
        {
            return new RepositoryInstallResult(RepositoryInstallFailure.MirrorQuota, error.Message)
                { Cause = error, Stage = RepositoryInstallStage.Download };
        }
        catch (RepositoryQuotaException error)
        {
            return new RepositoryInstallResult(RepositoryInstallFailure.Quota, error.Message,
                RetryAfterSeconds: error.RetryAfterSeconds) { Cause = error, Stage = RepositoryInstallStage.Download };
        }
        catch (RepositoryAuthorizationException error)
        {
            return new RepositoryInstallResult(RepositoryInstallFailure.Authorization, "启动器授权已失效")
                { Cause = error, Stage = RepositoryInstallStage.Download };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (RepositoryPublicDownloadNotFoundException error)
        {
            return new RepositoryInstallResult(RepositoryInstallFailure.Network, error.Message)
            {
                Cause = error,
                PublicDownload404 = (repository.Repo, version.Name),
                Stage = RepositoryInstallStage.Download,
            };
        }
        catch (Exception error) when (deployment?.Stage is RepositoryInstallStage.Registration
            or RepositoryInstallStage.RolledBack or RepositoryInstallStage.RecoveryRequired)
        {
            return new RepositoryInstallResult(RepositoryInstallFailure.Registration,
                $"无法保存启动契约或安装登记：{error.Message}") { Cause = error, Stage = deployment.Stage };
        }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException
                                          or UnauthorizedAccessException or ArgumentException)
        {
            var stage = deployment?.Stage ?? RepositoryInstallStage.Selection;
            var failure = stage == RepositoryInstallStage.Download
                ? RepositoryInstallFailure.Network : RepositoryInstallFailure.Publication;
            return new RepositoryInstallResult(failure, error.Message) { Cause = error, Stage = stage };
        }
        finally { deployment?.Dispose(); }
    }
}
