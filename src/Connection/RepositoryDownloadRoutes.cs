using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace LauncherVI;

internal sealed record CcDownloadQuota(long UsedBytes, long LimitBytes, long RemainingBytes, DateTimeOffset ResetAt,
    string? Challenge = null);
internal sealed class RepositoryMirrorQuotaException() : IOException("CC 本周剩余流量不足或请求过于频繁，请切换到 R2 或稍后重试。");

internal static partial class RepositoryDownloadRoutes
{
    internal const string EdgeHost = "156.233.227.16";
    internal const string R2Root = "https://dl.ramirinko.top/";
    private const string Api = "https://" + EdgeHost + "/api/repository/";
    internal const string CcRoot = Api + "files/";
    private const int MaxJsonBytes = 4096;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Standalone engine tools retain the original URL and have no desktop proxy or credentials.
    static partial void Configure(ref bool useCc, ref bool automatic, ref Func<HttpMessageHandler>? handler);
    private sealed record AccountProof(string Value, long Created, Func<bool> IsCurrent);
    static partial void GetAccountGrant(string? challenge, CancellationToken cancellation, bool issuingTicket, ref Task<AccountProof?>? result);
    private static Task<AccountProof?> AccountGrantAsync(string? challenge, CancellationToken cancellation, bool issuingTicket = false)
    {
        Task<AccountProof?>? task = null;
        GetAccountGrant(challenge, cancellation, issuingTicket, ref task);
        return task ?? Task.FromResult<AccountProof?>(null);
    }
    private static (bool UseCc, bool Auto, Func<HttpMessageHandler>? Handler) Settings()
    {
        bool cc = false, auto = false;
        Func<HttpMessageHandler>? handler = null;
        Configure(ref cc, ref auto, ref handler);
        return (cc, auto, handler);
    }
    internal static bool Automatic => Settings().Auto;
    private static HttpClient Client(Func<HttpMessageHandler>? handler) =>
        new(handler?.Invoke() ?? throw new HttpRequestException("CC 下载暂不可用。")) { Timeout = Timeout.InfiniteTimeSpan };

    internal static async Task<CcDownloadQuota> GetQuotaAsync(CancellationToken cancellation)
    {
        using var client = Client(Settings().Handler);
        return await ReadQuotaAsync(client, cancellation).ConfigureAwait(false);
    }

    internal static async Task<CcDownloadQuota> ReadQuotaAsync(HttpClient client, CancellationToken cancellation)
    {
        async Task<CcDownloadQuota> Query(AccountProof? grant)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Api + "quota");
            if (grant?.IsCurrent() == true) request.Headers.Add("X-Repository-Grant", grant.Value);
            var quota = await ReadAsync<CcDownloadQuota>(client, request, cancellation).ConfigureAwait(false);
            // If authentication was suspended in flight, discard the signed response.
            return grant != null && !grant.IsCurrent() ? await Query(null).ConfigureAwait(false) : quota;
        }
        var cached = await AccountGrantAsync(null, cancellation).ConfigureAwait(false);
        var quota = await Query(cached).ConfigureAwait(false);
        if (quota.LimitBytes == 1_500_000_000L && quota.Challenge is { Length: 64 } challenge &&
            challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
            await AccountGrantAsync(challenge, cancellation).ConfigureAwait(false) is { } grant)
            quota = await Query(grant).ConfigureAwait(false);
        if (quota.LimitBytes is not (1_500_000_000L or 3_000_000_000L) || quota.UsedBytes is < 0 or > 3_000_000_000L ||
            quota.RemainingBytes != Math.Max(0, quota.LimitBytes - quota.UsedBytes) || quota.ResetAt == default)
            throw new HttpRequestException("CC 流量数据无效。");
        return quota;
    }

    internal static async Task<Uri> ResolveAsync(Uri original, long requiredBytes, CancellationToken cancellation, long offset = 0,
        Action? onCcAttempt = null)
    {
        var settings = Settings();
        if (!settings.UseCc || !IsR2(original)) return original;
        onCcAttempt?.Invoke();
        using var client = Client(settings.Handler);
        return await ResolveCcAsync(client, original, requiredBytes, offset, settings.Auto, cancellation).ConfigureAwait(false);
    }

    private static bool IsR2(Uri uri) => uri.IsAbsoluteUri && uri.AbsoluteUri.StartsWith(R2Root, StringComparison.Ordinal)
        && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.AbsolutePath.Length > 1;

    internal static async Task<Uri> ResolveCcAsync(HttpClient client, Uri original, long requiredBytes, long offset,
        bool automatic, CancellationToken cancellation)
    {
        if (!IsR2(original)) return original;
        Uri target = new(CcRoot + original.AbsolutePath[1..]);
        try
        {
            var quota = await ReadQuotaAsync(client, cancellation).ConfigureAwait(false);
            if (quota.RemainingBytes <= 0) throw new RepositoryMirrorQuotaException();
            if (requiredBytes <= 0)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                using var request = new HttpRequestMessage(HttpMethod.Head, target);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new RepositoryMirrorQuotaException();
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is not long length || length < 1)
                    throw new HttpRequestException();
                requiredBytes = offset > 0 && offset < length ? length - offset : length;
            }
            if (requiredBytes > quota.RemainingBytes) throw new RepositoryMirrorQuotaException();
            return target;
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is HttpRequestException or IOException or OperationCanceledException)
        {
            if (automatic) return original;
            if (error is RepositoryMirrorQuotaException) throw;
            throw new HttpRequestException("无法确认 CC 剩余流量或文件大小，请重试或切换到 R2。");
        }
    }

    // Issue a fresh, single-use ticket for every GET (including a new Range request).
    // Use a separate client with redirects disabled. Never forward a ticket to a different origin.
    internal static HttpClient? CreateTransferClient(Uri? uri) =>
        uri?.IsAbsoluteUri == true && uri.AbsoluteUri.StartsWith(CcRoot, StringComparison.Ordinal) ? Client(Settings().Handler) : null;

    private sealed record DownloadTicket(string Ticket);
    internal static async Task AttachTicketAsync(HttpClient client, HttpRequestMessage download, CancellationToken cancellation)
    {
        if (download.Method != HttpMethod.Get || download.RequestUri is not { IsAbsoluteUri: true } uri ||
            !uri.AbsoluteUri.StartsWith(CcRoot, StringComparison.Ordinal) || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || download.Headers.Authorization != null)
            throw new HttpRequestException("CC 文件地址无效。");
        async Task<DownloadTicket> Issue(AccountProof? proof)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Api + "ticket")
            {
                Content = JsonContent.Create(new { path = uri.AbsoluteUri[CcRoot.Length..] })
            };
            if (proof?.IsCurrent() == true) request.Headers.Add("X-Repository-Grant", proof.Value);
            return await ReadAsync<DownloadTicket>(client, request, cancellation).ConfigureAwait(false);
        }
        var proof = await AccountGrantAsync(null, cancellation, issuingTicket: true).ConfigureAwait(false);
        var grant = await Issue(proof).ConfigureAwait(false);
        if (proof != null && !proof.IsCurrent()) grant = await Issue(null).ConfigureAwait(false);
        if (grant.Ticket is not { Length: >= 20 and <= 256 } ||
            grant.Ticket.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new HttpRequestException("CC 下载凭据无效。");
        download.Headers.Add("X-Repository-Ticket", grant.Ticket);
    }

    private static async Task<T> ReadAsync<T>(HttpClient client, HttpRequestMessage request, CancellationToken cancellation) where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new RepositoryMirrorQuotaException();
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxJsonBytes)
                throw new HttpRequestException();
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[MaxJsonBytes + 1];
            int size = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token).ConfigureAwait(false);
            if (size <= MaxJsonBytes && JsonSerializer.Deserialize<T>(buffer.AsSpan(0, size), Json) is { } result)
                return result;
        }
        catch (RepositoryMirrorQuotaException) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            cancellation.ThrowIfCancellationRequested();
        }
        throw new HttpRequestException("CC 服务暂不可用，请稍后重试或切换到 R2。");
    }
}
