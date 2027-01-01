using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace LauncherVI;

internal sealed class PresenceRefresh(Func<Uri> originForSession, string version, JsonSerializerOptions json,
    Func<HttpRequestMessage, int, CancellationToken, Task<byte[]>> send,
    Func<Uri, int, CancellationToken, Task<byte[]>> get)
{
    private sealed record LauncherTraffic(int? Online);
    private readonly Guid _pageId = Guid.NewGuid();
    private Uri? _preferred;
    private bool _busy;

    internal async Task RunAsync(WindowNetwork site, ModuleLifetime owner, bool alreadyProbed,
        Action refreshRank, Action<int?> show)
    {
        if (_busy || owner.Token.IsCancellationRequested || site.Current.Mode == OnlineMode.Offline) return;
        var network = site.NetworkToken;
        bool Current() => !owner.Token.IsCancellationRequested && !network.IsCancellationRequested &&
            site.NetworkToken == network && site.Current.Mode != OnlineMode.Offline;
        _busy = true;
        try
        {
            refreshRank();
            var probeAtStart = site.Routes.Results;
            if (!alreadyProbed)
                _ = owner.RunAsync("site-probe", () => site.ProbeAsync(owner.Token));
            Uri primary = originForSession();
            var candidates = LauncherSiteRoutes.OrderedSiteOrigins(primary).ToList();
            if (_preferred is { } preferred && site.Routes.Results.Count == 0)
            {
                int idx = candidates.FindIndex(u => string.Equals(u.Host, preferred.Host, StringComparison.OrdinalIgnoreCase));
                if (idx > 0)
                {
                    candidates.RemoveAt(idx);
                    candidates.Insert(0, preferred);
                }
            }

            foreach (Uri origin in candidates)
            {
                if (!Current()) return;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, network);
                    timeout.CancelAfter(TimeSpan.FromSeconds(6));
                    using var heartbeat = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/api/traffic"))
                    {
                        // Reuse the site's existing heartbeat-only contract. The server's
                        // page-ID retry window deduplicates this process without a cookie.
                        Content = JsonContent.Create(new { pageId = _pageId, visit = false }, options: json),
                    };
                    heartbeat.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
                    heartbeat.Headers.TryAddWithoutValidation("X-Launcher-Version", version);
                    byte[] payload;
                    try
                    {
                        // The public proxy allowlist rejects all request bodies. Keep this anonymous
                        // heartbeat on the existing direct, cookie-free client instead.
                        payload = await send(heartbeat, 2048, timeout.Token);
                    }
                    catch (HttpRequestException error) when (error.StatusCode is not null && !timeout.IsCancellationRequested)
                    {
                        // The public count can still be available if this network rejects POST.
                        payload = await get(new Uri(origin, "/api/traffic?scope=combined"), 2048, timeout.Token);
                    }
                    timeout.Token.ThrowIfCancellationRequested();
                    var sample = JsonSerializer.Deserialize<LauncherTraffic>(payload, json);
                    if (sample?.Online is >= 0)
                    {
                        if (!Current()) return;
                        site.Success(OnlineFeature.Presence, network);
                        _preferred = origin;
                        if (Current()) show(sample.Online);
                        return;
                    }
                }
                catch (Exception) when (owner.Token.IsCancellationRequested || network.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or
                    InvalidOperationException or OperationCanceledException)
                {
                    // Try fallback mirror origin when primary is unreachable or times out.
                }
            }
            if (Current())
            {
                site.Failure(OnlineFeature.Presence, network);
                if (!Current()) return;
                show(null);
                // A failed heartbeat alone cannot distinguish a site error from a lost route.
                // Recheck once after all candidates failed, unless a newer round already finished.
                if (Current() && !alreadyProbed && site.Current.Mode == OnlineMode.Normal &&
                    LauncherSiteRoutes.IsOfficialSiteHost(primary.Host) &&
                    ReferenceEquals(probeAtStart, site.Routes.Results))
                    await site.ProbeAsync(owner.Token, force: true);
            }
        }
        finally { _busy = false; }
    }
}
