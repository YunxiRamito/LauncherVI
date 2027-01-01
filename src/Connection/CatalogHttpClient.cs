using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;

namespace LauncherVI;

// Owned by the anonymous transport, so changing the proxy also drops its validators.
// Only the two public JSON readers opt in. Never cache a mutable, merged catalog.
internal sealed class CatalogHttpClient(HttpMessageHandler handler) : HttpClient(handler)
{
    private sealed record Snapshot(string Body, string? Etag, CancellationToken Session);
    private sealed class Slot
    {
        internal readonly SemaphoreSlim Gate = new(1);
        internal volatile Snapshot? Latest;
    }

    private readonly ConcurrentDictionary<(Uri Route, string Agent, string Version), Slot> _slots = new();

    private static bool IsPublicCatalog(HttpRequestMessage request, HttpClient client)
    {
        if (request.Method != HttpMethod.Get || request.Content is not null ||
            request.RequestUri is not { IsAbsoluteUri: true, IsDefaultPort: true } url ||
            url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 ||
            url.Query.Length != 0 || url.Fragment.Length != 0)
            return false;
        // Reject any extra header, including credentials or future account-specific variants.
        if (request.Headers.Any(h => h.Key is not ("User-Agent" or "If-None-Match" or "X-Launcher-Version")) ||
            client.DefaultRequestHeaders.Any(h => h.Key != "User-Agent"))
            return false;
        if (url.AbsoluteUri == LauncherCatalogRoutes.RepositoryUrl) return true;
        return url.Host is "vi.ramirinko.top" or "vix.ramirinko.top" or "vi.ramirinko.cc" or RepositoryDownloadRoutes.EdgeHost &&
               url.AbsolutePath is LauncherCatalogRoutes.RepositoryV2Path or "/api/launcher/catalog/repos" or "/api/launcher/extensions";
    }

    internal static async Task<(T Parsed, string? Body, string? Etag)> ReadAsync<T>(
        HttpClient client, HttpRequestMessage request, Func<string, T> parse,
        bool sharePending, CancellationToken cancellation)
    {
        var session = OnlineOperation.SessionToken;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session, cancellation);
        Slot? slot = null;
        if (client is CatalogHttpClient pooled && IsPublicCatalog(request, pooled))
        {
            var agent = request.Headers.UserAgent.Count > 0 ? request.Headers.UserAgent : client.DefaultRequestHeaders.UserAgent;
            string version = request.Headers.TryGetValues("X-Launcher-Version", out var values) ? values.Single() : "";
            slot = pooled._slots.GetOrAdd((request.RequestUri!, agent.ToString(), version), static _ => new());
        }

        var observed = slot?.Latest;
        bool acquired = false;
        try
        {
            if (slot is not null)
            {
                await slot.Gate.WaitAsync(linked.Token).ConfigureAwait(false);
                acquired = true;
            }
            linked.Token.ThrowIfCancellationRequested();
            var cached = slot?.Latest;
            if (cached?.Session != session) cached = null;
            bool supplied = request.Headers.IfNoneMatch.Count > 0;
            // A successful read that finished while we waited satisfies concurrent
            // browsers. Deployments and later calls always revalidate online.
            if (sharePending && !supplied && cached is not null && !ReferenceEquals(cached, observed))
            {
                var value = parse(cached.Body);
                linked.Token.ThrowIfCancellationRequested();
                return (value, cached.Body, cached.Etag);
            }
            if (!supplied && cached?.Etag is { } validator)
                request.Headers.IfNoneMatch.ParseAdd(validator);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead,
                linked.Token).ConfigureAwait(false);
            string? etag = response.Headers.ETag?.ToString();
            string body;
            if (response.StatusCode == HttpStatusCode.NotModified && supplied &&
                (etag is null || request.Headers.IfNoneMatch.Any(tag => tag.ToString() == etag)))
            {
                linked.Token.ThrowIfCancellationRequested();
                return (default!, null, etag);
            }
            if (response.StatusCode == HttpStatusCode.NotModified && !supplied && cached?.Etag is { } prior &&
                (etag is null || etag == prior))
            {
                body = cached.Body;
                etag ??= prior;
            }
            else if (response.StatusCode == HttpStatusCode.OK)
                body = await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
            else
                throw new HttpRequestException($"Catalog HTTP {(int)response.StatusCode}", null, response.StatusCode);

            var parsed = parse(body);
            linked.Token.ThrowIfCancellationRequested();
            if (slot is not null)
                slot.Latest = response.Headers.CacheControl?.NoStore == true || response.Headers.Vary.Contains("*")
                    ? null : new Snapshot(body, etag, session);
            return (parsed, body, etag);
        }
        catch (OperationCanceledException error) when (session.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            throw new HttpRequestException("Launcher VI is in offline mode.", error);
        }
        finally { if (acquired) slot!.Gate.Release(); }
    }
}
