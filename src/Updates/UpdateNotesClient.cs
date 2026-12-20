using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LauncherVI.Engine;

namespace LauncherVI.Updates;

internal readonly record struct UpdateNotesResult(string? Notes, bool Failed);

/// <summary>
/// 更新日志取用器。按可靠程度依次尝试：
/// <list type="number">
/// <item>签名更新源同域的 R2 静态说明（<c>notes/&lt;version&gt;.md</c>）：国内直连可用、不受 GitHub 匿名限流影响；</item>
/// <item>自建 Forgejo（<c>git.gtahub.st</c>）的 Release 列表：无匿名 60 次/小时限流；</item>
/// <item>直连 GitHub Releases API（不拼 ghproxy 镜像前缀 —— 镜像普遍对 <c>api.github.com</c> 返 403）。</item>
/// </list>
/// 任何源失败都不挡住更新本身，并明确区分「所有源拉取失败」与「该版本未提供日志」。
/// </summary>
internal static class UpdateNotesClient
{
    internal const string DefaultGtahubRepo = "KitamaruRamito/LauncherVI";
    private const string GtahubOrigin = "https://git.gtahub.st";
    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = 32 };
    private const int MaxNotesChars = 8000;
    private const int MaxNotesBytes = 64 * 1024;
    private const int MaxReleases = 30;

    private static readonly Regex FourPartPattern = new(
        @"\A(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ThreePartPattern = new(
        @"\A(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PrereleasePattern = new(
        @"\A(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})-(alpha|rc)(?:\.([0-9]{1,9}))?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>按当前「连接」设置创建一次性 HttpClient 抓取指定版本的更新日志。</summary>
    internal static async Task<UpdateNotesResult> FetchAsync(string version, Uri? feedUri, string githubRepo,
        CancellationToken cancellation)
    {
        using var client = CreateClient();
        return await FetchAsync(client, version, feedUri, githubRepo, cancellation).ConfigureAwait(false);
    }

    internal static async Task<UpdateNotesResult> FetchAsync(HttpClient client, string version, Uri? feedUri,
        string githubRepo, CancellationToken cancellation, string gtahubRepo = DefaultGtahubRepo)
    {
        if (string.IsNullOrWhiteSpace(version))
            return new(null, Failed: false);

        bool anyListSucceeded = false;
        bool anyFailed = false;

        // 1) 首选：与签名清单同源的 R2 notes/<version>.md
        if (TryBuildFeedNotesUri(feedUri, version, out Uri? feedNotesUri) && feedNotesUri is not null)
        {
            var (notes, found, failed) = await FetchMarkdownAsync(client, feedNotesUri, "R2", cancellation)
                .ConfigureAwait(false);
            if (notes is not null)
                return new(notes, Failed: false);
            if (found)
                anyListSucceeded = true;
            if (failed)
                anyFailed = true;
        }

        // 2) 回退一：自建 Forgejo（git.gtahub.st）
        if (GithubApi.IsValidRepo(gtahubRepo))
        {
            string gtahubUrl = $"{GtahubOrigin}/api/v1/repos/{gtahubRepo}/releases?limit={MaxReleases}";
            var (notes, succeeded, failed) = await FetchReleasesJsonAsync(
                client, gtahubUrl, "gtahub", acceptHeader: "application/json", version, cancellation)
                .ConfigureAwait(false);
            if (notes is not null)
                return new(notes, Failed: false);
            if (succeeded)
                anyListSucceeded = true;
            if (failed)
                anyFailed = true;
        }

        // 3) 回退二：直连 GitHub Releases API（不经过 ghproxy，避免 api.github.com 403）
        if (!string.IsNullOrWhiteSpace(githubRepo) && GithubApi.IsValidRepo(githubRepo))
        {
            string githubUrl = BuildGitHubReleasesUrl(githubRepo);
            var (notes, succeeded, failed) = await FetchReleasesJsonAsync(
                client, githubUrl, "GitHub", acceptHeader: "application/vnd.github+json", version, cancellation)
                .ConfigureAwait(false);
            if (notes is not null)
                return new(notes, Failed: false);
            if (succeeded)
                anyListSucceeded = true;
            if (failed)
                anyFailed = true;
        }

        return new(null, Failed: !anyListSucceeded && anyFailed);
    }

    internal static bool TryBuildFeedNotesUri(Uri? feedUri, string version, out Uri? notesUri)
    {
        notesUri = null;
        if (feedUri is null || !feedUri.IsAbsoluteUri ||
            !string.Equals(feedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        string clean = version.Trim();
        if (clean.Length == 0 || clean.Length > 64 || clean.Contains('/') || clean.Contains('\\') || clean.Contains(".."))
            return false;

        if (!Uri.TryCreate(feedUri, $"notes/{Uri.EscapeDataString(clean)}.md", out Uri? candidate))
            return false;
        if (!string.Equals(candidate.Host, feedUri.Host, StringComparison.OrdinalIgnoreCase) ||
            candidate.Port != feedUri.Port)
            return false;

        notesUri = candidate;
        return true;
    }

    internal static string BuildGitHubReleasesUrl(string repo) =>
        $"https://api.github.com/repos/{repo}/releases?per_page={MaxReleases}";

    private static async Task<(string? Notes, bool Found, bool Failed)> FetchMarkdownAsync(
        HttpClient client, Uri uri, string sourceName, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("text/markdown, text/plain;q=0.9");
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
                return (null, Found: false, Failed: false);

            if (!response.IsSuccessStatusCode)
            {
                LauncherLog.Write("update", $"{sourceName} 更新日志读取失败：HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");
                return (null, Found: false, Failed: true);
            }

            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType is not null && mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
            {
                LauncherLog.Write("update", $"{sourceName} 更新日志返回了非预期的 HTML 响应，已忽略");
                return (null, Found: false, Failed: true);
            }

            string? body = await ReadBoundedUtf8Async(response.Content, MaxNotesBytes, timeout.Token).ConfigureAwait(false);
            if (body is null)
                return (null, Found: false, Failed: true);

            string trimmed = body.Trim();
            if (trimmed.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            {
                LauncherLog.Write("update", $"{sourceName} 更新日志内容为 HTML 页面，已忽略");
                return (null, Found: false, Failed: true);
            }

            return trimmed.Length == 0
                ? (null, Found: true, Failed: false)
                : (Trim(trimmed), Found: true, Failed: false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException
                                          or InvalidOperationException or ArgumentException)
        {
            LauncherLog.Write("update", $"{sourceName} 更新日志读取失败：{error.Message}");
            return (null, Found: false, Failed: true);
        }
    }

    private static async Task<(string? Notes, bool Succeeded, bool Failed)> FetchReleasesJsonAsync(
        HttpClient client, string url, string sourceName, string acceptHeader, string version,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd(acceptHeader);
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                string extra = response.StatusCode == HttpStatusCode.Forbidden &&
                    response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) &&
                    remaining.Contains("0", StringComparer.Ordinal)
                    ? "，已触发匿名速率限制"
                    : string.Empty;
                LauncherLog.Write("update", $"{sourceName} 更新日志读取失败：HTTP {(int)response.StatusCode} ({response.ReasonPhrase}){extra}");
                return (null, Succeeded: false, Failed: true);
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, ParseOptions, timeout.Token)
                .ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                LauncherLog.Write("update", $"{sourceName} 更新日志响应格式不是数组");
                return (null, Succeeded: false, Failed: true);
            }

            string? notes = PickNotes(document.RootElement, version);
            return (notes, Succeeded: true, Failed: false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
                                          or TaskCanceledException or InvalidOperationException
                                          or ArgumentException)
        {
            LauncherLog.Write("update", $"{sourceName} 更新日志读取失败：{error.Message}");
            return (null, Succeeded: false, Failed: true);
        }
    }

    private static async Task<string?> ReadBoundedUtf8Async(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is long declared && declared > maxBytes)
            return null;

        await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                int remaining = maxBytes - (int)buffer.Length;
                if (remaining > 0)
                    buffer.Write(chunk, 0, remaining);
                break;
            }
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>按版本号精确或四段归一化匹配对应的非草稿 release，不误用其它版本的日志。</summary>
    internal static string? PickNotes(JsonElement releases, string version)
    {
        int seen = 0;
        foreach (JsonElement release in releases.EnumerateArray())
        {
            if (++seen > MaxReleases)
                break;
            if (release.ValueKind != JsonValueKind.Object)
                continue;
            if (release.TryGetProperty("draft", out JsonElement draft) && draft.ValueKind == JsonValueKind.True)
                continue;

            string tag = release.TryGetProperty("tag_name", out JsonElement tagElement)
                ? tagElement.GetString() ?? string.Empty
                : string.Empty;
            string body = release.TryGetProperty("body", out JsonElement bodyElement)
                ? bodyElement.GetString() ?? string.Empty
                : string.Empty;
            if (body.Trim().Length == 0)
                continue;

            if (Matches(tag, version))
                return Trim(body);
        }
        return null;
    }

    internal static bool Matches(string tag, string version)
    {
        string cleanTag = (tag ?? string.Empty).Trim().TrimStart('v', 'V');
        string cleanVersion = (version ?? string.Empty).Trim().TrimStart('v', 'V');
        if (cleanTag.Length == 0 || cleanVersion.Length == 0)
            return false;

        if (string.Equals(cleanTag, cleanVersion, StringComparison.OrdinalIgnoreCase))
            return true;

        string? normalizedTag = TryNormalizeFourPart(cleanTag);
        string? normalizedVersion = TryNormalizeFourPart(cleanVersion);
        return normalizedTag is not null && normalizedVersion is not null &&
            string.Equals(normalizedTag, normalizedVersion, StringComparison.Ordinal);
    }

    /// <summary>
    /// 与 <c>UpdateVersion.MapReleaseLabel</c> 一致的四段归一化：
    /// <c>0.2.4</c> → <c>0.2.4.0</c>，<c>0.2.2-rc.9</c> → <c>0.2.2.9</c>。
    /// </summary>
    internal static string? TryNormalizeFourPart(string raw)
    {
        Match four = FourPartPattern.Match(raw);
        if (four.Success)
            return $"{int.Parse(four.Groups[1].Value, CultureInfo.InvariantCulture)}.{int.Parse(four.Groups[2].Value, CultureInfo.InvariantCulture)}.{int.Parse(four.Groups[3].Value, CultureInfo.InvariantCulture)}.{int.Parse(four.Groups[4].Value, CultureInfo.InvariantCulture)}";

        Match three = ThreePartPattern.Match(raw);
        if (three.Success)
            return $"{int.Parse(three.Groups[1].Value, CultureInfo.InvariantCulture)}.{int.Parse(three.Groups[2].Value, CultureInfo.InvariantCulture)}.{int.Parse(three.Groups[3].Value, CultureInfo.InvariantCulture)}.0";

        Match pre = PrereleasePattern.Match(raw);
        if (pre.Success)
        {
            int ordinal = pre.Groups[5].Success ? int.Parse(pre.Groups[5].Value, CultureInfo.InvariantCulture) : 1;
            if (ordinal == 0) ordinal = 1;
            return $"{int.Parse(pre.Groups[1].Value, CultureInfo.InvariantCulture)}.{int.Parse(pre.Groups[2].Value, CultureInfo.InvariantCulture)}.{int.Parse(pre.Groups[3].Value, CultureInfo.InvariantCulture)}.{ordinal}";
        }

        return null;
    }

    private static string Trim(string body)
    {
        string text = body.Replace("\r\n", "\n").Trim();
        return text.Length <= MaxNotesChars ? text : text[..MaxNotesChars] + "…";
    }

    private static HttpClient CreateClient()
    {
        var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.Download);
        handler.AllowAutoRedirect = true;
        handler.MaxAutomaticRedirections = 4;
        handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli;
        var client = new HttpClient(OnlineOperation.Guard(handler)) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(LauncherNet.UserAgent);
        return client;
    }
}
