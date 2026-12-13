using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LauncherVI.Engine;

/// <summary>关于页上的一位创作者或贡献者。<paramref name="Name"/> 取 GitHub 的资料名，没有就退回登录名。</summary>
internal sealed record LauncherContributor(
    string Login,
    string Name,
    string AvatarUrl,
    int Contributions,
    bool IsCreator)
{
    internal string DisplayName => string.IsNullOrWhiteSpace(Name) ? Login : Name;
}

/// <summary>
/// 创作者与贡献者名单：统一从官网 <c>vi.ramirinko.top</c>（失败自动回退 <c>vix.ramirinko.top</c>）拉取
/// 由服务端聚合 GitHub Manage access（创作者）与 PR 贡献者生成的名单，避免客户端直连 GitHub 触发限流或不可达。
/// <para>
/// 加载优先级：新鲜本地缓存（1 天 TTL）→ 在线 <c>vi</c>/<c>vix</c> API → 过期本地缓存 → 发版内置快照
/// （<c>LauncherVI.Engine.contributors-snapshot.json</c>）。头像单独缓存成 PNG。
/// </para>
/// </summary>
internal static class LauncherContributors
{
    private const string PrimaryEndpoint = "https://vi.ramirinko.top/api/about/contributors";
    private const string FallbackEndpoint = "https://vix.ramirinko.top/api/about/contributors";
    private const string SnapshotResourceName = "LauncherVI.Engine.contributors-snapshot.json";
    private const int CacheSchemaVersion = 2;

    private static readonly TimeSpan Ttl = TimeSpan.FromDays(1);

    private static readonly IReadOnlyList<LauncherContributor> MinimalFallback = Array.AsReadOnly(new[]
    {
        new LauncherContributor("YunxiRamito", string.Empty, "https://github.com/YunxiRamito.png", 0, true),
    });

    private static string CacheFile => Path.Combine(LauncherPaths.CacheDir, "contributors.json");

    private static string AvatarDirectory => Path.Combine(LauncherPaths.CacheDir, "avatars");

    private sealed class CacheDocument
    {
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("fetchedAt")] public string FetchedAt { get; set; } = string.Empty;
        [JsonPropertyName("people")] public List<LauncherContributor> People { get; set; } = [];
    }

    /// <summary>
    /// 取名单：缓存新鲜就直接用，否则从 <c>vi</c>/<c>vix</c> 拉取并写回。
    /// 失败时依次回退到过期本地缓存、发版内置快照与最小兜底名单。
    /// </summary>
    internal static async Task<(IReadOnlyList<LauncherContributor> People, bool Fresh)> LoadAsync(
        HttpClient http, CancellationToken cancellation)
    {
        var cached = ReadCache(out DateTimeOffset fetchedAt);
        if (cached is { Count: > 0 } && DateTimeOffset.UtcNow - fetchedAt < Ttl)
            return (cached, true);

        try
        {
            var people = await FetchFromSiteAsync(http, cancellation).ConfigureAwait(false);
            if (people.Count > 0)
            {
                WriteCache(people);
                return (people, true);
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
                                          or InvalidOperationException or TaskCanceledException
                                          or UriFormatException)
        {
            LauncherLog.Write("about", $"贡献者名单获取失败：{error.Message}");
        }

        if (cached is { Count: > 0 })
            return (cached, false);

        var snapshot = ReadBundledSnapshot();
        return (snapshot is { Count: > 0 } ? snapshot : MinimalFallback, false);
    }

    private static async Task<List<LauncherContributor>> FetchFromSiteAsync(HttpClient http, CancellationToken cancellation)
    {
        string[] endpoints = [PrimaryEndpoint, FallbackEndpoint];
        Exception? lastError = null;

        foreach (string endpoint in endpoints)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                request.Headers.Accept.ParseAdd("application/json");
                if (!request.Headers.UserAgent.Any())
                    request.Headers.TryAddWithoutValidation("User-Agent", $"LauncherVI/{LauncherBuildInfo.DisplayVersion}");

                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellation)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    LauncherLog.Write("about", $"贡献者接口请求失败：HTTP {(int)response.StatusCode} ({endpoint})");
                    continue;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation)
                    .ConfigureAwait(false);
                var people = ParseApiPayload(document.RootElement);
                if (people.Count > 0)
                    return people;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException
                                              or InvalidOperationException or TaskCanceledException
                                              or UriFormatException)
            {
                lastError = error;
                LauncherLog.Write("about", $"贡献者接口回退（{endpoint}）：{error.Message}");
            }
        }

        if (lastError is not null)
            throw lastError;

        return [];
    }

    private static List<LauncherContributor> ParseApiPayload(JsonElement root)
    {
        var people = new List<LauncherContributor>();
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("contributors", out var list) ||
            list.ValueKind != JsonValueKind.Array)
        {
            return people;
        }

        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;
            if (!entry.TryGetProperty("login", out var loginValue) || loginValue.GetString() is not { Length: > 0 } rawLogin)
                continue;
            string login = rawLogin.Trim();
            if (login.Length == 0 || login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase))
                continue;

            string name = entry.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String
                ? (nameValue.GetString() ?? string.Empty).Trim()
                : string.Empty;
            string avatar = entry.TryGetProperty("avatarUrl", out var avatarValue) && avatarValue.ValueKind == JsonValueKind.String
                ? (avatarValue.GetString() ?? string.Empty).Trim()
                : string.Empty;
            int contributions = entry.TryGetProperty("contributions", out var countValue) && countValue.TryGetInt32(out int parsed)
                ? Math.Max(0, parsed)
                : 0;
            string role = entry.TryGetProperty("role", out var roleValue) && roleValue.ValueKind == JsonValueKind.String
                ? (roleValue.GetString() ?? string.Empty).Trim()
                : string.Empty;
            bool isCreator = role.Equals("creator", StringComparison.OrdinalIgnoreCase)
                || role.Equals("owner", StringComparison.OrdinalIgnoreCase)
                || role.Equals("author", StringComparison.OrdinalIgnoreCase);

            people.Add(new LauncherContributor(login, name, avatar, contributions, isCreator));
        }

        return people;
    }

    private static List<LauncherContributor>? ReadBundledSnapshot()
    {
        try
        {
            string? raw = LauncherResources.ReadText(SnapshotResourceName);
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            using var document = JsonDocument.Parse(raw);
            var people = ParseApiPayload(document.RootElement);
            return people.Count > 0 ? people : null;
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidOperationException)
        {
            LauncherLog.Write("about", $"内置贡献者快照解析失败：{error.Message}");
            return null;
        }
    }

    /// <summary>头像本地文件；没有缓存时下载一次。失败返回空串（界面显示首字母）。</summary>
    internal static async Task<string> AvatarPathAsync(HttpClient http, LauncherContributor person,
        CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(person.AvatarUrl))
            return string.Empty;

        try
        {
            Directory.CreateDirectory(AvatarDirectory);
            string path = Path.Combine(AvatarDirectory, LauncherPaths.Slugify(person.Login) + ".png");
            if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < Ttl)
                return path;

            byte[] bytes = await http.GetByteArrayAsync(person.AvatarUrl, cancellation).ConfigureAwait(false);
            if (bytes.Length is 0 or > 512 * 1024)
                return string.Empty;

            await File.WriteAllBytesAsync(path, bytes, cancellation).ConfigureAwait(false);
            return path;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException
                                          or TaskCanceledException or NotSupportedException)
        {
            return string.Empty;
        }
    }

    private static List<LauncherContributor>? ReadCache(out DateTimeOffset fetchedAt)
    {
        fetchedAt = DateTimeOffset.MinValue;
        try
        {
            if (!File.Exists(CacheFile))
                return null;

            var document = JsonSerializer.Deserialize<CacheDocument>(File.ReadAllText(CacheFile));
            if (document is null || document.Version < CacheSchemaVersion || document.People.Count == 0)
                return null;

            if (!DateTimeOffset.TryParse(document.FetchedAt, out fetchedAt))
                fetchedAt = DateTimeOffset.MinValue;
            return document.People;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void WriteCache(List<LauncherContributor> people)
    {
        try
        {
            Directory.CreateDirectory(LauncherPaths.CacheDir);
            var document = new CacheDocument
            {
                Version = CacheSchemaVersion,
                FetchedAt = DateTimeOffset.UtcNow.ToString("o"),
                People = people,
            };
            string temporary = CacheFile + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(document));
            File.Move(temporary, CacheFile, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("about", $"贡献者名单写入缓存失败：{error.Message}");
        }
    }
}
