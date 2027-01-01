using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal enum VersionKind
{
    Unknown,
    Semver,
    Date,
    Build,
}

internal sealed class ParsedVersion
{
    internal string Raw { get; init; } = string.Empty;
    internal List<int> Numbers { get; init; } = [];
    internal DateTime? Date { get; init; }
    internal VersionKind Kind { get; init; } = VersionKind.Unknown;
}

internal sealed class UpdateDiff
{
    internal bool HasUpdate { get; init; }
    internal string Current { get; init; } = string.Empty;
    internal string Latest { get; init; } = string.Empty;
    internal string Reason { get; init; } = string.Empty;
    internal AdapterRelease? Release { get; init; }
}

/// <summary>
/// Update engine: compares the version recorded for a deployed port against the
/// newest release of the same repository.
///
/// Version styles seen in the wild:
///   v2026.11.29.01                numbers [2026,11,29,1]  -> date
///   checkpoint-jogavel-2026-11-25 numbers [2026,11,25]    -> date
///   build-768                     numbers [768]           -> build
///   v0.5.8 / 0.1.0                numbers [0,5,8]         -> semver
///   local / ''                    no numbers              -> unknown
/// An unparseable version never becomes an update: comparison returns 0, so a
/// local build is never nagged about.
/// </summary>
internal static class LauncherUpdates
{
    private const int DateMinYear = 1900;
    private const int DefaultIntervalMinutes = 60;
    private const int MinIntervalMinutes = 5;
    private static readonly TimeSpan FallbackMinDelta = TimeSpan.FromMinutes(1);
    private static readonly Regex Digits = new(@"[0-9]+", RegexOptions.Compiled);

    internal static ParsedVersion ParseVersion(string? text)
    {
        string raw = text ?? string.Empty;
        var numbers = Digits.Matches(raw).Select(match =>
            int.TryParse(match.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0)
            .ToList();

        VersionKind kind = VersionKind.Unknown;
        if (numbers.Count >= 4 && numbers[0] >= DateMinYear)
            kind = VersionKind.Date;
        else if (Regex.IsMatch(raw, "build", RegexOptions.IgnoreCase))
            kind = VersionKind.Build;
        else if (numbers.Count is >= 1 and <= 3 && numbers.All(number => number < DateMinYear))
            kind = VersionKind.Semver;

        return new ParsedVersion
        {
            Raw = raw,
            Numbers = numbers,
            Date = ParseDateFromNumbers(numbers),
            Kind = kind,
        };
    }

    private static DateTime? ParseDateFromNumbers(IReadOnlyList<int> numbers)
    {
        if (numbers.Count < 3)
            return null;
        int year = numbers[0];
        int month = numbers[1];
        int day = numbers[2];
        if (year is < DateMinYear or > 9999 || month is < 1 or > 12 || day is < 1 or > 31)
            return null;
        try
        {
            var date = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);
            return date.Year == year && date.Month == month && date.Day == day ? date : null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Numeric comparison with zero padding, so [1] and [1,0,0] are equal.</summary>
    private static int CompareNumbers(IReadOnlyList<int> left, IReadOnlyList<int> right)
    {
        int length = Math.Max(left.Count, right.Count);
        for (int index = 0; index < length; index += 1)
        {
            int a = index < left.Count ? left[index] : 0;
            int b = index < right.Count ? right[index] : 0;
            if (a != b)
                return a < b ? -1 : 1;
        }
        return 0;
    }

    /// <summary>Returns -1 / 0 / 1; 0 also means "impossible to tell".</summary>
    internal static int CompareVersions(string? left, string? right)
    {
        var a = ParseVersion(left);
        var b = ParseVersion(right);
        if (a.Numbers.Count == 0 || b.Numbers.Count == 0)
            return 0;

        // A date-style tag beats a plain semantic version, unless the "semver" is
        // really a date in disguise (first number looks like a year).
        if (a.Kind == VersionKind.Date && b.Kind == VersionKind.Semver && b.Numbers[0] < DateMinYear)
            return 1;
        if (b.Kind == VersionKind.Date && a.Kind == VersionKind.Semver && a.Numbers[0] < DateMinYear)
            return -1;

        return CompareNumbers(a.Numbers, b.Numbers);
    }

    internal static bool IsUnversioned(string? version)
    {
        string text = (version ?? string.Empty).Trim();
        return text.Length == 0 || string.Equals(text, "local", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Decide whether one deployed port has an update.</summary>
    internal static UpdateDiff DiffRelease(InstalledPort? entry, IReadOnlyList<AdapterRelease>? releases)
    {
        string current = entry?.Version ?? string.Empty;
        var release = releases is null ? null : LauncherDeploy.PickRelease(releases);
        if (release is null)
            return new UpdateDiff { Current = current, Reason = "没有可用的发布版本" };

        string latest = release.Tag ?? string.Empty;

        // First time this repo is recorded (or a local build): never auto-overwrite.
        if (IsUnversioned(current))
            return new UpdateDiff { Current = current, Latest = latest, Reason = "首次记录版本", Release = release };

        int comparison = CompareVersions(latest, current);
        if (comparison > 0)
            return new UpdateDiff { HasUpdate = true, Current = current, Latest = latest, Reason = "有新版本", Release = release };
        if (comparison < 0)
            return new UpdateDiff { Current = current, Latest = latest, Reason = "本地版本更新", Release = release };

        // Numbers equal but tags differ (re-published build): fall back to
        // timestamps, but only with a real margin.
        if (!string.Equals(latest, current, StringComparison.Ordinal) &&
            DateTime.TryParse(release.PublishedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var published) &&
            DateTime.TryParse(entry?.DeployedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var deployed) &&
            published - deployed > FallbackMinDelta)
        {
            return new UpdateDiff { HasUpdate = true, Current = current, Latest = latest, Reason = "发布页有更新的构建", Release = release };
        }

        return new UpdateDiff { Current = current, Latest = latest, Reason = "已是最新", Release = release };
    }

    /// <summary>Bytes to download for a release: the best artifact, else the sum of assets.</summary>
    internal static long ReleaseSize(AdapterRelease? release)
    {
        var assets = release?.Assets ?? [];
        if (assets.Count == 0)
            return 0;
        var adapter = new LauncherAdapter();
        var picked = LauncherDeploy.PickAsset(assets, adapter);
        if (picked is not null && picked.Size > 0)
            return picked.Size;
        return assets.Sum(asset => asset.Size);
    }

    /// <summary>过滤出尚未向用户提醒过的仓库更新（提醒过的仓库该版本下次不再重复提醒）。</summary>
    internal static List<UpdateCandidate> FilterUnnotifiedUpdates(
        IReadOnlyList<UpdateCandidate>? updates,
        IReadOnlyDictionary<string, string>? notifiedRepoVersions) =>
        UpdateSettings.FilterUnnotifiedUpdates(updates, notifiedRepoVersions);

    /// <summary>记录已向用户提醒过的仓库最新版本，用于跨启动和定时检查去重。</summary>
    internal static bool MarkUpdatesNotified(
        IDictionary<string, string> notifiedRepoVersions,
        IReadOnlyList<UpdateCandidate>? updates) =>
        UpdateSettings.MarkUpdatesNotified(notifiedRepoVersions, updates);

    /// <summary>Should the automatic check run now?</summary>
    internal static bool ShouldCheck(LauncherSettings settings, DateTime? now = null)
    {
        if (!settings.Updates.AutoCheck)
            return false;

        string lastCheckAt = settings.Updates.LastCheckAt;
        if (lastCheckAt.Length == 0)
            return true;
        if (!DateTime.TryParse(lastCheckAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var last))
            return true;

        int interval = settings.Updates.IntervalMinutes > 0 ? settings.Updates.IntervalMinutes : DefaultIntervalMinutes;
        interval = Math.Max(MinIntervalMinutes, interval);
        return (now ?? DateTime.UtcNow) - last >= TimeSpan.FromMinutes(interval);
    }

    /// <summary>
    /// 检查已安装仓库的新版本：统一走本站仓库目录（api.ramirinko.top / R2），
    /// 不再直连上游 GitHub / Gitea Releases，避免拉到未适配测试版或国内直连超时。
    /// </summary>
    internal static async Task<UpdateCheckResult> CheckAsync(LauncherRepositoryRegistration registration,
        CancellationToken cancellation, Action<string>? log = null)
    {
        var result = new UpdateCheckResult { CheckedAt = DateTime.UtcNow.ToString("o") };

        var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
        // An installed-only snapshot cannot tell us about new releases. Preserve the last successful check.
        RepositoryCatalog repoCatalog = await downloader.FetchCatalogAsync(cancellation, allowOffline: false).ConfigureAwait(false);
        log?.Invoke($"仓库目录已载入：{repoCatalog.Repositories.Count} 个仓库（本站目录）");

        // 汇总本机还在磁盘上的已装构建（launcher-builds.json 优先，兼容旧版 settings.Installed）。
        var installedByRepo = new Dictionary<string, List<InstalledBuild>>(StringComparer.OrdinalIgnoreCase);
        foreach (var build in LauncherInstalledBuilds.Load())
        {
            if (string.IsNullOrWhiteSpace(build.Repo) || string.IsNullOrWhiteSpace(build.Version))
                continue;
            if (LauncherInstalledBuilds.Find(build.Repo, build.Version, build.BuildId) is null)
                continue;
            if (!installedByRepo.TryGetValue(build.Repo, out var list))
                installedByRepo[build.Repo] = list = [];
            list.Add(build);
        }
        foreach (var (repo, version) in registration.InstalledVersions())
        {
            if (!installedByRepo.ContainsKey(repo))
                installedByRepo[repo] = [new InstalledBuild { Repo = repo, Version = version }];
        }

        var adapters = LauncherGpuInventory.Detect();
        foreach (var (repo, builds) in installedByRepo)
        {
            cancellation.ThrowIfCancellationRequested();
            var repository = repoCatalog.Repositories.FirstOrDefault(item => LauncherRepositoryInstall.Same(item.Repo, repo));
            if (repository is null)
            {
                result.SkippedCount++;
                log?.Invoke($"{repo} 跳过：本站仓库目录中未收录");
                continue;
            }

            var target = FindCatalogUpdate(repository, builds, adapters, out bool compared);
            if (!compared)
            {
                result.SkippedCount++;
                log?.Invoke($"{repo} 跳过：目录中找不到已安装版本或可供比较的兼容版本");
                continue;
            }
            if (target is null)
                continue;

            var (build, _) = LauncherRepositoryInstall.PickBuild(target.Latest);
            if (build is null || !build.Asset.IsUsable)
            {
                result.SkippedCount++;
                log?.Invoke($"{repo} 跳过：新版没有可用的安装包");
                continue;
            }

            string repoLabel = repository.Repo.Contains('/') ? repository.Repo.Split('/')[^1] : repository.Repo;
            result.Updates.Add(new UpdateCandidate
            {
                Repo = repository.Repo,
                Title = $"{repoLabel} {target.Latest.DisplayName}",
                CurrentVersion = target.Current.Name,
                LatestVersion = target.Latest.Name,
                CurrentLabel = target.Current.DisplayName,
                LatestLabel = target.Latest.DisplayName,
                PublishedAt = target.Latest.BuiltAt,
                AssetName = build.Asset.FileName,
                AssetUrl = string.Empty,
                AssetSize = build.Asset.SizeBytes,
            });
        }

        result.CheckedCount = installedByRepo.Count - result.SkippedCount;
        result.Updates = result.Updates
            .OrderByDescending(update => ParseDate(update.PublishedAt))
            .ToList();

        cancellation.ThrowIfCancellationRequested();
        UpdateCheckResult? newer = null;
        bool superseded = false;
        bool saved = registration.CommitUpdateCheck(draft =>
        {
            cancellation.ThrowIfCancellationRequested();
            var checkedAt = ParseDate(result.CheckedAt);
            var lastCheck = ParseDate(draft.Updates.LastCheckAt);
            var previous = draft.Updates.LastResult;
            var cached = previous is null ? DateTime.MinValue : ParseDate(previous.CheckedAt);
            if (cached > checkedAt && cached >= lastCheck)
            {
                newer = previous;
                return false;
            }
            // A newer timestamp alone cannot authorize installing packages from this late response.
            if (lastCheck > checkedAt)
            {
                superseded = true;
                return false;
            }
            draft.Updates.LastCheckAt = result.CheckedAt;
            draft.Updates.LastResult = result;
            return true;
        }, (live, draft) =>
        {
            live.Updates.LastCheckAt = draft.Updates.LastCheckAt;
            live.Updates.LastResult = draft.Updates.LastResult;
        });
        if (newer is not null) return newer;
        if (superseded) throw new IOException("本次仓库检查已过期，未找到对应的新结果，请重新检查。");
        if (!saved) throw new IOException("已检查仓库更新，但未能保存检查结果，请重新加载设置后重试");
        log?.Invoke($"仓库更新检查完成：已比对 {result.CheckedCount} 个，可更新 {result.Updates.Count} 个，跳过 {result.SkippedCount} 个");
        return result;
    }

    /// <summary>一次「有更新」的判定结果：已装的最新版本，与目录里同仓库同显卡品牌的最新版本。</summary>
    internal sealed record CatalogUpdateTarget(RepositoryVersion Current, RepositoryVersion Latest);

    /// <summary>目录里的测试构建（版本标签或内部标识带 test）：只在玩家本来就装着测试构建时才推荐。</summary>
    internal static bool IsTestVersion(RepositoryVersion version) =>
        version.DisplayName.Contains("test", StringComparison.OrdinalIgnoreCase) ||
        version.Name.Contains("test", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 同仓库、同显卡品牌的「最新」跟随规则：
    /// <list type="bullet">
    /// <item>「已装」取已装构建里最新的那个版本（与仓库面板同一口径 <see cref="LauncherVersionOrder"/>：目录自定义版本号优先、构建时间兜底）；</item>
    /// <item>候选只看和已装构建同显卡品牌的版本；已装构建没声明品牌（通用包）就按本机显卡过滤；</item>
    /// <item>测试构建不当作更新推荐（已装的就是测试构建时除外）；</item>
    /// <item>只有候选里最新的那个严格排在已装版本之前才算更新 —— 已经装了最新就不再提示。</item>
    /// </list>
    /// 已装版本在目录里找不到（被下架 / 改名）时无从比较，返回 null。
    /// </summary>
    internal static CatalogUpdateTarget? FindCatalogUpdate(RepositoryRecord repository,
        IReadOnlyList<InstalledBuild> installedBuilds, IReadOnlyList<GpuAdapter> adapters) =>
        FindCatalogUpdate(repository, installedBuilds, adapters, out _);

    // 没有可比版本和已是最新都会返回 null，只有完成比对的仓库才能计入已检查。
    private static CatalogUpdateTarget? FindCatalogUpdate(RepositoryRecord repository,
        IReadOnlyList<InstalledBuild> installedBuilds, IReadOnlyList<GpuAdapter> adapters, out bool compared)
    {
        compared = false;
        var installed = new List<(RepositoryVersion Version, InstalledBuild Build)>();
        foreach (InstalledBuild item in installedBuilds)
        {
            var version = repository.Versions.FirstOrDefault(entry => LauncherRepositoryInstall.Same(entry.Name, item.Version));
            if (version is not null)
                installed.Add((version, item));
        }
        if (installed.Count == 0)
            return null;

        var current = installed.OrderBy(entry => entry.Version, LauncherVersionOrder.NewestFirst).First();
        IReadOnlyList<string> vendors = current.Version.Builds
            .FirstOrDefault(entry => LauncherRepositoryInstall.Same(entry.Id, current.Build.BuildId))?.Vendors ?? [];

        IEnumerable<RepositoryVersion> candidates = vendors.Count > 0
            ? repository.Versions.Where(version => version.Builds.Any(build =>
                build.Asset.IsUsable && RepositoryBuildMatcher.MatchesSelectedVendors(build, vendors)))
            : RepositoryBuildMatcher.FilterCompatibleVersions(repository.Versions, adapters)
                .Where(version => version.Builds.Any(build => build.Asset.IsUsable));
        if (!IsTestVersion(current.Version))
            candidates = candidates.Where(version => !IsTestVersion(version));
        // 本地快照补回的「已下架」版本只能用来启动，不能当更新目标。
        candidates = candidates.Where(version => !version.Retired && version.IsLauncherCompatible);

        var latest = candidates.OrderBy(version => version, LauncherVersionOrder.NewestFirst).FirstOrDefault();
        compared = latest is not null;
        if (latest is null || LauncherRepositoryInstall.Same(latest.Name, current.Version.Name))
            return null;
        return LauncherVersionOrder.CompareNewestFirst(latest, current.Version) < 0
            ? new CatalogUpdateTarget(current.Version, latest)
            : null;
    }

    /// <summary>判断站点目录中的目标版本是否严格新于当前已装版本。</summary>
    internal static bool IsCatalogVersionNewer(string? currentVersion, string? latestVersion, string? latestBuiltAt = null)
    {
        string current = (currentVersion ?? string.Empty).Trim();
        string latest = (latestVersion ?? string.Empty).Trim();
        if (current.Length == 0 || latest.Length == 0)
            return false;
        if (string.Equals(current, latest, StringComparison.OrdinalIgnoreCase))
            return false;

        bool hasCurStamp = LauncherVersionNames.TryParse(current, out var curStamp);
        bool hasLatStamp = LauncherVersionNames.TryParse(latest, out var latStamp);
        if (hasCurStamp && hasLatStamp)
        {
            if (latStamp.Date != curStamp.Date)
                return latStamp.Date > curStamp.Date;
            return latStamp.Ordinal > curStamp.Ordinal;
        }

        int cmp = CompareVersions(current, latest);
        if (cmp != 0)
            return cmp < 0;

        if (!string.IsNullOrWhiteSpace(latestBuiltAt) && hasCurStamp)
        {
            DateTime builtAt = LauncherVersionNames.ParseTime(latestBuiltAt);
            if (builtAt != DateTime.MinValue)
                return builtAt.Date > curStamp.Date;
        }
        return false;
    }

    private static DateTime ParseDate(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : DateTime.MinValue;

    /// <summary>只安装本批检查时选定的版本。目标缺失时不得退回自动选版。</summary>
    internal static async Task<PortUpdateResult> ApplyAsync(LauncherRepositoryRegistration registration,
        LauncherJob job, string repo, string? targetVersion,
        CancellationToken cancellation, RepositoryDownloadTrace? trace = null, bool deferMods = false,
        Action<ModMigrationSummary>? reportMigration = null,
        IProgress<(long Received, long Total)>? progress = null,
        Func<Task<IDisposable>>? acquireWriteLock = null,
        Action<LauncherSettings, RepositoryCatalog, InstalledBuild>? beforeRegister = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(targetVersion))
            return new PortUpdateResult { Error = "更新目标已失效，请重新检查更新" };
        var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
        RepositoryCatalog repoCatalog = await downloader.FetchCatalogAsync(cancellation, allowOffline: false).ConfigureAwait(true);
        cancellation.ThrowIfCancellationRequested();
        InstalledPort? installedPort = null;
        var install = await LauncherRepositoryInstall.InstallAsync(
            registration.ReadSettings, registration.AcquireWriteLock, repoCatalog,
            registration.ReadSettings(),
            downloader,
            repo,
            versionName: targetVersion,
            accessToken: LauncherAccountClient.CurrentAccessToken,
            progress: progress,
            cancellation, trace, deferMods, acquireWriteLock,
            commitSettings: record =>
            {
                beforeRegister?.Invoke(registration.ReadSettings(), repoCatalog, record);
                installedPort = registration.Commit(record);
            },
            migrate: RepositoryMigration.MigrateDefaultMods).ConfigureAwait(true);

        if (!install.Ok || install.Build is not { } build)
        {
            string message = string.IsNullOrWhiteSpace(install.Message) ? "从本站仓库目录下载失败" : install.Message;
            job.Log(message, "warn");
            return new PortUpdateResult { Error = message, Skipped = install.Failure == RepositoryInstallFailure.MirrorQuota };
        }

        cancellation.ThrowIfCancellationRequested();
        var settings = registration.ReadSettings();
        if (settings.Precompile.ClearOnVersionChange && settings.SeenVersions.TryGetValue(build.Repo, out var seen) &&
            seen.Length > 0 && !string.Equals(seen, build.Version, StringComparison.Ordinal))
        {
            job.Log($"版本 {seen} → {build.Version}，清理旧着色器缓存", "warn");
            await Task.Run(() => LauncherPrecompile.ClearCache(settings, build.Repo), cancellation).ConfigureAwait(false);
        }

        job.Log($"已从本站仓库目录更新到 {build.Version}");
        if (install.Migration is { } migration) reportMigration?.Invoke(migration);
        return new PortUpdateResult { Port = installedPort, Build = build };
    }
}

internal sealed class PortUpdateResult
{
    internal InstalledPort? Port { get; init; }
    internal InstalledBuild? Build { get; init; }
    internal string? Error { get; init; }
    internal bool Skipped { get; init; }
    internal bool Ok => Port is not null && Build is not null;
}
