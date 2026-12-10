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
    internal static async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellation, Action<string>? log = null,
        bool includeSourceBuilds = true)
    {
        var settings = LauncherSettingsStore.Current;
        var result = new UpdateCheckResult { CheckedAt = DateTime.UtcNow.ToString("o") };
        int skipped = 0;
        _ = includeSourceBuilds;

        var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
        RepositoryCatalog repoCatalog = await downloader.FetchCatalogAsync(cancellation).ConfigureAwait(false);
        log?.Invoke($"仓库目录已载入：{repoCatalog.Repositories.Count} 个仓库（本站目录）");

        // 汇总本机已安装的仓库（launcher-builds.json 优先，兼容旧版 settings.Installed）
        var installedByRepo = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var build in LauncherInstalledBuilds.Load())
        {
            if (string.IsNullOrWhiteSpace(build.Repo) || string.IsNullOrWhiteSpace(build.Version))
                continue;
            if (!installedByRepo.TryGetValue(build.Repo, out string? existing)
                || IsCatalogVersionNewer(existing, build.Version))
            {
                installedByRepo[build.Repo] = build.Version;
            }
        }
        foreach (var (repo, entry) in settings.Installed.ToArray())
        {
            if (entry.IsAdopted || entry.IsBuilt)
                continue;
            if (!installedByRepo.ContainsKey(repo) && !string.IsNullOrWhiteSpace(entry.Version))
                installedByRepo[repo] = entry.Version;
        }

        foreach (var (repo, currentVersion) in installedByRepo)
        {
            cancellation.ThrowIfCancellationRequested();
            result.CheckedCount += 1;

            var repository = repoCatalog.Repositories.FirstOrDefault(item => LauncherRepositoryInstall.Same(item.Repo, repo));
            if (repository is null)
            {
                skipped += 1;
                log?.Invoke($"{repo} 跳过：本站仓库目录中未收录");
                continue;
            }

            var latestVersion = LauncherRepositoryInstall.PickVersion(repository, versionName: null);
            if (latestVersion is null)
            {
                skipped += 1;
                continue;
            }

            if (!IsCatalogVersionNewer(currentVersion, latestVersion.Name, latestVersion.BuiltAt))
                continue;

            var (build, _) = LauncherRepositoryInstall.PickBuild(latestVersion);
            if (build is null || !build.Asset.IsUsable)
            {
                skipped += 1;
                continue;
            }

            result.Updates.Add(new UpdateCandidate
            {
                Repo = repository.Repo,
                Title = string.IsNullOrWhiteSpace(repository.Name)
                    ? latestVersion.DisplayName
                    : $"{repository.Name} {latestVersion.DisplayName}",
                CurrentVersion = currentVersion,
                LatestVersion = latestVersion.Name,
                PublishedAt = latestVersion.BuiltAt,
                AssetName = build.Asset.FileName,
                AssetUrl = string.Empty,
                AssetSize = build.Asset.SizeBytes,
            });
        }

        result.Updates = result.Updates
            .OrderByDescending(update => ParseDate(update.PublishedAt))
            .ToList();

        settings.Updates.LastCheckAt = result.CheckedAt;
        settings.Updates.LastResult = result;
        LauncherSettingsStore.Save(settings);
        log?.Invoke(FormatSummary(result.Updates));
        if (skipped > 0)
            log?.Invoke($"{skipped} 个仓库在目录中暂无可用更新，已跳过");
        return result;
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

    /// <summary>One-line summary for the UI.</summary>
    internal static string FormatSummary(IReadOnlyList<UpdateCandidate> updates)
    {
        if (updates.Count == 0)
            return "所有仓库都是最新版本";

        var shown = updates.Take(3)
            .Select(update => update.LatestVersion.Length > 0 ? $"{update.Repo} {update.LatestVersion}" : update.Repo);
        string tail = updates.Count > 3 ? " 等" : string.Empty;
        return $"{updates.Count} 个仓库有新版本：{string.Join('、', shown)}{tail}";
    }

    /// <summary>通过本站仓库目录（api.ramirinko.top / R2）下载并安装最新版本。</summary>
    internal static async Task<DeployOutcome> ApplyAsync(LauncherJob job, string repo, LauncherAdapterRegistry registry,
        LauncherCatalog catalog, CancellationToken cancellation)
    {
        _ = registry;
        _ = catalog;

        var settings = LauncherSettingsStore.Current;
        var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
        RepositoryCatalog repoCatalog = await downloader.FetchCatalogAsync(cancellation).ConfigureAwait(false);

        var install = await LauncherRepositoryInstall.InstallAsync(
            repoCatalog,
            settings,
            downloader,
            repo,
            versionName: null,
            accessToken: LauncherAccountClient.CurrentAccessToken,
            progress: null,
            cancellation).ConfigureAwait(false);

        if (!install.Ok || install.Build is not { } build)
        {
            string message = string.IsNullOrWhiteSpace(install.Message) ? "从本站仓库目录下载失败" : install.Message;
            job.Log(message, "warn");
            return new DeployOutcome { Error = message };
        }

        // 同步更新旧版 settings.Installed 登记，保证两处状态一致。
        var installedPort = new InstalledPort
        {
            Repo = build.Repo,
            Version = build.Version,
            PortDir = build.Directory,
            ExePath = Path.Combine(build.Directory, build.FileName),
            SizeBytes = build.SizeBytes,
            DeployedAt = build.InstalledAt,
        };
        settings.Installed[build.Repo] = installedPort;
        LauncherSettingsStore.Save(settings);

        if (settings.Precompile.ClearOnVersionChange && settings.SeenVersions.TryGetValue(build.Repo, out var seen) &&
            seen.Length > 0 && !string.Equals(seen, build.Version, StringComparison.Ordinal))
        {
            job.Log($"版本 {seen} → {build.Version}，清理旧着色器缓存", "warn");
            LauncherPrecompile.ClearCache(settings, build.Repo);
        }

        job.Log($"已从本站仓库目录更新到 {build.Version}");
        return new DeployOutcome { Ok = true, Port = installedPort };
    }
}
