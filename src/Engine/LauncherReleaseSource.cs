using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>上游站点的 releases 接口形状。目前只认这两种，别的站点一律跳过。</summary>
internal enum ReleaseHostKind
{
    Unknown = 0,
    GitHub,
    Gitea,
}

/// <summary>
/// 「这个仓库的发布信息该去哪儿问」的结论。
/// <para>
/// 以前更新检查写死 <c>api.github.com</c>：Darner / Mandy / foxhound 的上游在 Gitea
/// （<c>git.gtahub.st</c> / <c>git.leonida.now</c>），于是每次检查都拿一个
/// <c>GitHub 返回 HTTP 404</c> 收场，而界面上还写着「所有仓库都是最新版本」——
/// 404 被当成了「检查过了」。现在先按契约里的上游地址解析 host，再决定去问谁。
/// </para>
/// </summary>
internal sealed class ReleaseSource
{
    internal string Repo { get; init; } = string.Empty;

    /// <summary>解析用的上游地址（契约 <c>source.url</c> / 适配清单 <c>url</c> / 兜底 github.com）。</summary>
    internal string Url { get; init; } = string.Empty;

    /// <summary><c>contract</c> / <c>adapter</c> / <c>default</c>：这个地址是从哪来的。</summary>
    internal string Origin { get; init; } = "default";

    internal string Host { get; init; } = string.Empty;
    internal string Owner { get; init; } = string.Empty;
    internal string Name { get; init; } = string.Empty;
    internal ReleaseHostKind Kind { get; init; }
    internal string ReleasesUrl { get; init; } = string.Empty;
    internal string PageBase { get; init; } = string.Empty;

    /// <summary>非空 = 这个仓库不该查、也查不了，直接跳过（日志写 info，不写成失败）。</summary>
    internal string SkipReason { get; init; } = string.Empty;

    internal bool Supported => SkipReason.Length == 0;

    internal string OriginLabel => Origin switch
    {
        "contract" => "契约 source.url",
        "adapter" => "适配清单 url",
        _ => "默认 github.com",
    };

    /// <summary>日志里的一行说法：<c>git.gtahub.st（契约 source.url）</c>。</summary>
    internal string Describe() => Host.Length > 0 ? $"{Host}（{OriginLabel}）" : OriginLabel;
}

/// <summary>一次 releases 查询的结果；失败也不抛，交给调用方写一行日志。</summary>
internal sealed class ReleaseQuery
{
    internal bool Ok { get; init; }
    internal IReadOnlyList<AdapterRelease> Releases { get; init; } = [];

    /// <summary>没有拿到列表时的中文原因（含 HTTP 状态），写进 <c>[updates]</c> 日志。</summary>
    internal string Note { get; init; } = string.Empty;
}

/// <summary>
/// 发布源解析与查询。
/// <para>
/// <b>host 解析规则</b>（按顺序取第一个能用的）：
/// <list type="number">
/// <item>契约里这一版声明的上游地址 —— 仓库目录 <c>repos[].versions[].source.url</c>
/// （也就是 version.json 里那条 source），例如 <c>https://git.gtahub.st/TrustNo1/Darner</c>。</item>
/// <item>适配清单里该仓库的 <c>url</c>。</item>
/// <item>兜底 <c>https://github.com/&lt;repo&gt;</c>（老行为，保证没有契约的仓库照旧能查）。</item>
/// </list>
/// 只认 HTTPS；HTTP 仅放行回环地址（本地桩 / 调试），其余跳过。
/// host 是 <c>github.com</c> 走 GitHub REST（owner/repo 取路径前两段）；
/// 其它 host 一律按 Gitea 试（owner/repo 取路径后两段 —— Gitea 常把镜像挂在
/// <c>/github/owner--repo</c> 这种前缀下）。
/// </para>
/// <para>
/// <b>跳过判定</b>：地址不是 HTTPS、看不出 owner/repo、接口 404 / 401 / 403 / 429、
/// 返回的不是 release 列表、上游一个版本都没有 —— 这些都不算「检查过了」，
/// 而是「没查成」，由调用方记一行 info 并计入跳过数。
/// </para>
/// </summary>
internal static class LauncherReleaseSource
{
    /// <summary>与 <c>RepositoryDownloader.CatalogUrl</c> 一致：仓库目录（含 source.url 的那份契约）。</summary>
    private const string DefaultCatalogUrl = "https://api.ramirinko.top/repos";

    /// <summary>与 <c>RepositoryDownloader.CatalogUrlVariable</c> 一致：本地改契约时用的调试覆盖。</summary>
    private const string CatalogUrlVariable = "LAUNCHER_REPOSITORY_CATALOG_URL";

    private const int MaxCatalogBytes = 8 * 1024 * 1024;
    private const int MaxReleasesBytes = 4 * 1024 * 1024;

    /// <summary>契约里的上游地址能缓存多久：一天够用，改契约后最多晚一天生效。</summary>
    private static readonly TimeSpan ContractTtl = TimeSpan.FromHours(12);

    /// <summary>拉契约失败后的冷却时间，免得每次检查都再撞一次。</summary>
    private static readonly TimeSpan ContractRetryDelay = TimeSpan.FromMinutes(10);

    private static readonly SemaphoreSlim ContractGate = new(1, 1);
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, string> Empty = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex SegmentPattern = new("^[A-Za-z0-9_.-]+$", RegexOptions.Compiled);

    private static IReadOnlyDictionary<string, string>? _contracts;
    private static DateTime _contractsFetchedAt = DateTime.MinValue;
    private static DateTime _contractsNextAttempt = DateTime.MinValue;

    /// <summary>契约文件（<c>&lt;cache&gt;/release-sources.json</c>）：离线时也记得上次解析出的 host。</summary>
    private static string CacheFile => Path.Combine(LauncherPaths.CacheDir, "release-sources.json");

    // ------------------------------------------------------------------ 契约来源（source.url）

    /// <summary>
    /// 读仓库目录里每个仓库的上游地址（repo → url）。任何失败都只记一行 info 并返回上次的结果，
    /// 绝不抛——更新检查不能因为目录暂时拉不到就整轮失败。
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, string>> ContractSourceUrlsAsync(
        CancellationToken cancellation)
    {
        lock (CacheGate)
        {
            if (_contracts is not null && DateTime.UtcNow - _contractsFetchedAt < ContractTtl)
                return _contracts;
        }

        await ContractGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            // 拿锁之前可能已经有人刷过了。
            lock (CacheGate)
            {
                if (_contracts is not null && DateTime.UtcNow - _contractsFetchedAt < ContractTtl)
                    return _contracts;
                if (_contracts is null)
                    _contracts = ReadCacheFile() ?? Empty;
                if (DateTime.UtcNow < _contractsNextAttempt)
                    return _contracts;
            }

            string url = CatalogUrl();
            try
            {
                var document = await LauncherNet.GetTextAsync(url, null, MaxCatalogBytes, cancellation,
                    TimeSpan.FromSeconds(25)).ConfigureAwait(false);
                var parsed = ParseContracts(document.Body);
                if (parsed.Count == 0)
                {
                    lock (CacheGate)
                        _contractsNextAttempt = DateTime.UtcNow + ContractRetryDelay;
                    LauncherLog.Write("updates", "仓库目录里没有读到任何 source.url，本轮按默认 github.com 检查");
                    return _contracts;
                }

                lock (CacheGate)
                {
                    _contracts = parsed;
                    _contractsFetchedAt = DateTime.UtcNow;
                    _contractsNextAttempt = DateTime.MinValue;
                }
                WriteCacheFile(parsed);
                LauncherLog.Write("updates", $"仓库目录上游地址：{parsed.Count} 个仓库（{new Uri(url).Host}）");
                return _contracts;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                              or JsonException or UriFormatException or ArgumentException
                                              or OperationCanceledException or TaskCanceledException)
            {
                if (cancellation.IsCancellationRequested)
                    throw;
                lock (CacheGate)
                    _contractsNextAttempt = DateTime.UtcNow + ContractRetryDelay;
                LauncherLog.Write("updates",
                    $"读仓库目录上游地址失败（{error.Message}），本轮按已知的 source.url / github.com 检查");
                return _contracts;
            }
        }
        finally
        {
            ContractGate.Release();
        }
    }

    private static string CatalogUrl()
    {
        string configured = Environment.GetEnvironmentVariable(CatalogUrlVariable)?.Trim() ?? string.Empty;
        return configured.Length > 0 ? configured : DefaultCatalogUrl;
    }

    /// <summary>
    /// 从仓库目录里取每个仓库最新一版的 <c>source.url</c>。
    /// 文档既可能是数组，也可能是 <c>{ "repos": [...] }</c>（接口两种都出现过）。
    /// </summary>
    internal static Dictionary<string, string> ParseContracts(string json)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
            return map;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return map;
        }

        JsonArray? list = root switch
        {
            JsonArray array => array,
            JsonObject obj when obj["repos"] is JsonArray repos => repos,
            _ => null,
        };
        if (list is null)
            return map;

        foreach (JsonNode? node in list)
        {
            if (node is not JsonObject item)
                continue;
            string repo = Text(item["repo"]);
            if (repo.Length == 0 || item["versions"] is not JsonArray versions)
                continue;

            // 新版本排在最前面；第一个带 source.url 的版本就是当前要用的上游。
            foreach (JsonNode? versionNode in versions)
            {
                if (versionNode is not JsonObject version || version["source"] is not JsonObject source)
                    continue;
                string url = Text(source["url"]);
                if (url.Length == 0)
                    continue;
                map[repo] = url;
                break;
            }
        }
        return map;
    }

    private static IReadOnlyDictionary<string, string>? ReadCacheFile()
    {
        try
        {
            string file = CacheFile;
            if (!File.Exists(file))
                return null;
            var root = JsonNode.Parse(File.ReadAllText(file),
                documentOptions: new JsonDocumentOptions { MaxDepth = 32 });
            if (root?["sources"] is not JsonObject sources)
                return null;
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (repo, value) in sources)
            {
                if (value is JsonValue item && item.TryGetValue(out string? url) && url.Length > 0)
                    map[repo] = url;
            }
            return map.Count > 0 ? map : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or InvalidOperationException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private static void WriteCacheFile(IReadOnlyDictionary<string, string> map)
    {
        try
        {
            var sources = new JsonObject();
            foreach (var (repo, url) in map.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                sources[repo] = url;

            var root = new JsonObject
            {
                ["fetchedAt"] = DateTime.UtcNow.ToString("o"),
                ["sources"] = sources,
            };
            LauncherPaths.EnsureDir(Path.GetDirectoryName(CacheFile) ?? LauncherPaths.CacheDir);
            LauncherPaths.WriteAllTextAtomic(CacheFile, root.ToJsonString(IndentedJson));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LauncherLog.Write("updates", $"缓存上游地址失败：{error.Message}");
        }
    }

    // ------------------------------------------------------------------ 解析

    /// <summary>按「契约 → 适配清单 → github.com」的顺序定下发布源；不做网络请求。</summary>
    internal static ReleaseSource Resolve(string repo, string? contractUrl, string? adapterUrl)
    {
        string contract = (contractUrl ?? string.Empty).Trim();
        if (contract.Length > 0)
            return Parse(repo, contract, "contract");

        string adapter = (adapterUrl ?? string.Empty).Trim();
        if (adapter.Length > 0)
            return Parse(repo, adapter, "adapter");

        return Parse(repo, $"https://github.com/{repo}", "default");
    }

    private static ReleaseSource Parse(string repo, string url, string origin)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return Skipped(repo, url, origin, $"上游地址不是合法 URL：{url}");
        if (!IsAllowedScheme(uri))
            return Skipped(repo, url, origin, $"上游地址不是 HTTPS：{url}");
        if (uri.UserInfo.Length > 0)
            return Skipped(repo, url, origin, "上游地址里带了账号信息，跳过");

        string host = uri.Host.ToLowerInvariant();
        bool github = host is "github.com" or "www.github.com";
        var (owner, name) = SplitOwnerName(uri, repo, github);
        if (owner.Length == 0 || name.Length == 0)
            return Skipped(repo, url, origin, $"上游地址里看不出 owner/repo：{url}");

        string pageBase = uri.GetLeftPart(UriPartial.Authority);
        string releases = github
            ? $"https://api.github.com/repos/{owner}/{name}/releases?per_page=30"
            : $"{pageBase}/api/v1/repos/{owner}/{name}/releases?limit=30";

        return new ReleaseSource
        {
            Repo = repo,
            Url = url,
            Origin = origin,
            Host = host,
            Owner = owner,
            Name = name,
            Kind = github ? ReleaseHostKind.GitHub : ReleaseHostKind.Gitea,
            ReleasesUrl = releases,
            PageBase = $"{pageBase}/{owner}/{name}",
        };
    }

    /// <summary>
    /// 只认 HTTPS；HTTP 仅用于回环地址（本地桩 / 调试）。镜像或自建站点用明文地址时不查。
    /// </summary>
    private static bool IsAllowedScheme(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);

    /// <summary>
    /// GitHub 的 owner/repo 是路径前两段（后面可能跟着 /tree/…）；
    /// Gitea 的镜像常挂在 <c>/github/owner--repo</c> 这类前缀下，所以取后两段。
    /// 都取不到就退回契约里的 repo 键。
    /// </summary>
    private static (string Owner, string Name) SplitOwnerName(Uri uri, string repo, bool github)
    {
        string path = uri.AbsolutePath.Trim('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            path = path[..^4];
        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (github && segments.Length >= 2 && IsSegment(segments[0]) && IsSegment(segments[1]))
            return (segments[0], segments[1]);
        if (!github && segments.Length >= 2 && IsSegment(segments[^2]) && IsSegment(segments[^1]))
            return (segments[^2], segments[^1]);

        string[] parts = repo.Split('/');
        if (parts.Length == 2 && IsSegment(parts[0]) && IsSegment(parts[1]))
            return (parts[0], parts[1]);
        return (string.Empty, string.Empty);
    }

    private static bool IsSegment(string value) => value.Length > 0 && SegmentPattern.IsMatch(value);

    private static ReleaseSource Skipped(string repo, string url, string origin, string reason) => new()
    {
        Repo = repo,
        Url = url,
        Origin = origin,
        SkipReason = reason,
    };

    // ------------------------------------------------------------------ 查询

    /// <summary>
    /// 按解析出的 host 拉一次 releases。不抛异常（取消除外），失败用 <see cref="ReleaseQuery.Note"/> 说明原因：
    /// 404 / 没有接口 / 连不上都不算「检查过了」。
    /// </summary>
    internal static async Task<ReleaseQuery> QueryAsync(ReleaseSource source, CancellationToken cancellation)
    {
        if (!source.Supported)
            return new ReleaseQuery { Note = source.SkipReason };

        string body;
        try
        {
            var document = await LauncherNet.GetTextAsync(source.ReleasesUrl, null, MaxReleasesBytes, cancellation,
                TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            body = document.Body;
        }
        catch (HttpRequestException error) when (error.StatusCode is { } status)
        {
            return new ReleaseQuery { Note = DescribeStatus(source, status) };
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or OperationCanceledException or TaskCanceledException)
        {
            if (cancellation.IsCancellationRequested)
                throw;
            return new ReleaseQuery { Note = $"{source.Host} 暂时连不上（{error.Message}），本轮跳过" };
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(body, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException error)
        {
            return new ReleaseQuery { Note = $"{source.Host} 返回的不是 JSON（{error.Message}），本轮跳过" };
        }

        if (node is not JsonArray array)
        {
            return new ReleaseQuery
            {
                Note = $"{source.Host} 上没有 releases 接口（{source.Owner}/{source.Name}），本轮跳过",
            };
        }

        var releases = MapReleases(array, source);
        if (releases.Count == 0)
            return new ReleaseQuery { Note = $"{source.Host} 上 {source.Owner}/{source.Name} 没有发布任何版本" };
        return new ReleaseQuery { Ok = true, Releases = releases };
    }

    private static string DescribeStatus(ReleaseSource source, HttpStatusCode status) => (int)status switch
    {
        404 => source.Kind == ReleaseHostKind.GitHub
            ? $"GitHub 上没有 {source.Owner}/{source.Name}（HTTP 404），本轮跳过"
            : $"{source.Host} 上没有 {source.Owner}/{source.Name} 或没有 releases 接口（HTTP 404），本轮跳过",
        401 => $"{source.Host} 要求登录才能看发布（HTTP 401），本轮跳过",
        403 => $"{source.Host} 拒绝访问（HTTP 403），本轮跳过",
        429 => $"{source.Host} 限流了（HTTP 429），本轮跳过",
        >= 500 => $"{source.Host} 暂时不可用（HTTP {(int)status}），本轮跳过",
        _ => $"{source.Host} 返回 HTTP {(int)status}，本轮跳过",
    };

    /// <summary>
    /// GitHub 与 Gitea 的 release 对象字段名一致（<c>tag_name</c> / <c>published_at</c> /
    /// <c>html_url</c> / <c>assets[].browser_download_url</c>），所以同一个映射就能覆盖两家。
    /// Gitea 的 <c>published_at</c> 可能为空，退回 <c>created_at</c>。
    /// </summary>
    private static List<AdapterRelease> MapReleases(JsonArray array, ReleaseSource source)
    {
        var releases = new List<AdapterRelease>();
        foreach (JsonNode? node in array)
        {
            if (node is not JsonObject release)
                continue;
            if (release["draft"]?.GetValue<bool>() == true)
                continue;

            string tag = Text(release["tag_name"]);
            if (tag.Length == 0)
                continue;

            string published = Text(release["published_at"]);
            if (published.Length == 0)
                published = Text(release["created_at"]);
            string page = Text(release["html_url"]);
            if (page.Length == 0)
                page = $"{source.PageBase}/releases/tag/{Uri.EscapeDataString(tag)}";

            releases.Add(new AdapterRelease
            {
                Tag = tag,
                Name = Text(release["name"]) is { Length: > 0 } name ? name : tag,
                PublishedAt = published,
                Page = page,
                Assets = release["assets"] is JsonArray assets
                    ? assets.OfType<JsonObject>().Select(asset => new AdapterAsset
                    {
                        Name = Text(asset["name"]),
                        Size = Number(asset["size"]),
                        Url = Text(asset["browser_download_url"]),
                        Kind = LauncherArchive.KindOf(Text(asset["name"])),
                    }).Where(asset => asset.Url.Length > 0).ToList()
                    : [],
            });
        }
        return releases;
    }

    private static string Text(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue(out string? text))
            return text ?? string.Empty;
        return string.Empty;
    }

    private static long Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out long number) ? number : 0;
}
